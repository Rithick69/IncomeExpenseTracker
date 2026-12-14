using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using IncomeExpenditureTracker.Models;

namespace IncomeExpenditureTracker.Services.Entities;

// ------------------------------------------------------------
// ITransactionService
// ------------------------------------------------------------
// Contract for all SQLite operations on the Transactions table.
// Keeps database logic centralized and easily mockable in xUnit tests.
// ------------------------------------------------------------
public interface ITransactionService
{
    Task InsertTransactionsAsync(
        List<Transaction> transactions,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default);

    Task DeleteByBatchIdAsync(
        int batchId,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default);

    // =========================================================================
    // BATCH UPDATES & QUERYING
    // =========================================================================

    /// <summary>
    /// Applies edited fields in bulk while enforcing split/transfer locks
    /// and recalculating bitwise ReviewStatus flags on the backend.
    /// </summary>
    Task UpdateTransactionsBulkAsync(
        IEnumerable<TransactionCorrectionDTO> corrections,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default);

    /// <summary>
    /// Moves all transactions from a deleted Tag onto the fallback "Misc" Tag.
    /// </summary>
    Task ReassignTransactionsToFallbackTagAsync(
        int oldTagId,
        int fallbackTagId,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default);

    /// <summary>
    /// Fetches a single paginated slice of top-level transactions matching the UI filters.
    /// </summary>
    Task<List<Transaction>> GetFilteredTransactionsAsync(
        TransactionFilterArgs args,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default);

    /// <summary>
    /// Counts total top-level transactions matching the UI filters (used for pagination).
    /// </summary>
    Task<int> GetFilteredTransactionCountAsync(
        TransactionFilterArgs args,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default);

    /// <summary>
    /// Retroactively applies a Tag to untagged, non-transfer, non-split-parent rows
    /// sharing the exact same sanitized Source.
    /// </summary>
    Task ExecuteRetroactiveSweepAsync(
        string source,
        int targetTagId,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default);

    // =========================================================================
    // PHASE 9: SPLITS, TRANSFERS & BALANCES
    // =========================================================================

    Task SplitTransactionAsync(
        int originalId,
        List<Transaction> children,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default);

    Task RevertSplitAsync(
        int parentTransactionId,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default);

    Task LinkTransferAsync(
        int debitTransactionId,
        int creditTransactionId,
        int systemTransferTagId,
        string? memo = null,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default);

    /// <summary>
    /// Breaks the bidirectional transfer link on both legs so they can be edited or re-tagged.
    /// </summary>
    Task UnlinkTransferAsync(
        int transactionId,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default);

    Task<decimal> GetTotalGlobalBalanceAsync(CancellationToken ct = default);

    Task<decimal> GetAccountsBalanceSumAsync(
        IReadOnlyList<int> accountIds,
        CancellationToken ct = default);

    Task<IReadOnlyList<Transaction>> GetSplitChildrenByParentIdsAsync(
        IReadOnlyList<int> parentIds,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default);

    Task<IReadOnlyList<Transaction>> GetChildrenByParentIdsAsync(
        IReadOnlyList<int> parentIds,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default);

    /// <summary>
    /// Fetches specific transactions by their IDs in one batched query.
    /// Used to hydrate linked transfer counterparts that fall outside the current page or account filter.
    /// </summary>
    Task<IReadOnlyList<Transaction>> GetTransactionsByIdsAsync(
        IReadOnlyList<int> ids,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default);

    void InvalidateCache();
}