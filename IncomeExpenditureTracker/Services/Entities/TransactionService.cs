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
                const string sql = "DELETE FROM Transactions WHERE ImportBatchId = @BatchId;";
                var cmd = new CommandDefinition(
                    sql,
                    new { BatchId = batchId },
                    transaction: transaction,
                    cancellationToken: cancelToken
                );
                await connection.ExecuteAsync(cmd);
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
                SELECT Id, Date, Debit, Credit, TagId, ReviewStatus, ParentTransactionId, LinkedTransactionId
                FROM Transactions
                WHERE Id IN @Ids;";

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
                var existingRows = new Dictionary<int, Transaction>(correctionList.Count);
                var distinctIds = correctionList.Select(c => c.TransactionId).Distinct().ToList();

                foreach (var idChunk in distinctIds.Chunk(SqliteInClauseChunkSize))
                {
                    var rows = await connection.QueryAsync<Transaction>(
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

                    // GUARD 1: Split Parents and Split Children cannot change Date, Debit, or Credit
                    // because that would break the rule that Sum(Children) == Parent.
                    bool isSplitFamily = existing.ParentTransactionId.HasValue ||
                                         existing.ReviewStatus.HasFlag(ReviewFlags.IsSplitParent);

                    if (isSplitFamily &&
                        (existing.Debit != correction.Debit ||
                         existing.Credit != correction.Credit ||
                         existing.Date.Date != correction.Date.Date))
                    {
                        throw new InvalidOperationException(
                            $"Cannot modify Date, Debit, or Credit on split transaction #{correction.TransactionId}. Revert the split first.");
                    }

                    // GUARD 2: Linked Transfers cannot change Debit, Credit, or Tag
                    // because both sides must stay equal and tagged as "Transfer" for accurate expense reports.
                    if (existing.LinkedTransactionId.HasValue &&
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
                    var recalculatedFlags = existing.ReviewStatus & (ReviewFlags.IsSplitParent | ReviewFlags.InvalidDescription);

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

                if (parent.LinkedTransactionId.HasValue)
                    throw new InvalidOperationException("Cannot split a linked transfer transaction.");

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
                // 1. Delete all child split rows belonging to this parent.
                await connection.ExecuteAsync(new CommandDefinition(
                    "DELETE FROM Transactions WHERE ParentTransactionId = @ParentId;",
                    new { ParentId = parentTransactionId },
                    transaction: transaction,
                    cancellationToken: cancelToken));

                // 2. Clear the IsSplitParent (16) bit so the parent counts toward balances again.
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
                // Fetch both legs in a single SQLite round-trip instead of two separate queries.
                const string selectSql = @"
                    SELECT Id, AccountId, Debit, Credit, ParentTransactionId, LinkedTransactionId, ReviewStatus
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

                // Idempotent no-op if this exact pair is already linked to each other.
                if (debitTx.LinkedTransactionId == creditTransactionId && creditTx.LinkedTransactionId == debitTransactionId)
                    return;

                // Conflict, Critical-Error & Structural Guards
                if (debitTx.LinkedTransactionId.HasValue || creditTx.LinkedTransactionId.HasValue)
                    throw new InvalidOperationException("One or both transactions are already linked to another transfer.");

                if (debitTx.AccountId == creditTx.AccountId)
                    throw new InvalidOperationException("Cannot link two transactions from the same account as a transfer.");

                if (debitTx.ReviewStatus.HasFlag(ReviewFlags.IsSplitParent) || creditTx.ReviewStatus.HasFlag(ReviewFlags.IsSplitParent) ||
                    debitTx.ParentTransactionId.HasValue || creditTx.ParentTransactionId.HasValue)
                {
                    throw new InvalidOperationException("Cannot link a split transaction as a transfer.");
                }

                if ((debitTx.ReviewStatus & CriticalErrorFlags) != 0 || (creditTx.ReviewStatus & CriticalErrorFlags) != 0)
                    throw new InvalidOperationException("Cannot link a transaction with critical errors. Fix the errors first.");

                if (debitTx.Debit <= 0m || debitTx.Credit != 0m ||
                    creditTx.Credit <= 0m || creditTx.Debit != 0m ||
                    debitTx.Debit != creditTx.Credit)
                {
                    throw new InvalidOperationException(
                        $"Transfer mismatch: Debit ({debitTx.Debit:N2}) must be positive, single-sided, and equal Credit ({creditTx.Credit:N2}).");
                }

                // Cross-link both rows, apply the system Transfer tag, and clear MissingTag (8).
                const string updateSql = @"
                    UPDATE Transactions
                    SET LinkedTransactionId = @LinkedId,
                        TagId = @TagId,
                        Memo = CASE WHEN @Memo IS NOT NULL AND @Memo != '' THEN @Memo ELSE Memo END,
                        ReviewStatus = (ReviewStatus & ~8)
                    WHERE Id = @TargetId;";

                var trimmedMemo = string.IsNullOrWhiteSpace(memo) ? null : memo.Trim();

                await connection.ExecuteAsync(new CommandDefinition(
                    updateSql,
                    new { LinkedId = creditTransactionId, TagId = systemTransferTagId, Memo = trimmedMemo, TargetId = debitTransactionId },
                    transaction: transaction,
                    cancellationToken: cancelToken));

                await connection.ExecuteAsync(new CommandDefinition(
                    updateSql,
                    new { LinkedId = debitTransactionId, TagId = systemTransferTagId, Memo = trimmedMemo, TargetId = creditTransactionId },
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
    /// Removes the bidirectional LinkedTransactionId between a transfer pair so both rows can be edited freely.
    /// Naturally idempotent: calling it on an already-unlinked row exits cleanly.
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
                const string fetchSql = "SELECT Id, LinkedTransactionId FROM Transactions WHERE Id = @Id;";
                var row = await connection.QuerySingleOrDefaultAsync<Transaction>(
                    new CommandDefinition(fetchSql, new { Id = transactionId }, transaction: transaction, cancellationToken: cancelToken));

                if (row == null || !row.LinkedTransactionId.HasValue)
                    return; // Already unlinked (safe no-op)

                const string clearSql = @"
                    UPDATE Transactions
                    SET LinkedTransactionId = NULL
                    WHERE Id IN (@FirstId, @SecondId);";

                await connection.ExecuteAsync(new CommandDefinition(
                    clearSql,
                    new { FirstId = transactionId, SecondId = row.LinkedTransactionId.Value },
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
              AND LinkedTransactionId IS NULL
              AND (ReviewStatus & 16) = 0;";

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

    public async Task<decimal> GetTotalGlobalBalanceAsync(CancellationToken ct = default)
    {
        try
        {
            return await _database.ExecuteWithRetryAsync(async (conn, cancelToken) =>
            {
                // ROUND(..., 2) prevents tiny IEEE-754 floating-point dust (e.g., 1250.0000000000002).
                // Excludes Split Parents ((ReviewStatus & 16) = 0) so split amounts are never double-counted.
                const string sql = "SELECT ROUND(COALESCE(SUM(Credit - Debit), 0), 2) FROM Transactions WHERE (ReviewStatus & 16) = 0;";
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
                    WHERE (ReviewStatus & 16) = 0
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

    public async Task<IReadOnlyList<Transaction>> GetSplitChildrenByParentIdsAsync(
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
            var sql = $@"
                SELECT {TransactionSelectColumns}
                FROM Transactions t
                WHERE t.ParentTransactionId IN @ParentIds
                ORDER BY t.ParentTransactionId ASC, t.Id ASC;";

            if (conn != null)
            {
                var rows = await conn.QueryAsync<Transaction>(
                    new CommandDefinition(sql, new { ParentIds = parentIds }, transaction: tx, cancellationToken: ct));
                return rows.ToList();
            }

            return await _database.ExecuteWithRetryAsync(async (connection, cancelToken) =>
            {
                var rows = await connection.QueryAsync<Transaction>(
                    new CommandDefinition(sql, new { ParentIds = parentIds }, cancellationToken: cancelToken));
                return (IReadOnlyList<Transaction>)rows.ToList();
            }, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch split children for parent IDs: {ParentIds}.", string.Join(",", parentIds));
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
            conditions.Add("t.ImportBatchId IN @BatchIds");
            parameters.Add("@BatchIds", args.BatchIds);
        }

        if (args.AccountIds is { Count: > 0 })
        {
            conditions.Add("t.AccountId IN @AccountIds");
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
            // Ignore IsSplitParent (16) so cleanly split parents do not show up as errors.
            conditions.Add(@"((t.ReviewStatus & ~16) > 0 OR EXISTS (
                SELECT 1 FROM Transactions c
                WHERE c.ParentTransactionId = t.Id
                  AND (c.ReviewStatus & ~16) > 0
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
            conditions.Add("t.LinkedTransactionId IS NOT NULL");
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