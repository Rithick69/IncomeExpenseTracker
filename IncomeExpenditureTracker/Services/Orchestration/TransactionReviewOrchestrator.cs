using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using IncomeExpenditureTracker.Models;
using IncomeExpenditureTracker.Services.Database;
using IncomeExpenditureTracker.Services.Entities;
using IncomeExpenditureTracker.Services.Messaging;

namespace IncomeExpenditureTracker.Services.Orchestration;

/// <summary>
/// Coordinates post-persistence transaction review, atomic staging commits,
/// retroactive sweeps, and background tag learning.
/// Acts as the single facade for the Ledger ViewModels.
/// </summary>
public class TransactionReviewOrchestrator : ITransactionReviewOrchestrator
{
    private readonly IDatabaseService _database;
    private readonly ITransactionService _transactionService;
    private readonly IPayeeService _payeeService;
    private readonly IImportBatchService _importBatchService;
    private readonly ITagService _tagService;
    private readonly ILogger<TransactionReviewOrchestrator> _logger;
    private readonly IApplicationBroker _broker;

    public TransactionReviewOrchestrator(
        IDatabaseService database,
        ITransactionService transactionService,
        IImportBatchService importBatchService,
        ITagService tagService,
        IPayeeService payeeService,
        ILogger<TransactionReviewOrchestrator> logger,
        IApplicationBroker broker)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _transactionService = transactionService ?? throw new ArgumentNullException(nameof(transactionService));
        _importBatchService = importBatchService ?? throw new ArgumentNullException(nameof(importBatchService));
        _tagService = tagService ?? throw new ArgumentNullException(nameof(tagService));
        _payeeService = payeeService ?? throw new ArgumentNullException(nameof(payeeService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _broker = broker ?? throw new ArgumentNullException(nameof(broker));
    }

    public async Task<PagedResult<Transaction>> GetTransactionsAsync(TransactionFilterArgs args, CancellationToken ct = default)
    {
        try
        {
            var items = await _transactionService.GetFilteredTransactionsAsync(
                args, conn: null, tx: null, ct);

            // Fast-path: if we're on page 1 and got fewer rows than the page size,
            // we already have every matching row — skip the extra COUNT(1) SQLite query.
            int totalCount;
            if ((args.Offset ?? 0) == 0 && args.Limit.HasValue && items.Count < args.Limit.Value)
            {
                totalCount = items.Count;
            }
            else
            {
                totalCount = await _transactionService.GetFilteredTransactionCountAsync(
                    args, conn: null, tx: null, ct);
            }

            return new PagedResult<Transaction>
            {
                Items = items,
                TotalCount = totalCount
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch transaction page.");
            _broker.Send(new CrudErrorMessage(
                DomainEntity.Transaction,
                CrudOperation.Read,
                "Locale_Error_Read_Transaction"));
            throw;
        }
    }

    // =========================================================================
    // PHASE 9: UNIFIED ATOMIC STAGING COMMIT
    // =========================================================================

    /// <summary>
    /// Commits the entire Staging Checkout Cart (Edits + Deduplicated Sweeps, Splits,
    /// Revert Splits, Unlink Transfers, and Link Transfers) inside one all-or-nothing SQLite transaction.
    /// </summary>
    public async Task CommitStagedBatchAsync(StagedBatchRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);

        int totalOperations = request.Edits.Count +
                              request.Splits.Count +
                              request.RevertSplitParentIds.Count +
                              request.UnlinkTransferIds.Count +
                              request.Transfers.Count;

        if (totalOperations == 0) return;

        try
        {
            await _database.ExecuteInTransactionWithRetryAsync(async (conn, tx, cancelToken) =>
            {
                // 1. Standard Edits + Deduplicated Retroactive Payee/Tag Sweeps
                if (request.Edits.Count > 0)
                {
                    await _transactionService.UpdateTransactionsBulkAsync(request.Edits, conn, tx, cancelToken);
                    await ExecuteDeduplicatedSweepsAsync(request.Edits, conn, tx, cancelToken);
                }

                // 2. Staged Splits (math, critical-error, and idempotency guards enforced by service)
                foreach (var (parentId, children) in request.Splits)
                {
                    await _transactionService.SplitTransactionAsync(parentId, children, conn, tx, cancelToken);
                }

                // 3. Staged Revert Splits (idempotent)
                foreach (var parentId in request.RevertSplitParentIds)
                {
                    await _transactionService.RevertSplitAsync(parentId, conn, tx, cancelToken);
                }

                // 4. Staged Transfer Unlinks (idempotent)
                foreach (var transferTxId in request.UnlinkTransferIds)
                {
                    await _transactionService.UnlinkTransferAsync(transferTxId, conn, tx, cancelToken);
                }

                // 5. Staged Transfer Links (same-account, split, critical-error, and math guards enforced)
                foreach (var (debitId, creditId, transferTagId, memo) in request.Transfers)
                {
                    await _transactionService.LinkTransferAsync(debitId, creditId, transferTagId, memo, conn, tx, cancelToken);
                }
            }, ct);

            // Evict RAM cache strictly AFTER SQLite commits durably.
            _transactionService.InvalidateCache();

            _logger.LogInformation("Successfully committed staged batch with {TotalOps} operations.", totalOperations);
            _broker.Send(new BatchUpdateCompletedMessage(totalOperations));

            // Train the AI tagger in the background only after commit succeeds.
            if (request.Edits.Count > 0)
            {
                DispatchBackgroundLearning(request.Edits);
            }
        }
        catch (InvalidOperationException ex)
        {
            // Domain/math validation failed — SQLite rolled back the whole batch.
            // Rethrow so the Staging Modal stays open and preserves the user's cart.
            _logger.LogWarning(ex, "Validation failed during atomic staged batch commit.");
            _broker.Send(new ToastNotificationMessage(ex.Message, NotificationType.Warning));
            throw;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to commit staged batch ({TotalOps} operations).", totalOperations);
            _broker.Send(new CrudErrorMessage(
                DomainEntity.Transaction,
                CrudOperation.Update,
                "Locale_Error_Update_BulkTransaction"));
            throw;
        }
    }

    // =========================================================================
    // PHASE 9: SPLITS & TRANSFERS FACADE
    // =========================================================================

    public async Task SplitTransactionAsync(int originalId, List<Transaction> children, CancellationToken ct = default)
    {
        try
        {
            await _transactionService.SplitTransactionAsync(originalId, children, conn: null, tx: null, ct);
            _logger.LogInformation("Successfully split transaction {OriginalId} into {ChildCount} children.", originalId, children.Count);
            _broker.Send(new BatchUpdateCompletedMessage(children.Count));
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Validation failed during split of transaction {OriginalId}.", originalId);
            _broker.Send(new ToastNotificationMessage(ex.Message, NotificationType.Warning));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to split transaction {OriginalId}.", originalId);
            _broker.Send(new CrudErrorMessage(
                DomainEntity.Transaction,
                CrudOperation.Update,
                "Locale_Error_Split_Transaction"));
            throw;
        }
    }

    public async Task RevertSplitAsync(int parentTransactionId, CancellationToken ct = default)
    {
        try
        {
            await _transactionService.RevertSplitAsync(parentTransactionId, conn: null, tx: null, ct);
            _logger.LogInformation("Successfully reverted split for parent {ParentId}.", parentTransactionId);
            _broker.Send(new ToastNotificationMessage("Split reverted successfully.", NotificationType.Success));
            _broker.Send(new BatchUpdateCompletedMessage(1));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to revert split for {ParentId}.", parentTransactionId);
            _broker.Send(new CrudErrorMessage(DomainEntity.Transaction, CrudOperation.Delete, "Locale_Error_Revert_Split"));
            throw;
        }
    }

    public async Task LinkTransferAsync(int debitTransactionId, int creditTransactionId, int systemTransferTagId, string? memo = null, CancellationToken ct = default)
    {
        try
        {
            await _transactionService.LinkTransferAsync(debitTransactionId, creditTransactionId, systemTransferTagId, memo, conn: null, tx: null, ct);
            _logger.LogInformation("Successfully linked Debit {DebitId} and Credit {CreditId} as a transfer.", debitTransactionId, creditTransactionId);
            _broker.Send(new ToastNotificationMessage("Transactions successfully linked as a Transfer.", NotificationType.Success));
            _broker.Send(new BatchUpdateCompletedMessage(2));
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Validation failed during transfer linking.");
            _broker.Send(new ToastNotificationMessage(ex.Message, NotificationType.Warning));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to link transfers {DebitId} and {CreditId}.", debitTransactionId, creditTransactionId);
            _broker.Send(new CrudErrorMessage(
                DomainEntity.Transaction,
                CrudOperation.Update,
                "Locale_Error_Link_Transfer"));
            throw;
        }
    }

    public async Task UnlinkTransferAsync(int transactionId, CancellationToken ct = default)
    {
        try
        {
            await _transactionService.UnlinkTransferAsync(transactionId, conn: null, tx: null, ct);
            _logger.LogInformation("Successfully unlinked transfer involving transaction {TransactionId}.", transactionId);
            _broker.Send(new ToastNotificationMessage("Transfer unlinked successfully.", NotificationType.Success));
            _broker.Send(new BatchUpdateCompletedMessage(2));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to unlink transfer for transaction {TransactionId}.", transactionId);
            _broker.Send(new CrudErrorMessage(
                DomainEntity.Transaction,
                CrudOperation.Update,
                "Locale_Error_Link_Transfer"));
            throw;
        }
    }

    public async Task<IReadOnlyList<Transaction>> GetTransactionsByIdsAsync(IReadOnlyList<int> ids, CancellationToken ct = default)
    {
        try
        {
            return await _transactionService.GetTransactionsByIdsAsync(ids, conn: null, tx: null, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load transactions by IDs ({Count} requested).", ids?.Count ?? 0);
            _broker.Send(new CrudErrorMessage(
                DomainEntity.Transaction,
                CrudOperation.Read,
                "Locale_Error_Read_Transaction"));
            throw;
        }
    }

    public async Task<IReadOnlyList<Transaction>> GetSplitChildrenByParentIdsAsync(IReadOnlyList<int> parentIds, CancellationToken ct = default)
    {
        try
        {
            return await _transactionService.GetSplitChildrenByParentIdsAsync(parentIds, conn: null, tx: null, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load split children for {Count} parent transactions.", parentIds?.Count ?? 0);
            _broker.Send(new CrudErrorMessage(
                DomainEntity.Transaction,
                CrudOperation.Read,
                "Locale_Error_Read_Transaction"));
            throw;
        }
    }

    public async Task<decimal> GetTotalGlobalBalanceAsync(CancellationToken ct = default)
    {
        try
        {
            return await _transactionService.GetTotalGlobalBalanceAsync(ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve total global balance.");
            _broker.Send(new CrudErrorMessage(
                DomainEntity.Transaction,
                CrudOperation.Read,
                "Locale_Error_Read_GlobalBalance"));
            throw;
        }
    }

    public async Task<decimal> GetAccountsBalanceSumAsync(IReadOnlyList<int> accountIds, CancellationToken ct = default)
    {
        try
        {
            return await _transactionService.GetAccountsBalanceSumAsync(accountIds, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve balance sum for accounts: {AccountIds}.", string.Join(", ", accountIds));
            _broker.Send(new CrudErrorMessage(
                DomainEntity.Transaction,
                CrudOperation.Read,
                "Locale_Error_Read_AccountsBalance"));
            throw;
        }
    }

    public async Task ApplyCorrectionsAsync(IReadOnlyCollection<TransactionCorrectionDTO> corrections, CancellationToken ct = default)
    {
        if (corrections == null || corrections.Count == 0) return;

        try
        {
            await _database.ExecuteInTransactionWithRetryAsync(async (conn, tx, cancelToken) =>
            {
                await _transactionService.UpdateTransactionsBulkAsync(corrections, conn, tx, cancelToken);
                await ExecuteDeduplicatedSweepsAsync(corrections, conn, tx, cancelToken);
            }, ct);

            _transactionService.InvalidateCache();

            _logger.LogInformation("Successfully applied {Count} bulk transaction corrections.", corrections.Count);
            _broker.Send(new BatchUpdateCompletedMessage(corrections.Count));

            DispatchBackgroundLearning(corrections);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Validation failed during bulk transaction corrections.");
            _broker.Send(new ToastNotificationMessage(ex.Message, NotificationType.Warning));
            throw;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to apply bulk transaction corrections.");
            _broker.Send(new CrudErrorMessage(
                DomainEntity.Transaction,
                CrudOperation.Update,
                "Locale_Error_Update_BulkTransaction"));
            throw;
        }
    }

    public async Task RevertImportBatchAsync(int batchId, CancellationToken ct = default)
    {
        try
        {
            // All-or-nothing revert: child rows and master batch record vanish together.
            await _database.ExecuteInTransactionWithRetryAsync(async (conn, tx, cancelToken) =>
            {
                await _transactionService.DeleteByBatchIdAsync(batchId, conn, tx, cancelToken);
                await _importBatchService.DeleteBatchAsync(batchId, conn, tx, cancelToken);
            }, ct);

            _transactionService.InvalidateCache();

            _logger.LogInformation("Successfully reverted and deleted Import Batch ID {BatchId}.", batchId);
            _broker.Send(new EntityDeletedMessage(DomainEntity.ImportBatch, $"Batch #{batchId}"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to revert Import Batch ID {BatchId}.", batchId);
            _broker.Send(new CrudErrorMessage(
                DomainEntity.ImportBatch,
                CrudOperation.Delete,
                "Locale_Error_Delete_ImportBatch"));
            throw;
        }
    }

    /// <summary>
    /// Single-entry-point page loader for TransactionReviewViewModel:
    /// Stage 1 (parallel): fetches the root page + total count and conditional selected-accounts balance.
    /// Stage 2 (batched): hydrates all Split and Transfer children for structural parents on this page.
    /// </summary>
    public async Task<HydratedTransactionPageDto> GetHydratedPageAsync(
        TransactionFilterArgs args,
        IReadOnlyList<int>? selectedAccountIds = null,
        CancellationToken ct = default)
    {
        try
        {
            // Stage 1: Parallel fetch of root page + conditional selected-accounts balance.
            var pageTask = GetTransactionsAsync(args, ct);
            var balanceTask = selectedAccountIds is { Count: > 0 }
                ? _transactionService.GetAccountsBalanceSumAsync(selectedAccountIds, ct)
                : Task.FromResult(0m);

            await Task.WhenAll(pageTask, balanceTask);
            ct.ThrowIfCancellationRequested();

            var page = pageTask.Result;
            var rootItems = page.Items;

            // Stage 2: Single batched hydration for BOTH Split Parents (16) and Transfer Parents (64).
            var structuralParentIds = rootItems
                .Where(t => t.IsStructuralParent)
                .Select(t => t.Id)
                .ToList();

            Dictionary<int, List<Transaction>> childrenByParentId;
            if (structuralParentIds.Count > 0)
            {
                var children = await _transactionService.GetChildrenByParentIdsAsync(
                    structuralParentIds, conn: null, tx: null, ct);

                childrenByParentId = children
                    .Where(c => c.ParentTransactionId.HasValue)
                    .GroupBy(c => c.ParentTransactionId!.Value)
                    .ToDictionary(g => g.Key, g => g.ToList());
            }
            else
            {
                childrenByParentId = new Dictionary<int, List<Transaction>>();
            }

            var nodes = new List<HydratedTransactionNodeDto>(rootItems.Count);
            foreach (var root in rootItems)
            {
                var children = childrenByParentId.TryGetValue(root.Id, out var list)
                    ? (IReadOnlyList<Transaction>)list
                    : Array.Empty<Transaction>();

                nodes.Add(new HydratedTransactionNodeDto(root, children));
            }

            return new HydratedTransactionPageDto(nodes, page.TotalCount, balanceTask.Result);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load hydrated transaction page.");
            _broker.Send(new CrudErrorMessage(
                DomainEntity.Transaction,
                CrudOperation.Read,
                "Locale_Error_Read_Transaction"));
            throw;
        }
    }

    // =========================================================================
    // PRIVATE HELPERS
    // =========================================================================

    /// <summary>
    /// Runs retroactive Payee and Tag sweeps once per unique merchant Source (instead of once per row)
    /// and skips Split Children so a single split item never re-tags unrelated history for that merchant.
    /// </summary>
    private async Task ExecuteDeduplicatedSweepsAsync(
        IEnumerable<TransactionCorrectionDTO> corrections,
        IDbConnection conn,
        IDbTransaction tx,
        CancellationToken ct)
    {
        var payeeSweeps = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var tagSweeps = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var correction in corrections)
        {
            // Never sweep from a split child or blank merchant key.
            if (correction.IsSplitChild || string.IsNullOrWhiteSpace(correction.Source))
                continue;

            if (correction.PayeeId.HasValue)
                payeeSweeps[correction.Source] = correction.PayeeId.Value;

            if (correction.TargetTagId.HasValue)
                tagSweeps[correction.Source] = correction.TargetTagId.Value;
        }

        foreach (var (source, payeeId) in payeeSweeps)
        {
            await _payeeService.ExecuteRetroactiveSweepAsync(source, payeeId, conn, tx, ct);
        }

        foreach (var (source, tagId) in tagSweeps)
        {
            await _transactionService.ExecuteRetroactiveSweepAsync(source, tagId, conn, tx, ct);
        }
    }

    /// <summary>
    /// Trains the Tag Engine on a background thread using only unique (RawDescription, TagId) pairs.
    /// Skips split children and avoids holding full DTOs in memory during background execution.
    /// </summary>
    private void DispatchBackgroundLearning(IEnumerable<TransactionCorrectionDTO> corrections)
    {
        var learningPairs = corrections
            .Where(c => !c.IsSplitChild &&
                        c.TargetTagId.HasValue &&
                        !string.IsNullOrWhiteSpace(c.RawDescription))
            .Select(c => (RawDescription: c.RawDescription, TagId: c.TargetTagId!.Value))
            .Distinct()
            .ToList();

        if (learningPairs.Count == 0) return;

        _ = Task.Run(async () =>
        {
            foreach (var (rawDescription, tagId) in learningPairs)
            {
                try
                {
                    await _tagService.LearnRuleFromOverrideAsync(
                        rawDescription,
                        tagId,
                        CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Background learning failed for TagId {TagId}.", tagId);
                }
            }
        }, CancellationToken.None);
    }
}