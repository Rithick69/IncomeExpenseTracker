using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Extensions.Logging;
using IncomeExpenditureTracker.Models;
using IncomeExpenditureTracker.Services.Database;
using IncomeExpenditureTracker.Services.Messaging;

namespace IncomeExpenditureTracker.Services.Entities;

// ------------------------------------------------------------
// TRANSACTION SERVICE
// ------------------------------------------------------------
// Single gateway for reading and writing the Transactions table.
// Enforces accounting guardrails (splits, transfers, error flags)
// and caches recent filter pages safely in RAM.
// ------------------------------------------------------------
public class TransactionService : ITransactionService, IDisposable
{
    // Critical data faults: rows with these flags must be fixed before they can be split or linked as transfers.
    private const ReviewFlags CriticalErrorFlags =
        ReviewFlags.InvalidAmount | ReviewFlags.InvalidDate | ReviewFlags.InvalidDescription;

    // Caps how many cached search/filter pages stay in RAM so long browsing sessions never leak memory.
    private const int MaxCacheEntries = 64;

    // Keeps SQLite 'WHERE Id IN (...)' queries safely below SQLite's parameter limit on massive bulk edits.
    private const int SqliteInClauseChunkSize = 500;

    // Explicit column list avoids 'SELECT *' overhead and skips calculating unused RunningBalance window math.
    private const string TransactionSelectColumns = @"
        t.Id, t.Date, t.AccountId, t.Description, t.Source,
        t.Credit, t.Debit, t.ImportBatchId, t.TagId, t.PayeeId,
        t.TransactionHash, t.CreatedDate, t.ReviewStatus, t.RawAmountText,
        t.Memo, t.ParentTransactionId, t.LinkedTransactionId";

    private readonly IDatabaseService _database;
    private readonly ILogger<TransactionService> _logger;
    private readonly IApplicationBroker _broker;

    private readonly ConcurrentDictionary<string, Lazy<Task<List<Transaction>>>> _transactionsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<Task<int>>> _transactionCountCache = new(StringComparer.OrdinalIgnoreCase);

    public TransactionService(IDatabaseService database, ILogger<TransactionService> logger, IApplicationBroker broker)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _broker = broker ?? throw new ArgumentNullException(nameof(broker));

        // -------------------------------------------------------------------------
        // ARCHITECTURAL GUARDRAIL: CACHE ANNIHILATION
        // -------------------------------------------------------------------------
        // When the database swaps, we MUST wipe the ConcurrentDictionary
        // to prevent Profile A's data from appearing in Profile B's UI.
        // -------------------------------------------------------------------------
        _broker.Register<ProfileSwappedMessage>(this, (_) => InvalidateCache());
    }

    // ------------------------------------------------------------
    // INSERT TRANSACTIONS (BATCH INSERT)
    // ------------------------------------------------------------
    public async Task InsertTransactionsAsync(
        List<Transaction> transactions,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (transactions == null || transactions.Count == 0)
            return;

        try
        {
            var now = DateTime.UtcNow;
            foreach (var txn in transactions)
            {
                if (txn.CreatedDate == default)
                {
                    txn.CreatedDate = now;
                }
            }

            const string sql = @"
                INSERT INTO Transactions
                (
                    Date, AccountId, Description, Source,
                    Credit, Debit, ImportBatchId,
                    TagId, PayeeId, TransactionHash, CreatedDate,
                    ReviewStatus, RawAmountText, Memo, ParentTransactionId, LinkedTransactionId
                )
                VALUES
                (
                    @Date, @AccountId, @Description, @Source,
                    @Credit, @Debit, @ImportBatchId,
                    @TagId, @PayeeId, @TransactionHash, @CreatedDate,
                    @ReviewStatus, @RawAmountText, @Memo, @ParentTransactionId, @LinkedTransactionId
                );";

            await ExecuteWriteInTransactionAsync(async (connection, transaction, cancelToken) =>
            {
                var cmd = new CommandDefinition(
                    sql,
                    transactions,
                    transaction: transaction,
                    cancellationToken: cancelToken
                );
                await connection.ExecuteAsync(cmd);
            }, conn, tx, ct);

            _logger.LogInformation("Bulk inserted {Count} transactions.", transactions.Count);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to execute bulk transaction insert for {Count} records.", transactions.Count);
            throw;
        }
    }

    // ------------------------------------------------------------
    // FILTERED & PAGINATED READS (CACHED + STAMPEDE-DEFENDED)
    // ------------------------------------------------------------
    public async Task<List<Transaction>> GetFilteredTransactionsAsync(
        TransactionFilterArgs args,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var cacheKey = GetCacheKey(args);

        try
        {
            // Inside an active transaction, bypass RAM cache so we always see uncommitted writes.
            if (conn != null && tx != null)
            {
                return await ExecuteDbActionAsync(
                    (connection, transaction, cancelToken) => BuildAndExecuteFilterQueryAsync(connection, transaction, args, cancelToken),
                    conn, tx, ct);
            }

            // Keep memory flat if the user runs dozens of distinct searches without writing.
            if (_transactionsCache.Count >= MaxCacheEntries)
                _transactionsCache.Clear();

            // Lazy<Task> guarantees that if 10 threads ask for the same page at once, SQLite is queried only once.
            var cachedLazy = _transactionsCache.GetOrAdd(cacheKey, _ => new Lazy<Task<List<Transaction>>>(async () =>
            {
                try
                {
                    return await ExecuteDbActionAsync(
                        (connection, transaction, cancelToken) => BuildAndExecuteFilterQueryAsync(connection, transaction, args, cancelToken),
                        null, null, CancellationToken.None);
                }
                catch
                {
                    // Remove failed tasks immediately so we never serve a cached exception.
                    _transactionsCache.TryRemove(cacheKey, out var _);
                    throw;
                }
            }, LazyThreadSafetyMode.ExecutionAndPublication));

            return await cachedLazy.Value.WaitAsync(ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch filtered transactions.");
            throw;
        }
    }

    /// <summary>
    /// Retrieves the total count of transactions matching the UI filters for pagination logic.
    /// Strips out ORDER BY and LIMIT/OFFSET for maximum execution speed.
    /// </summary>
    public async Task<int> GetFilteredTransactionCountAsync(
        TransactionFilterArgs args,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var cacheKey = GetCountCacheKey(args);

        try
        {
            if (conn != null && tx != null)
            {
                return await ExecuteDbActionAsync(
                    (connection, transaction, cancelToken) => BuildAndExecuteFilterCountQueryAsync(connection, transaction, args, cancelToken),
                    conn, tx, ct);
            }

            if (_transactionCountCache.Count >= MaxCacheEntries)
                _transactionCountCache.Clear();

            var cachedLazy = _transactionCountCache.GetOrAdd(cacheKey, _ => new Lazy<Task<int>>(async () =>
            {
                try
                {
                    return await ExecuteDbActionAsync(
                        (connection, transaction, cancelToken) => BuildAndExecuteFilterCountQueryAsync(connection, transaction, args, cancelToken),
                        null, null, CancellationToken.None);
                }
                catch
                {
                    _transactionCountCache.TryRemove(cacheKey, out var _);
                    throw;
                }
            }, LazyThreadSafetyMode.ExecutionAndPublication));

            return await cachedLazy.Value.WaitAsync(ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch filtered transaction count.");
            throw;
        }
    }

    // ------------------------------------------------------------
    // DELETE TRANSACTIONS BY IMPORT BATCH
    // ------------------------------------------------------------
    public async Task DeleteByBatchIdAsync(
        int batchId,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            await ExecuteWriteInTransactionAsync(async (connection, transaction, cancelToken) =>
            {
                // 1. Identify any TransferParent rows that have a leg inside the batch being reverted.
                const string findAffectedParentsSql = @"
                    SELECT DISTINCT p.Id
                    FROM Transactions c
                    INNER JOIN Transactions p ON c.ParentTransactionId = p.Id
                    WHERE c.ImportBatchId = @BatchId
                    AND (p.ReviewStatus & 64) = 64;";

                var affectedTransferParents = (await connection.QueryAsync<int>(
                    new CommandDefinition(
                        findAffectedParentsSql,
                        new { BatchId = batchId },
                        transaction: transaction,
                        cancellationToken: cancelToken))).ToList();

                // 2. Delete all rows belonging to this import batch.
                //    TransferParents have ImportBatchId = NULL, so they are not deleted here.
                const string deleteBatchSql = "DELETE FROM Transactions WHERE ImportBatchId = @BatchId;";
                await connection.ExecuteAsync(new CommandDefinition(
                    deleteBatchSql,
                    new { BatchId = batchId },
                    transaction: transaction,
                    cancellationToken: cancelToken));

                // 3. Clean up any TransferParent that now has fewer than 2 surviving legs.
                //    CRITICAL: Clear ParentTransactionId on surviving legs BEFORE deleting the parent
                //    so FK ON DELETE CASCADE never deletes a real bank leg from another batch.
                if (affectedTransferParents.Count > 0)
                {
                    const string findOrphanedParentsSql = @"
                        SELECT p.Id
                        FROM Transactions p
                        LEFT JOIN Transactions c ON c.ParentTransactionId = p.Id
                        WHERE p.Id IN @ParentIds
                        GROUP BY p.Id
                        HAVING COUNT(c.Id) < 2;";

                    var orphanedParentIds = (await connection.QueryAsync<int>(
                        new CommandDefinition(
                            findOrphanedParentsSql,
                            new { ParentIds = affectedTransferParents },
                            transaction: transaction,
                            cancellationToken: cancelToken))).ToList();

                    if (orphanedParentIds.Count > 0)
                    {
                        await connection.ExecuteAsync(new CommandDefinition(
                            "UPDATE Transactions SET ParentTransactionId = NULL WHERE ParentTransactionId IN @ParentIds;",
                            new { ParentIds = orphanedParentIds },
                            transaction: transaction,
                            cancellationToken: cancelToken));

                        await connection.ExecuteAsync(new CommandDefinition(
                            "DELETE FROM Transactions WHERE Id IN @ParentIds;",
                            new { ParentIds = orphanedParentIds },
                            transaction: transaction,
                            cancellationToken: cancelToken));
                    }
                }
            }, conn, tx, ct);

            _logger.LogInformation("Deleted all transaction records for Batch ID {BatchId}.", batchId);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[TransactionService] Failed to delete batch transactions.");
            throw;
        }
    }

    // -------------------------------------------------------------------------
    // BULK UPDATE / CORRECTIONS (WITH SERVER-SIDE FLAG RECALCULATION & LOCKS)
    // -------------------------------------------------------------------------

    private sealed class ExistingRowSnapshot
    {
        public int Id { get; set; }
        public DateTime Date { get; set; }
        public decimal Debit { get; set; }
        public decimal Credit { get; set; }
        public int? TagId { get; set; }
        public ReviewFlags ReviewStatus { get; set; }
        public int? ParentTransactionId { get; set; }
        public ReviewFlags? ParentReviewStatus { get; set; }
    }

    public async Task UpdateTransactionsBulkAsync(
        IEnumerable<TransactionCorrectionDTO> corrections,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var correctionList = corrections?.ToList();
        if (correctionList == null || correctionList.Count == 0)
            return;

        try
        {
            const string fetchSql = @"
                SELECT t.Id, t.Date, t.Debit, t.Credit, t.TagId,
                    t.ReviewStatus, t.ParentTransactionId,
                    p.ReviewStatus AS ParentReviewStatus
                FROM Transactions t
                LEFT JOIN Transactions p ON t.ParentTransactionId = p.Id
                WHERE t.Id IN @Ids;";

            const string updateSql = @"
                UPDATE Transactions
                SET TagId = @TargetTagId,
                    PayeeId = @PayeeId,
                    Date = @Date,
                    Debit = @Debit,
                    Credit = @Credit,
                    ReviewStatus = @ReviewStatus,
                    Memo = @Memo
                WHERE Id = @TransactionId;";

            await ExecuteWriteInTransactionAsync(async (connection, transaction, cancelToken) =>
            {
                // Fetch existing rows in safe chunks so huge bulk edits never hit SQLite's parameter limit.
                var existingRows = new Dictionary<int, ExistingRowSnapshot>(correctionList.Count);
                var distinctIds = correctionList.Select(c => c.TransactionId).Distinct().ToList();

                foreach (var idChunk in distinctIds.Chunk(SqliteInClauseChunkSize))
                {
                    var rows = await connection.QueryAsync<ExistingRowSnapshot>(
                        new CommandDefinition(fetchSql, new { Ids = idChunk }, transaction: transaction, cancellationToken: cancelToken));

                    foreach (var row in rows)
                    {
                        existingRows[row.Id] = row;
                    }
                }

                // Build sanitized update payloads with server-computed ReviewStatus flags.
                var sanitizedUpdates = new List<TransactionCorrectionDTO>(correctionList.Count);

                foreach (var correction in correctionList)
                {
                    if (!existingRows.TryGetValue(correction.TransactionId, out var existing))
                        throw new InvalidOperationException($"Transaction #{correction.TransactionId} was not found.");

                    bool isTransferParent = existing.ReviewStatus.HasFlag(ReviewFlags.IsTransferParent);
                    bool isTransferLeg = existing.ParentReviewStatus.HasValue &&
                                         existing.ParentReviewStatus.Value.HasFlag(ReviewFlags.IsTransferParent);

                    bool isSplitParent = existing.ReviewStatus.HasFlag(ReviewFlags.IsSplitParent);
                    bool isSplitChild = existing.ParentReviewStatus.HasValue &&
                                        existing.ParentReviewStatus.Value.HasFlag(ReviewFlags.IsSplitParent);

                    // GUARD 1: Split Parents and Split Children cannot change Date, Debit, or Credit.
                    if ((isSplitParent || isSplitChild) &&
                        (existing.Debit != correction.Debit ||
                         existing.Credit != correction.Credit ||
                         existing.Date.Date != correction.Date.Date))
                    {
                        throw new InvalidOperationException(
                            $"Cannot modify Date, Debit, or Credit on split transaction #{correction.TransactionId}. Revert the split first.");
                    }

                    // GUARD 2: Transfer Parents and Transfer Legs cannot change Debit, Credit, or Tag.
                    if ((isTransferParent || isTransferLeg) &&
                        (existing.Debit != correction.Debit ||
                         existing.Credit != correction.Credit ||
                         existing.TagId != correction.TargetTagId))
                    {
                        throw new InvalidOperationException(
                            $"Cannot modify Debit, Credit, or Tag on linked transfer #{correction.TransactionId}. Unlink the transfer first.");
                    }

                    // SERVER-SIDE FLAG RECALCULATION:
                    // Never blindly trust the UI's ReviewStatus. Keep structural/text flags intact,
                    // and turn each error bit on or off strictly based on the values being saved.
                    // Example: fixing an InvalidAmount on a row that also has MissingTag keeps MissingTag active.
                    // TransferParents are structural folders (Debit == Credit, PayeeId == null),
                    // so they retain IsTransferParent without triggering single-sided/payee flags.

                    ReviewFlags recalculatedFlags;
                    if (isTransferParent)
                    {
                        recalculatedFlags = ReviewFlags.IsTransferParent;
                    }
                    else
                    {
                        recalculatedFlags = existing.ReviewStatus &
                                            (ReviewFlags.StructuralParentMask | ReviewFlags.InvalidDescription);

                        bool hasValidSingleSidedAmount =
                            (correction.Debit > 0m && correction.Credit == 0m) ||
                            (correction.Credit > 0m && correction.Debit == 0m);

                        if (!hasValidSingleSidedAmount)
                            recalculatedFlags |= ReviewFlags.InvalidAmount;

                        if (correction.Date == default)
                            recalculatedFlags |= ReviewFlags.InvalidDate;

                        if (correction.Credit > 0m && (!correction.PayeeId.HasValue || correction.PayeeId.Value <= 0))
                            recalculatedFlags |= ReviewFlags.MissingPayee;

                        if (!correction.TargetTagId.HasValue || correction.TargetTagId.Value <= 0)
                            recalculatedFlags |= ReviewFlags.MissingTag;
                    }
                    sanitizedUpdates.Add(correction with { ReviewStatus = recalculatedFlags });
                }

                var cmd = new CommandDefinition(
                    updateSql,
                    sanitizedUpdates,
                    transaction: transaction,
                    cancellationToken: cancelToken
                );
                await connection.ExecuteAsync(cmd);
            }, conn, tx, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to execute bulk transaction update for {Count} records.", correctionList.Count);
            throw;
        }
    }

    // -------------------------------------------------------------------------
    // PHASE 9: SPLITS & TRANSFERS
    // -------------------------------------------------------------------------

    /// <summary>
    /// Splits a single transaction into multiple child transactions atomically.
    /// Enforces a strict math guardrail to ensure the split amounts exactly match the parent.
    /// </summary>
    public async Task SplitTransactionAsync(
        int originalId,
        List<Transaction> children,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (children == null || children.Count < 2)
            throw new InvalidOperationException("At least two split lines are required.");

        try
        {
            await ExecuteWriteInTransactionAsync(async (connection, transaction, cancelToken) =>
            {
                var parent = await connection.QuerySingleOrDefaultAsync<Transaction>(
                    new CommandDefinition(
                        @"SELECT Id, Debit, Credit, AccountId, ImportBatchId, Date, Source,
                                 TransactionHash, ReviewStatus, ParentTransactionId, LinkedTransactionId
                          FROM Transactions WHERE Id = @Id;",
                        new { Id = originalId },
                        transaction: transaction,
                        cancellationToken: cancelToken));

                if (parent == null)
                    throw new InvalidOperationException($"Parent transaction {originalId} not found.");

                // State, Critical-Error & Idempotency Guards
                if ((parent.ReviewStatus & CriticalErrorFlags) != 0)
                    throw new InvalidOperationException("Cannot split a transaction with critical errors. Fix the date/amount first.");

                bool parentHasValidAmount =
                    (parent.Debit > 0m && parent.Credit == 0m) ||
                    (parent.Credit > 0m && parent.Debit == 0m);

                if (!parentHasValidAmount)
                    throw new InvalidOperationException("Cannot split a transaction with a zero or dual-sided amount.");

                if (parent.ParentTransactionId.HasValue)
                    throw new InvalidOperationException("Cannot split a child split transaction.");

                if (parent.ReviewStatus.HasFlag(ReviewFlags.IsTransferParent))
                    throw new InvalidOperationException("Cannot split a linked transfer.");

                if (parent.ReviewStatus.HasFlag(ReviewFlags.IsSplitParent))
                {
                    var existingChildren = await connection.ExecuteScalarAsync<int>(
                        new CommandDefinition(
                            "SELECT COUNT(1) FROM Transactions WHERE ParentTransactionId = @Id;",
                            new { Id = originalId },
                            transaction: transaction,
                            cancellationToken: cancelToken));

                    if (existingChildren > 0)
                        throw new InvalidOperationException($"Transaction {originalId} is already split. Revert the existing split first.");
                }

                // Strict Math Guardrail: every child must be positive and the total must match the parent to the exact cent.
                if (children.Any(c => c.Debit < 0 || c.Credit < 0 || (c.Debit == 0 && c.Credit == 0)))
                    throw new InvalidOperationException("Each split line must have a positive amount.");

                if (parent.Debit != children.Sum(c => c.Debit) || parent.Credit != children.Sum(c => c.Credit))
                    throw new InvalidOperationException("Split math mismatch. The sum of the children must exactly equal the parent's Debit/Credit.");

                // Flag the parent as IsSplitParent (16) so balances ignore it and count the children instead.
                await connection.ExecuteAsync(
                    new CommandDefinition(
                        "UPDATE Transactions SET ReviewStatus = (ReviewStatus | 16) WHERE Id = @Id;",
                        new { Id = originalId },
                        transaction: transaction,
                        cancellationToken: cancelToken));

                var now = DateTime.UtcNow;
                for (int i = 0; i < children.Count; i++)
                {
                    var child = children[i];
                    child.ParentTransactionId = originalId;
                    child.AccountId = parent.AccountId;
                    child.ImportBatchId = parent.ImportBatchId;
                    child.Date = parent.Date;
                    child.Source = parent.Source;
                    child.TransactionHash = $"{parent.TransactionHash}_split_{i + 1}";
                    child.CreatedDate = now;
                }

                const string insertSql = @"
                    INSERT INTO Transactions (
                        Date, AccountId, Description, Source, Credit, Debit, ImportBatchId,
                        TagId, PayeeId, TransactionHash, CreatedDate, ReviewStatus, RawAmountText, Memo, ParentTransactionId
                    ) VALUES (
                        @Date, @AccountId, @Description, @Source, @Credit, @Debit, @ImportBatchId,
                        @TagId, @PayeeId, @TransactionHash, @CreatedDate, @ReviewStatus, @RawAmountText, @Memo, @ParentTransactionId
                    );";

                await connection.ExecuteAsync(new CommandDefinition(insertSql, children, transaction: transaction, cancellationToken: cancelToken));
            }, conn, tx, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to split transaction ID {OriginalId} into {ChildCount} children.", originalId, children.Count);
            throw;
        }
    }

    public async Task RevertSplitAsync(
    int parentTransactionId,
    IDbConnection? conn = null,
    IDbTransaction? tx = null,
    CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        try
        {
            await ExecuteWriteInTransactionAsync(async (connection, transaction, cancelToken) =>
            {
                var reviewStatus = await connection.QuerySingleOrDefaultAsync<ReviewFlags?>(
                    new CommandDefinition(
                        "SELECT ReviewStatus FROM Transactions WHERE Id = @ParentId;",
                        new { ParentId = parentTransactionId },
                        transaction: transaction,
                        cancellationToken: cancelToken));

                if (!reviewStatus.HasValue || !reviewStatus.Value.HasFlag(ReviewFlags.IsSplitParent))
                    return; // Idempotent no-op (and prevents accidental deletion of transfer legs)

                await connection.ExecuteAsync(new CommandDefinition(
                    "DELETE FROM Transactions WHERE ParentTransactionId = @ParentId;",
                    new { ParentId = parentTransactionId },
                    transaction: transaction,
                    cancellationToken: cancelToken));

                await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE Transactions SET ReviewStatus = (ReviewStatus & ~16) WHERE Id = @ParentId;",
                    new { ParentId = parentTransactionId },
                    transaction: transaction,
                    cancellationToken: cancelToken));
            }, conn, tx, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to revert split for parent transaction ID {ParentId}.", parentTransactionId);
            throw;
        }
    }

    /// <summary>
    /// Links a Debit transaction to a Credit transaction to form a transfer,
    /// applying a fallback Transfer tag and mapping their LinkedTransactionId.
    /// </summary>
    public async Task LinkTransferAsync(
    int debitTransactionId,
    int creditTransactionId,
    int systemTransferTagId,
    string? memo = null,
    IDbConnection? conn = null,
    IDbTransaction? tx = null,
    CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (debitTransactionId == creditTransactionId)
            throw new InvalidOperationException("Cannot link a transaction to itself.");

        try
        {
            await ExecuteWriteInTransactionAsync(async (connection, transaction, cancelToken) =>
            {
                const string selectSql = @"
                SELECT Id, Date, AccountId, Debit, Credit, ParentTransactionId, ReviewStatus, Memo
                FROM Transactions
                WHERE Id IN (@DebitId, @CreditId);";

                var rows = (await connection.QueryAsync<Transaction>(
                    new CommandDefinition(
                        selectSql,
                        new { DebitId = debitTransactionId, CreditId = creditTransactionId },
                        transaction: transaction,
                        cancellationToken: cancelToken)))
                    .ToDictionary(t => t.Id);

                if (!rows.TryGetValue(debitTransactionId, out var debitTx) ||
                    !rows.TryGetValue(creditTransactionId, out var creditTx))
                {
                    throw new InvalidOperationException("One or both transactions were not found.");
                }

                // Idempotent no-op if both legs already belong to the same TransferParent.
                if (debitTx.ParentTransactionId.HasValue &&
                    debitTx.ParentTransactionId == creditTx.ParentTransactionId)
                {
                    var parentFlags = await connection.QuerySingleOrDefaultAsync<ReviewFlags?>(
                        new CommandDefinition(
                            "SELECT ReviewStatus FROM Transactions WHERE Id = @Id;",
                            new { Id = debitTx.ParentTransactionId.Value },
                            transaction: transaction,
                            cancellationToken: cancelToken));

                    if (parentFlags.HasValue && parentFlags.Value.HasFlag(ReviewFlags.IsTransferParent))
                        return;
                }

                // Structural & Conflict Guards
                if (debitTx.ParentTransactionId.HasValue || creditTx.ParentTransactionId.HasValue ||
                    debitTx.IsStructuralParent || creditTx.IsStructuralParent)
                {
                    throw new InvalidOperationException("Cannot link a split or already-linked transaction as a transfer.");
                }

                if (!debitTx.AccountId.HasValue || !creditTx.AccountId.HasValue)
                    throw new InvalidOperationException("Transfer legs must belong to valid accounts.");

                if (debitTx.AccountId == creditTx.AccountId)
                    throw new InvalidOperationException("Cannot link two transactions from the same account as a transfer.");

                if ((debitTx.ReviewStatus & CriticalErrorFlags) != 0 || (creditTx.ReviewStatus & CriticalErrorFlags) != 0)
                    throw new InvalidOperationException("Cannot link a transaction with critical errors. Fix the errors first.");

                if (debitTx.Debit <= 0m || debitTx.Credit != 0m ||
                    creditTx.Credit <= 0m || creditTx.Debit != 0m ||
                    debitTx.Debit != creditTx.Credit)
                {
                    throw new InvalidOperationException(
                        $"Transfer mismatch: Debit ({debitTx.Debit:N2}) must be positive, single-sided, and equal Credit ({creditTx.Credit:N2}).");
                }

                // Build human-readable, SQL-searchable summary: "FromAccount → ToAccount"
                var accountLabels = (await connection.QueryAsync<(int Id, string? EntityName, string? AccountType)>(
                    new CommandDefinition(
                        "SELECT Id, EntityName, AccountType FROM Accounts WHERE Id IN (@FromId, @ToId);",
                        new { FromId = debitTx.AccountId.Value, ToId = creditTx.AccountId.Value },
                        transaction: transaction,
                        cancellationToken: cancelToken)))
                    .ToDictionary(
                        a => a.Id,
                        a => string.IsNullOrWhiteSpace(a.AccountType)
                            ? (a.EntityName ?? $"Account {a.Id}")
                            : $"{a.EntityName ?? "Account"} ({a.AccountType})");

                var fromLabel = accountLabels.TryGetValue(debitTx.AccountId.Value, out var fl) ? fl : $"Account {debitTx.AccountId.Value}";
                var toLabel = accountLabels.TryGetValue(creditTx.AccountId.Value, out var tl) ? tl : $"Account {creditTx.AccountId.Value}";
                var summary = $"{fromLabel} → {toLabel}";
                var trimmedMemo = string.IsNullOrWhiteSpace(memo) ? null : memo.Trim();

                var minId = Math.Min(debitTransactionId, creditTransactionId);
                var maxId = Math.Max(debitTransactionId, creditTransactionId);
                var hash = $"XFER_PARENT_{minId}_{maxId}_{Guid.NewGuid():N}";

                // 1. Insert the persisted TransferParent folder (AccountId = NULL, ImportBatchId = NULL).
                const string insertParentSql = @"
                INSERT INTO Transactions (
                    Date, AccountId, Description, Source,
                    Credit, Debit, ImportBatchId, TagId, PayeeId,
                    TransactionHash, CreatedDate, ReviewStatus, RawAmountText,
                    Memo, ParentTransactionId, LinkedTransactionId
                )
                VALUES (
                    @Date, NULL, @Summary, @Summary,
                    @Credit, @Debit, NULL, @TagId, NULL,
                    @Hash, @CreatedDate, @ReviewStatus, @RawAmountText,
                    @Memo, NULL, NULL
                );
                SELECT last_insert_rowid();";

                var parentId = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                    insertParentSql,
                    new
                    {
                        Date = debitTx.Date.ToString("yyyy-MM-dd"),
                        Summary = summary,
                        Credit = creditTx.Credit,
                        Debit = debitTx.Debit,
                        TagId = systemTransferTagId,
                        Hash = hash,
                        CreatedDate = DateTime.UtcNow,
                        ReviewStatus = (int)ReviewFlags.IsTransferParent,
                        RawAmountText = $"Transfer: {debitTx.Debit:F2}",
                        Memo = trimmedMemo
                    },
                    transaction: transaction,
                    cancellationToken: cancelToken));

                // 2. Attach both real legs to the TransferParent, apply Transfer tag, clear MissingTag (8).
                const string attachLegsSql = @"
                UPDATE Transactions
                SET ParentTransactionId = @ParentId,
                    LinkedTransactionId = NULL,
                    TagId = @TagId,
                    Memo = CASE WHEN @Memo IS NOT NULL AND @Memo != '' THEN @Memo ELSE Memo END,
                    ReviewStatus = (ReviewStatus & ~8)
                WHERE Id IN (@DebitId, @CreditId);";

                await connection.ExecuteAsync(new CommandDefinition(
                    attachLegsSql,
                    new
                    {
                        ParentId = parentId,
                        TagId = systemTransferTagId,
                        Memo = trimmedMemo,
                        DebitId = debitTransactionId,
                        CreditId = creditTransactionId
                    },
                    transaction: transaction,
                    cancellationToken: cancelToken));
            }, conn, tx, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to link transfer between Debit ID {DebitId} and Credit ID {CreditId}.", debitTransactionId, creditTransactionId);
            throw;
        }
    }

    /// <summary>
    /// Unlinks a transfer whether the caller passes the TransferParent ID or any child leg ID.
    /// Clears ParentTransactionId on all legs BEFORE deleting the parent so ON DELETE CASCADE
    /// never touches real bank rows.
    /// </summary>
    public async Task UnlinkTransferAsync(
        int transactionId,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        try
        {
            await ExecuteWriteInTransactionAsync(async (connection, transaction, cancelToken) =>
            {
                const string fetchSql = "SELECT Id, ParentTransactionId, ReviewStatus FROM Transactions WHERE Id = @Id;";
                var row = await connection.QuerySingleOrDefaultAsync<Transaction>(
                    new CommandDefinition(fetchSql, new { Id = transactionId }, transaction: transaction, cancellationToken: cancelToken));

                if (row == null)
                    return;

                int? transferParentId = null;

                if (row.ReviewStatus.HasFlag(ReviewFlags.IsTransferParent))
                {
                    transferParentId = row.Id;
                }
                else if (row.ParentTransactionId.HasValue)
                {
                    var parentFlags = await connection.QuerySingleOrDefaultAsync<ReviewFlags?>(
                        new CommandDefinition(
                            "SELECT ReviewStatus FROM Transactions WHERE Id = @ParentId;",
                            new { ParentId = row.ParentTransactionId.Value },
                            transaction: transaction,
                            cancellationToken: cancelToken));

                    if (parentFlags.HasValue && parentFlags.Value.HasFlag(ReviewFlags.IsTransferParent))
                    {
                        transferParentId = row.ParentTransactionId.Value;
                    }
                }

                if (!transferParentId.HasValue)
                    return; // Already unlinked or not a transfer (safe no-op)

                // CRITICAL ORDER: Detach legs first, then delete the synthetic TransferParent.
                await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE Transactions SET ParentTransactionId = NULL, LinkedTransactionId = NULL WHERE ParentTransactionId = @ParentId;",
                    new { ParentId = transferParentId.Value },
                    transaction: transaction,
                    cancellationToken: cancelToken));

                await connection.ExecuteAsync(new CommandDefinition(
                    "DELETE FROM Transactions WHERE Id = @ParentId;",
                    new { ParentId = transferParentId.Value },
                    transaction: transaction,
                    cancellationToken: cancelToken));
            }, conn, tx, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to unlink transfer for transaction ID {TransactionId}.", transactionId);
            throw;
        }
    }

    public async Task ReassignTransactionsToFallbackTagAsync(
        int oldTagId,
        int fallbackTagId,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        try
        {
            const string sql = @"
                UPDATE Transactions
                SET TagId = @FallbackTagId
                WHERE TagId = @OldTagId;";

            await ExecuteWriteInTransactionAsync(async (connection, transaction, cancelToken) =>
            {
                var cmd = new CommandDefinition(
                    sql,
                    new { OldTagId = oldTagId, FallbackTagId = fallbackTagId },
                    transaction: transaction,
                    cancellationToken: cancelToken
                );
                await connection.ExecuteAsync(cmd);
            }, conn, tx, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to reassign transactions from Tag ID {OldTagId} to fallback Tag ID {FallbackTagId}.", oldTagId, fallbackTagId);
            throw;
        }
    }

    public async Task ExecuteRetroactiveSweepAsync(
        string source,
        int tagId,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(source))
            throw new ArgumentException("Source cannot be empty.", nameof(source));

        // Matches our partial index (idx_transactions_sweep_tag):
        // Never touches Linked Transfers or Split Parents so we don't corrupt expense reports.
        const string sql = @"
            UPDATE Transactions
            SET TagId = @TagId,
                ReviewStatus = (ReviewStatus & ~8)
            WHERE Source = @Source
              AND TagId IS NULL
              AND ParentTransactionId IS NULL
              AND (ReviewStatus & 80) = 0;";

        try
        {
            _logger.LogDebug("Executing retroactive sweep for Source '{Source}' to TagId {TagId}.", source, tagId);

            await ExecuteWriteInTransactionAsync(async (connection, transaction, cancelToken) =>
            {
                var cmd = new CommandDefinition(
                    sql,
                    new { Source = source, TagId = tagId },
                    transaction: transaction,
                    cancellationToken: cancelToken
                );
                await connection.ExecuteAsync(cmd);
            }, conn, tx, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to execute retroactive sweep for Source '{Source}' to TagId {TagId}.", source, tagId);
            throw;
        }
    }

    public Task<IReadOnlyList<Transaction>> GetSplitChildrenByParentIdsAsync(
    IReadOnlyList<int> parentIds,
    IDbConnection? conn = null,
    IDbTransaction? tx = null,
    CancellationToken ct = default)
    => GetChildrenByParentIdsAsync(parentIds, conn, tx, ct);

    public async Task<IReadOnlyList<Transaction>> GetChildrenByParentIdsAsync(
        IReadOnlyList<int> parentIds,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (parentIds == null || parentIds.Count == 0)
            return Array.Empty<Transaction>();

        try
        {
            var distinctIds = parentIds.Distinct().ToList();
            var sql = $@"
            SELECT {TransactionSelectColumns}
            FROM Transactions t
            WHERE t.ParentTransactionId IN @ParentIds
            ORDER BY t.ParentTransactionId ASC,
                     CASE WHEN t.Debit > 0 THEN 0 ELSE 1 END ASC,
                     t.Id ASC;";

            async Task<IReadOnlyList<Transaction>> FetchChunkedAsync(
                IDbConnection connection, IDbTransaction? transaction, CancellationToken cancelToken)
            {
                var results = new List<Transaction>(distinctIds.Count * 2);
                foreach (var chunk in distinctIds.Chunk(SqliteInClauseChunkSize))
                {
                    var rows = await connection.QueryAsync<Transaction>(
                        new CommandDefinition(sql, new { ParentIds = chunk }, transaction: transaction, cancellationToken: cancelToken));
                    results.AddRange(rows);
                }
                return results;
            }

            if (conn != null)
                return await FetchChunkedAsync(conn, tx, ct);

            return await _database.ExecuteWithRetryAsync(
                (connection, cancelToken) => FetchChunkedAsync(connection, null, cancelToken), ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch child transactions for {Count} parent IDs.", parentIds.Count);
            throw;
        }
    }

    public async Task<decimal> GetTotalGlobalBalanceAsync(CancellationToken ct = default)
    {
        try
        {
            return await _database.ExecuteWithRetryAsync(async (conn, cancelToken) =>
            {
                // ROUND(..., 2) prevents tiny IEEE-754 floating-point dust (e.g., 1250.0000000000002).
                // Excludes Split Parents ((ReviewStatus & 80) = 0) so split amounts are never double-counted.
                const string sql = "SELECT ROUND(COALESCE(SUM(Credit - Debit), 0), 2) FROM Transactions WHERE (ReviewStatus & 80) = 0;";
                return await conn.ExecuteScalarAsync<decimal>(new CommandDefinition(sql, cancellationToken: cancelToken));
            }, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to calculate total global balance.");
            throw;
        }
    }

    public async Task<decimal> GetAccountsBalanceSumAsync(IReadOnlyList<int> accountIds, CancellationToken ct = default)
    {
        if (accountIds == null || accountIds.Count == 0) return 0m;
        try
        {
            return await _database.ExecuteWithRetryAsync(async (conn, cancelToken) =>
            {
                const string sql = @"
                    SELECT ROUND(COALESCE(SUM(Credit - Debit), 0), 2)
                    FROM Transactions
                    WHERE (ReviewStatus & 80) = 0
                      AND AccountId IN @AccountIds;";
                return await conn.ExecuteScalarAsync<decimal>(
                    new CommandDefinition(sql, new { AccountIds = accountIds }, cancellationToken: cancelToken));
            }, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to calculate total balance for accounts: {AccountIds}.", string.Join(",", accountIds));
            throw;
        }
    }

    public async Task<IReadOnlyList<Transaction>> GetTransactionsByIdsAsync(
        IReadOnlyList<int> ids,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (ids == null || ids.Count == 0)
            return Array.Empty<Transaction>();

        try
        {
            var distinctIds = ids.Distinct().ToList();
            var sql = $@"
                SELECT {TransactionSelectColumns}
                FROM Transactions t
                WHERE t.Id IN @Ids;";

            async Task<IReadOnlyList<Transaction>> FetchChunkedAsync(IDbConnection connection, IDbTransaction? transaction, CancellationToken cancelToken)
            {
                var results = new List<Transaction>(distinctIds.Count);
                foreach (var chunk in distinctIds.Chunk(SqliteInClauseChunkSize))
                {
                    var rows = await connection.QueryAsync<Transaction>(
                        new CommandDefinition(sql, new { Ids = chunk }, transaction: transaction, cancellationToken: cancelToken));
                    results.AddRange(rows);
                }
                return results;
            }

            if (conn != null)
                return await FetchChunkedAsync(conn, tx, ct);

            return await _database.ExecuteWithRetryAsync(
                (connection, cancelToken) => FetchChunkedAsync(connection, null, cancelToken), ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch transactions by IDs ({Count} requested).", ids.Count);
            throw;
        }
    }

    public void InvalidateCache()
    {
        _transactionsCache.Clear();
        _transactionCountCache.Clear();
        _logger.LogInformation("Evicted TransactionService RAM cache due to data mutation.");
    }

    // -------------------------------------------------------------------------
    // PRIVATE HELPER METHODS
    // -------------------------------------------------------------------------

    private async Task ExecuteWriteInTransactionAsync(
        Func<IDbConnection, IDbTransaction, CancellationToken, Task> action,
        IDbConnection? existingConn,
        IDbTransaction? existingTx,
        CancellationToken ct)
    {
        if (existingConn != null && existingTx != null)
        {
            // Participating in a parent transaction: caller owns Commit and InvalidateCache().
            await action(existingConn, existingTx, ct);
            return;
        }

        await _database.ExecuteInTransactionWithRetryAsync(action, ct);
        InvalidateCache();
    }

    private async Task<T> ExecuteDbActionAsync<T>(
        Func<IDbConnection, IDbTransaction?, CancellationToken, Task<T>> action,
        IDbConnection? existingConn,
        IDbTransaction? existingTx,
        CancellationToken ct)
    {
        if (existingConn != null)
        {
            return await action(existingConn, existingTx, ct);
        }

        return await _database.ExecuteWithRetryAsync(
            (connection, cancelToken) => action(connection, null, cancelToken), ct);
    }

    private static string GetCacheKey(TransactionFilterArgs args)
    {
        var batches = args.BatchIds is { Count: > 0 } ? string.Join(",", args.BatchIds.OrderBy(x => x)) : "";
        var accounts = args.AccountIds is { Count: > 0 } ? string.Join(",", args.AccountIds.OrderBy(x => x)) : "";
        var tags = args.TagIds is { Count: > 0 } ? string.Join(",", args.TagIds.OrderBy(x => x)) : "";
        var payees = args.PayeeIds is { Count: > 0 } ? string.Join(",", args.PayeeIds.OrderBy(x => x)) : "";

        return $"FILTER:B[{batches}]_A[{accounts}]_T[{tags}]_P[{payees}]_TY[{(int)args.TypeFilter}]_{args.Source}_{args.SearchText}_{args.IsTriageMode}_{(int?)args.SpecificError}_{args.DateFrom:yyyyMMdd}_{args.DateTo:yyyyMMdd}_{args.SortBy}_{args.SortDescending}_{args.Limit}_{args.Offset}";
    }

    private static string GetCountCacheKey(TransactionFilterArgs args)
    {
        var batches = args.BatchIds is { Count: > 0 } ? string.Join(",", args.BatchIds.OrderBy(x => x)) : "";
        var accounts = args.AccountIds is { Count: > 0 } ? string.Join(",", args.AccountIds.OrderBy(x => x)) : "";
        var tags = args.TagIds is { Count: > 0 } ? string.Join(",", args.TagIds.OrderBy(x => x)) : "";
        var payees = args.PayeeIds is { Count: > 0 } ? string.Join(",", args.PayeeIds.OrderBy(x => x)) : "";

        return $"COUNT:B[{batches}]_A[{accounts}]_T[{tags}]_P[{payees}]_TY[{(int)args.TypeFilter}]_{args.Source}_{args.SearchText}_{args.IsTriageMode}_{(int?)args.SpecificError}_{args.DateFrom:yyyyMMdd}_{args.DateTo:yyyyMMdd}";
    }

    /// <summary>
    /// Builds the WHERE clause shared by both the page query and the count query.
    /// Expects the outer table to be aliased as 't' (FROM Transactions t) so child EXISTS checks
    /// work identically in both queries without crashing.
    /// </summary>
    private static (List<string> Conditions, DynamicParameters Parameters) GenerateFilterParameters(TransactionFilterArgs args)
    {
        var conditions = new List<string>();
        var parameters = new DynamicParameters();

        // Always paginate top-level rows only; split children are hydrated in one batched query underneath their parent.
        conditions.Add("t.ParentTransactionId IS NULL");

        if (args.BatchIds is { Count: > 0 })
        {
            conditions.Add(@"(t.ImportBatchId IN @BatchIds OR EXISTS (
                SELECT 1 FROM Transactions c
                WHERE c.ParentTransactionId = t.Id
                AND c.ImportBatchId IN @BatchIds
            ))");
            parameters.Add("@BatchIds", args.BatchIds);
        }

        if (args.AccountIds is { Count: > 0 })
        {
            conditions.Add(@"(t.AccountId IN @AccountIds OR EXISTS (
                SELECT 1 FROM Transactions c
                WHERE c.ParentTransactionId = t.Id
                AND c.AccountId IN @AccountIds
            ))");
            parameters.Add("@AccountIds", args.AccountIds);
        }

        if (args.TagIds is { Count: > 0 })
        {
            conditions.Add(@"(t.TagId IN @TagIds OR EXISTS (
                SELECT 1 FROM Transactions c
                WHERE c.ParentTransactionId = t.Id
                  AND c.TagId IN @TagIds
            ))");
            parameters.Add("@TagIds", args.TagIds);
        }

        if (args.PayeeIds is { Count: > 0 })
        {
            conditions.Add(@"(t.PayeeId IN @PayeeIds OR EXISTS (
                SELECT 1 FROM Transactions c
                WHERE c.ParentTransactionId = t.Id
                  AND c.PayeeId IN @PayeeIds
            ))");
            parameters.Add("@PayeeIds", args.PayeeIds);
        }

        if (!string.IsNullOrWhiteSpace(args.Source))
        {
            conditions.Add("t.Source = @Source");
            parameters.Add("@Source", args.Source);
        }

        if (!string.IsNullOrWhiteSpace(args.SearchText))
        {
            // Escape SQLite wildcard characters so searching for "50%" or "foo_bar" matches literally.
            var escaped = args.SearchText
                .Replace("\\", "\\\\")
                .Replace("%", "\\%")
                .Replace("_", "\\_");

            conditions.Add(@"(t.Description LIKE @SearchText ESCAPE '\'
                OR t.Source LIKE @SearchText ESCAPE '\'
                OR t.Memo LIKE @SearchText ESCAPE '\'
                OR EXISTS (
                    SELECT 1 FROM Transactions c
                    WHERE c.ParentTransactionId = t.Id
                      AND (c.Description LIKE @SearchText ESCAPE '\'
                        OR c.Source LIKE @SearchText ESCAPE '\'
                        OR c.Memo LIKE @SearchText ESCAPE '\')
                ))");
            parameters.Add("@SearchText", $"%{escaped}%");
        }

        // Bitwise evaluation for Dashboard triage links (also checks split children).
        if (args.SpecificError.HasValue && args.SpecificError.Value != ReviewFlags.None)
        {
            conditions.Add(@"((t.ReviewStatus & @ErrorFlag) = @ErrorFlag OR EXISTS (
                SELECT 1 FROM Transactions c
                WHERE c.ParentTransactionId = t.Id
                  AND (c.ReviewStatus & @ErrorFlag) = @ErrorFlag
            ))");
            parameters.Add("@ErrorFlag", (int)args.SpecificError.Value);
        }
        else if (args.IsTriageMode.HasValue && args.IsTriageMode.Value)
        {
            conditions.Add(@"((t.ReviewStatus & ~80) > 0 OR EXISTS (
                SELECT 1 FROM Transactions c
                WHERE c.ParentTransactionId = t.Id
                AND (c.ReviewStatus & ~80) > 0
            ))");
        }

        if (args.DateFrom.HasValue)
        {
            conditions.Add("t.Date >= @DateFrom");
            parameters.Add("@DateFrom", args.DateFrom.Value.ToString("yyyy-MM-dd"));
        }

        if (args.DateTo.HasValue)
        {
            conditions.Add("t.Date <= @DateTo");
            parameters.Add("@DateTo", args.DateTo.Value.ToString("yyyy-MM-dd"));
        }

        // Filter specifically for Split Parents or Linked Transfers
        if (args.TypeFilter == TransactionTypeFilter.SplitsOnly)
        {
            conditions.Add("(t.ReviewStatus & 16) = 16");
        }
        else if (args.TypeFilter == TransactionTypeFilter.TransfersOnly)
        {
            conditions.Add("(t.ReviewStatus & 64) = 64");
        }

        return (conditions, parameters);
    }

    private async Task<int> BuildAndExecuteFilterCountQueryAsync(
        IDbConnection connection,
        IDbTransaction? transaction,
        TransactionFilterArgs args,
        CancellationToken ct)
    {
        var (conditions, parameters) = GenerateFilterParameters(args);

        // Aliased as 't' so EXISTS subqueries resolve t.Id cleanly.
        var sql = "SELECT COUNT(1) FROM Transactions t";
        if (conditions.Count > 0)
        {
            sql += " WHERE " + string.Join(" AND ", conditions);
        }

        var cmd = new CommandDefinition(sql, parameters, transaction: transaction, cancellationToken: ct);
        return await connection.ExecuteScalarAsync<int>(cmd);
    }

    private async Task<List<Transaction>> BuildAndExecuteFilterQueryAsync(
        IDbConnection connection,
        IDbTransaction? transaction,
        TransactionFilterArgs args,
        CancellationToken ct)
    {
        var (conditions, parameters) = GenerateFilterParameters(args);

        // Queries the base Transactions table directly instead of vw_TransactionBalances.
        // This lets SQLite use idx_transactions_toplevel_date and stop after LIMIT rows
        // instead of scanning the entire table to compute an unused RunningBalance column.
        var sql = $"SELECT {TransactionSelectColumns} FROM Transactions t";

        if (conditions.Count > 0)
        {
            sql += " WHERE " + string.Join(" AND ", conditions);
        }

        var direction = args.SortDescending ? "DESC" : "ASC";
        var orderBy = args.SortBy switch
        {
            "Debit" => $"ORDER BY t.Debit {direction}, t.Date DESC, t.Id DESC",
            "Credit" => $"ORDER BY t.Credit {direction}, t.Date DESC, t.Id DESC",
            _ => $"ORDER BY t.Date {direction}, t.Id {direction}"
        };

        sql += $" {orderBy}";

        if (args.Limit.HasValue)
        {
            sql += " LIMIT @Limit";
            parameters.Add("@Limit", args.Limit.Value);

            if (args.Offset.HasValue)
            {
                sql += " OFFSET @Offset";
                parameters.Add("@Offset", args.Offset.Value);
            }
        }

        var cmd = new CommandDefinition(sql, parameters, transaction: transaction, cancellationToken: ct);
        var transactions = await connection.QueryAsync<Transaction>(cmd);
        return transactions.ToList();
    }

    public void Dispose()
    {
        _broker.Unregister<ProfileSwappedMessage>(this);
        GC.SuppressFinalize(this);
    }
}