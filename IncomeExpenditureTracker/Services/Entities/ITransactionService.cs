using System.Data;
using System.Threading.Tasks;
using System.Collections.Generic;
using IncomeExpenditureTracker.Models;
using System.Threading;

namespace IncomeExpenditureTracker.Services.Entities;

// ------------------------------------------------------------
// ITransactionService
// ------------------------------------------------------------
// Interface for TransactionService to define the contract for database operations related to transactions.
// This allows for better separation of concerns and makes it easier to mock the service for testing.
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
    // BATCH UPDATES & ORCHESTRATION SUPPORT
    // =========================================================================

    /// <summary>
    /// Executes a high-speed Dapper bulk update to apply UI corrections.
    /// (Tags, Dates, Amounts, Entities). Clears the Review flag automatically.
    /// </summary>
    Task UpdateTransactionsBulkAsync(
        IEnumerable<TransactionCorrectionDTO> corrections,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default);

    /// <summary>
    /// Re-parents all transactions associated with a deleted Tag to a fallback Tag.
    /// </summary>
    Task ReassignTransactionsToFallbackTagAsync(
        int oldTagId,
        int fallbackTagId,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default);

    /// <summary>
    /// Retrieves transactions based on optional filters: BatchId, AccountId, and SearchText.
    /// Supports optional SQL limit and offset for UI grid pagination.
    /// Executes via B-tree indexes for performance.
    /// </summary>
    Task<List<Transaction>> GetFilteredTransactionsAsync(
        TransactionFilterArgs args,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default);

    /// <summary>
    /// Retrieves the count of transactions based on optional filters: BatchId, AccountId, and SearchText.
    /// Executes via B-tree indexes for performance.
    /// </summary>
    Task<int> GetFilteredTransactionCountAsync(
        TransactionFilterArgs args,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default);

    /// <summary>
    /// Executes a retroactive sweep to re-tag all transactions from a specific source to a new target tag. This is useful for bulk corrections when a payee or source mapping changes.
    /// </summary>
    Task ExecuteRetroactiveSweepAsync(
        string source,
        int targetTagId,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default);

    // =========================================================================
    // PHASE 9: SPLITS & TRANSFERS
    // =========================================================================

    /// <summary>
    /// Splits a single transaction into multiple child transactions atomically.
    /// Enforces strict math guardrails.
    /// </summary>
    Task SplitTransactionAsync(
        int originalId,
        List<Transaction> children,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default);

    /// <summary>
    /// Links a Debit transaction to a Credit transaction to form a transfer,
    /// applying a fallback Transfer tag and mapping their LinkedTransactionId.
    /// </summary>
    Task LinkTransferAsync(
        int debitTransactionId,
        int creditTransactionId,
        int systemTransferTagId,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default);

    /// <summary>
    /// Deletes all child splits and restores the parent transaction to its original state.
    /// </summary>
    Task RevertSplitAsync(int parentTransactionId, IDbConnection? conn = null, IDbTransaction? tx = null, CancellationToken ct = default);

    Task<decimal> GetTotalGlobalBalanceAsync(
        CancellationToken ct = default);

    Task<decimal> GetAccountsBalanceSumAsync(
        IReadOnlyList<int> accountIds,
        CancellationToken ct = default);

    Task CommitStagedBatchAsync(StagedBatchRequest request, CancellationToken ct = default);

    Task<IReadOnlyList<Transaction>> GetSplitChildrenByParentIdsAsync(
        IReadOnlyList<int> parentIds,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default);

    void InvalidateCache();
}