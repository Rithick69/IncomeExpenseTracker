using System;
using Dapper;
using System.Linq;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using IncomeExpenditureTracker.Models;
using IncomeExpenditureTracker.Services.Messaging;
using IncomeExpenditureTracker.Services.Database;

namespace IncomeExpenditureTracker.Services.Entities;

// ------------------------------------------------------------
// TRANSACTION SERVICE
// ------------------------------------------------------------
// Handles database operations related to Transactions.
//
// Why this service exists:
// StatementImportService should only handle the import
// workflow (Excel → Parser → Tagging).
//
// All database operations for transactions are centralized here.
//
// Responsibilities:
// • Batch insert transactions
// • Query transactions (with running balance)
// • Delete transactions by import batch
// ------------------------------------------------------------
public class TransactionService : ITransactionService, IDisposable
{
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
        _broker.Register<ProfileSwappedMessage>(this, (message) => InvalidateCache());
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
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to execute bulk transaction insert for {Count} records.", transactions.Count);
            throw;
        }
    }

    /// <summary>
    /// Retrieves a paginated list of transactions based on UI filters.
    /// Utilizes dynamic SQL building and a correlated subquery to dynamically
    /// calculate the RunningBalance for each row without fetching the entire table.
    /// </summary>
    public async Task<List<Transaction>> GetFilteredTransactionsAsync(
        TransactionFilterArgs args,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(args);
        var cacheKey = GetCacheKey(args);

        try
        {
            if (conn != null && tx != null)
            {
                return await ExecuteDbActionAsync(async (connection, transaction, cancelToken) =>
                    await BuildAndExecuteFilterQueryAsync(connection, transaction, args, cancelToken), conn, tx, ct);
            }

            var cachedLazy = _transactionsCache.GetOrAdd(cacheKey, _ => new Lazy<Task<List<Transaction>>>(async () =>
            {
                try
                {
                    return await ExecuteDbActionAsync(async (connection, transaction, cancelToken) =>
                        await BuildAndExecuteFilterQueryAsync(connection, transaction, args, cancelToken), null, null, CancellationToken.None);
                }
                catch
                {
                    _transactionsCache.TryRemove(cacheKey, out var _);
                    throw;
                }
            }, LazyThreadSafetyMode.ExecutionAndPublication));

            return await cachedLazy.Value.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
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
        ArgumentNullException.ThrowIfNull(args);
        var cacheKey = GetCountCacheKey(args);

        try
        {
            if (conn != null && tx != null)
            {
                return await ExecuteDbActionAsync(async (connection, transaction, cancelToken) =>
                    await BuildAndExecuteFilterCountQueryAsync(connection, transaction, args, cancelToken), conn, tx, ct);
            }

            var cachedLazy = _transactionCountCache.GetOrAdd(cacheKey, _ => new Lazy<Task<int>>(async () =>
            {
                try
                {
                    return await ExecuteDbActionAsync(async (connection, transaction, cancelToken) =>
                        await BuildAndExecuteFilterCountQueryAsync(connection, transaction, args, cancelToken), null, null, CancellationToken.None);
                }
                catch
                {
                    _transactionCountCache.TryRemove(cacheKey, out var _);
                    throw;
                }
            }, LazyThreadSafetyMode.ExecutionAndPublication));

            return await cachedLazy.Value.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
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
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[TransactionService] Failed to delete batch transactions");
            throw;
        }
    }

    // -------------------------------------------------------------------------
    // BULK UPDATE / CORRECTIONS (PHASE 9)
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
                SELECT Id, Date, Debit, Credit, ReviewStatus, ParentTransactionId
                FROM Transactions
                WHERE Id IN @Ids;";

            const string sql = @"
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
                var ids = correctionList.Select(c => c.TransactionId).Distinct().ToList();
                var existingRows = (await connection.QueryAsync<Transaction>(
                    new CommandDefinition(fetchSql, new { Ids = ids }, transaction: transaction, cancellationToken: cancelToken)))
                    .ToDictionary(t => t.Id);

                foreach (var correction in correctionList)
                {
                    if (!existingRows.TryGetValue(correction.TransactionId, out var existing))
                        throw new InvalidOperationException($"Transaction #{correction.TransactionId} was not found.");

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
                }

                var cmd = new CommandDefinition(
                    sql,
                    correctionList,
                    transaction: transaction,
                    cancellationToken: cancelToken
                );
                await connection.ExecuteAsync(cmd);
            }, conn, tx, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to execute bulk transaction update for {Count} records.", correctionList.Count());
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

                // State & Idempotency Guards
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

                // Strict Math Guardrail
                if (children.Any(c => c.Debit < 0 || c.Credit < 0 || (c.Debit == 0 && c.Credit == 0)))
                    throw new InvalidOperationException("Each split line must have a positive amount.");

                if (parent.Debit != children.Sum(c => c.Debit) || parent.Credit != children.Sum(c => c.Credit))
                    throw new InvalidOperationException("Split math mismatch. The sum of the children must exactly equal the parent's Debit/Credit.");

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
                // 1. Delete all child splits
                await connection.ExecuteAsync(new CommandDefinition(
                    "DELETE FROM Transactions WHERE ParentTransactionId = @ParentId;",
                    new { ParentId = parentTransactionId },
                    transaction: transaction,
                    cancellationToken: cancelToken));

                // 2. Remove the IsSplitParent flag (16) using bitwise AND NOT (~16)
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
                const string selectSql = "SELECT Id, Debit, Credit, LinkedTransactionId, ReviewStatus FROM Transactions WHERE Id = @Id;";

                var debitTx = await connection.QuerySingleOrDefaultAsync<Transaction>(
                    new CommandDefinition(selectSql, new { Id = debitTransactionId }, transaction: transaction, cancellationToken: cancelToken));
                var creditTx = await connection.QuerySingleOrDefaultAsync<Transaction>(
                    new CommandDefinition(selectSql, new { Id = creditTransactionId }, transaction: transaction, cancellationToken: cancelToken));

                if (debitTx == null || creditTx == null)
                    throw new InvalidOperationException("One or both transactions not found.");

                // Idempotent no-op if already linked to each other
                if (debitTx.LinkedTransactionId == creditTransactionId && creditTx.LinkedTransactionId == debitTransactionId)
                    return;

                // Conflict & state guards
                if (debitTx.LinkedTransactionId.HasValue || creditTx.LinkedTransactionId.HasValue)
                    throw new InvalidOperationException("One or both transactions are already linked to another transfer.");

                if (debitTx.ReviewStatus.HasFlag(ReviewFlags.IsSplitParent) || creditTx.ReviewStatus.HasFlag(ReviewFlags.IsSplitParent))
                    throw new InvalidOperationException("Cannot link a split parent transaction as a transfer.");

                if (debitTx.Debit <= 0 || creditTx.Credit <= 0 || debitTx.Debit != creditTx.Credit)
                    throw new InvalidOperationException($"Transfer mismatch: Debit ({debitTx.Debit:N2}) must be positive and equal Credit ({creditTx.Credit:N2}).");

                // Apply Transfer tag, cross-link IDs, and clear MissingTag flag (8)
                const string updateSql = @"
                UPDATE Transactions
                SET LinkedTransactionId = @LinkedId,
                    TagId = @TagId,
                    ReviewStatus = (ReviewStatus & ~8)
                WHERE Id = @TargetId;";

                await connection.ExecuteAsync(new CommandDefinition(
                    updateSql,
                    new { LinkedId = creditTransactionId, TagId = systemTransferTagId, TargetId = debitTransactionId },
                    transaction: transaction,
                    cancellationToken: cancelToken));

                await connection.ExecuteAsync(new CommandDefinition(
                    updateSql,
                    new { LinkedId = debitTransactionId, TagId = systemTransferTagId, TargetId = creditTransactionId },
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

    public async Task CommitStagedBatchAsync(StagedBatchRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);

        if (request.Edits.Count == 0 &&
            request.Splits.Count == 0 &&
            request.RevertSplitParentIds.Count == 0 &&
            request.Transfers.Count == 0)
        {
            return;
        }

        await _database.ExecuteInTransactionWithRetryAsync(async (conn, tx, cancelToken) =>
        {
            if (request.Edits.Count > 0)
                await UpdateTransactionsBulkAsync(request.Edits, conn, tx, cancelToken);

            foreach (var (parentId, children) in request.Splits)
                await SplitTransactionAsync(parentId, children, conn, tx, cancelToken);

            foreach (var parentId in request.RevertSplitParentIds)
                await RevertSplitAsync(parentId, conn, tx, cancelToken);

            foreach (var (debitId, creditId, transferTagId) in request.Transfers)
                await LinkTransferAsync(debitId, creditId, transferTagId, conn, tx, cancelToken);
        }, ct);

        InvalidateCache();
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

        const string sql = @"
        UPDATE Transactions
        SET TagId = @TagId,
            ReviewStatus = (ReviewStatus & ~8)
        WHERE Source = @Source AND TagId IS NULL;";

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
                // Fast aggregate of all money in vs money out
                const string sql = "SELECT COALESCE(SUM(Credit - Debit), 0) FROM Transactions WHERE (ReviewStatus & 16) = 0;";
                return await conn.ExecuteScalarAsync<decimal>(new CommandDefinition(sql, cancellationToken: cancelToken));
            }, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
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
                // Sum Credit - Debit across all selected accounts, excluding Split Parents (ReviewStatus & 16)
                const string sql = "SELECT COALESCE(SUM(Credit - Debit), 0) FROM Transactions WHERE (ReviewStatus & 16) = 0 AND AccountId IN @AccountIds;";
                return await conn.ExecuteScalarAsync<decimal>(new CommandDefinition(sql, new { AccountIds = accountIds }, cancellationToken: cancelToken));
            }, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to calculate total balance for accounts: {AccountIds}.", string.Join(",", accountIds));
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
            // Participating in a parent transaction: caller owns Commit and InvalidateCache()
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

        return await _database.ExecuteWithRetryAsync(async (connection, cancelToken) => await action(connection, null, cancelToken), ct);
    }

    private static string GetCacheKey(TransactionFilterArgs args)
    {
        var batches = args.BatchIds is { Count: > 0 } ? string.Join(",", args.BatchIds.OrderBy(x => x)) : "";
        var accounts = args.AccountIds is { Count: > 0 } ? string.Join(",", args.AccountIds.OrderBy(x => x)) : "";
        var tags = args.TagIds is { Count: > 0 } ? string.Join(",", args.TagIds.OrderBy(x => x)) : "";
        var payees = args.PayeeIds is { Count: > 0 } ? string.Join(",", args.PayeeIds.OrderBy(x => x)) : "";

        return $"FILTER:B[{batches}]_A[{accounts}]_T[{tags}]_P[{payees}]_{args.Source}_{args.SearchText}_{args.IsTriageMode}_{(int?)args.SpecificError}_{args.DateFrom:yyyyMMdd}_{args.DateTo:yyyyMMdd}_{args.SortBy}_{args.SortDescending}_{args.Limit}_{args.Offset}";
    }

    private static string GetCountCacheKey(TransactionFilterArgs args)
    {
        var batches = args.BatchIds is { Count: > 0 } ? string.Join(",", args.BatchIds.OrderBy(x => x)) : "";
        var accounts = args.AccountIds is { Count: > 0 } ? string.Join(",", args.AccountIds.OrderBy(x => x)) : "";
        var tags = args.TagIds is { Count: > 0 } ? string.Join(",", args.TagIds.OrderBy(x => x)) : "";
        var payees = args.PayeeIds is { Count: > 0 } ? string.Join(",", args.PayeeIds.OrderBy(x => x)) : "";

        return $"COUNT:B[{batches}]_A[{accounts}]_T[{tags}]_P[{payees}]_{args.Source}_{args.SearchText}_{args.IsTriageMode}_{(int?)args.SpecificError}_{args.DateFrom:yyyyMMdd}_{args.DateTo:yyyyMMdd}";
    }

    private (List<string>, DynamicParameters) GenerateFilterParameters(TransactionFilterArgs args)
    {
        var conditions = new List<string>();
        var parameters = new DynamicParameters();

        if (args.BatchIds is { Count: > 0 })
        {
            conditions.Add("ImportBatchId IN @BatchIds");
            parameters.Add("@BatchIds", args.BatchIds);
        }

        if (args.AccountIds is { Count: > 0 })
        {
            conditions.Add("AccountId IN @AccountIds");
            parameters.Add("@AccountIds", args.AccountIds);
        }

        if (args.TagIds is { Count: > 0 })
        {
            conditions.Add("TagId IN @TagIds");
            parameters.Add("@TagIds", args.TagIds);
        }

        if (args.PayeeIds is { Count: > 0 })
        {
            conditions.Add("PayeeId IN @PayeeIds");
            parameters.Add("@PayeeIds", args.PayeeIds);
        }

        if (!string.IsNullOrWhiteSpace(args.Source))
        {
            conditions.Add("Source = @Source");
            parameters.Add("@Source", args.Source);
        }

        if (!string.IsNullOrWhiteSpace(args.SearchText))
        {
            var escaped = args.SearchText
                .Replace("\\", "\\\\")
                .Replace("%", "\\%")
                .Replace("_", "\\_");

            conditions.Add("(Description LIKE @SearchText OR Source LIKE @SearchText OR Memo LIKE @SearchText)");
            parameters.Add("@SearchText", $"%{escaped}%");
        }

        // Bitwise evaluation for specific triage banners
        if (args.SpecificError.HasValue && args.SpecificError.Value != ReviewFlags.None)
        {
            conditions.Add("(ReviewStatus & @ErrorFlag) = @ErrorFlag");
            parameters.Add("@ErrorFlag", (int)args.SpecificError.Value);
        }
        else if (args.IsTriageMode.HasValue && args.IsTriageMode.Value)
        {
            // Ignore IsSplitParent (16) so cleanly split rows do not appear in Triage Mode
            conditions.Add("(ReviewStatus & ~16) > 0");
        }

        // Date Range Filters
        if (args.DateFrom.HasValue)
        {
            conditions.Add("Date >= @DateFrom");
            parameters.Add("@DateFrom", args.DateFrom.Value.ToString("yyyy-MM-dd"));
        }

        if (args.DateTo.HasValue)
        {
            conditions.Add("Date <= @DateTo");
            parameters.Add("@DateTo", args.DateTo.Value.ToString("yyyy-MM-dd"));
        }

        return (conditions, parameters);
    }

    private async Task<int> BuildAndExecuteFilterCountQueryAsync(IDbConnection connection, IDbTransaction? transaction, TransactionFilterArgs args, CancellationToken ct)
    {
        var (conditions, parameters) = GenerateFilterParameters(args);

        var sql = "SELECT COUNT(1) FROM Transactions";
        if (conditions.Any())
        {
            sql += " WHERE " + string.Join(" AND ", conditions);
        }

        var cmd = new CommandDefinition(
            sql,
            parameters,
            transaction: transaction,
            cancellationToken: ct
        );

        return await connection.ExecuteScalarAsync<int>(cmd);
    }

    private async Task<List<Transaction>> BuildAndExecuteFilterQueryAsync(IDbConnection connection, IDbTransaction? transaction, TransactionFilterArgs args, CancellationToken ct)
    {
        var (conditions, parameters) = GenerateFilterParameters(args);

        // Query the View instead of the Table.
        // The RunningBalance is already calculated natively by SQLite.
        var sql = "SELECT * FROM vw_TransactionBalances";

        if (conditions.Any())
        {
            sql += " WHERE " + string.Join(" AND ", conditions);
        }

        var direction = args.SortDescending ? "DESC" : "ASC";
        var orderBy = args.SortBy switch
        {
            "Debit" => $"ORDER BY Debit {direction}, Date DESC, Id DESC",
            "Credit" => $"ORDER BY Credit {direction}, Date DESC, Id DESC",
            _ => $"ORDER BY Date {direction}, Id {direction}"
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