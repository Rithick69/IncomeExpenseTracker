using System;
using System.Collections.Generic;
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
/// Coordinates post-persistence transaction review, batch updates, and background learning.
/// Acts as the single source of truth for the Avalonia Data Grid.
/// </summary>
public class TransactionReviewOrchestrator : ITransactionReviewOrchestrator
{
    private readonly IDatabaseService _database;
    private readonly ITransactionService _transactionService;
    private readonly IPayeeService _payeeService;
    // Assuming an interface exists for managing the ImportBatches table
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
            // Delegates to the TransactionService which utilizes B-Tree indexes and SQLite LIMIT/OFFSET.
            // Assuming your TransactionService has been updated to accept these filter arguments.
            var items = await _transactionService.GetFilteredTransactionsAsync(
                args,
                conn: null,
                tx: null,
                ct);

            // A separate fast count query for the UI pagination controls
            int totalCount = await _transactionService.GetFilteredTransactionCountAsync(
                args,
                conn: null,
                tx: null,
                ct);

            return new PagedResult<Transaction>
            {
                Items = items,
                TotalCount = totalCount
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            _broker.Send(new CrudErrorMessage(
                DomainEntity.Transaction,
                CrudOperation.Read,
                "Locale_Error_Read_Transaction"
            ));
            throw;
        }
    }

    // =========================================================================
    // PHASE 9: UNIFIED ATOMIC STAGING COMMIT
    // =========================================================================

    /// <summary>
    /// Commits an entire Staging Checkout Cart (Edits + Retroactive Sweeps, Splits, Revert Splits,
    /// and Transfer Links) inside a single all-or-nothing SQLite transaction.
    /// Evicts cache and dispatches background tag-rule learning only after durable commit.
    /// </summary>
    public async Task CommitStagedBatchAsync(StagedBatchRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);

        int totalOperations = request.Edits.Count +
                              request.Splits.Count +
                              request.RevertSplitParentIds.Count +
                              request.Transfers.Count;

        if (totalOperations == 0) return;

        try
        {
            await _database.ExecuteInTransactionWithRetryAsync(async (conn, tx, cancelToken) =>
            {
                // 1. Standard Edits + Retroactive Payee/Tag Sweeps
                if (request.Edits.Count > 0)
                {
                    await _transactionService.UpdateTransactionsBulkAsync(request.Edits, conn, tx, cancelToken);

                    foreach (var correction in request.Edits)
                    {
                        if (string.IsNullOrWhiteSpace(correction.Source)) continue;

                        if (correction.PayeeId.HasValue)
                        {
                            await _payeeService.ExecuteRetroactiveSweepAsync(correction.Source, correction.PayeeId.Value, conn, tx, cancelToken);
                        }

                        if (correction.TargetTagId.HasValue)
                        {
                            await _transactionService.ExecuteRetroactiveSweepAsync(correction.Source, correction.TargetTagId.Value, conn, tx, cancelToken);
                        }
                    }
                }

                // 2. Staged Splits (with strict math & idempotency guards)
                foreach (var (parentId, children) in request.Splits)
                {
                    await _transactionService.SplitTransactionAsync(parentId, children, conn, tx, cancelToken);
                }

                // 3. Staged Revert Splits (naturally idempotent)
                foreach (var parentId in request.RevertSplitParentIds)
                {
                    await _transactionService.RevertSplitAsync(parentId, conn, tx, cancelToken);
                }

                // 4. Staged Transfer Links (with idempotent no-op & conflict guards)
                foreach (var (debitId, creditId, transferTagId) in request.Transfers)
                {
                    await _transactionService.LinkTransferAsync(debitId, creditId, transferTagId, conn, tx, cancelToken);
                }
            }, ct);

            // Evict RAM filter cache strictly after SQLite commits
            _transactionService.InvalidateCache();

            _logger.LogInformation("Successfully committed staged batch with {TotalOps} operations.", totalOperations);
            _broker.Send(new BatchUpdateCompletedMessage(totalOperations));

            // Dispatch background tag-rule learning for edits after commit succeeds
            if (request.Edits.Count > 0)
            {
                DispatchBackgroundLearning(request.Edits);
            }
        }
        catch (InvalidOperationException ex)
        {
            // Domain/math/idempotency guard failed — SQLite rolled back the entire batch.
            // Re-throw so the Staging Modal stays open and preserves the cart for user review.
            _logger.LogWarning(ex, "Validation failed during atomic staged batch commit.");
            _broker.Send(new ToastNotificationMessage(ex.Message, NotificationType.Warning));
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to commit staged batch ({TotalOps} operations).", totalOperations);
            _broker.Send(new CrudErrorMessage(
                DomainEntity.Transaction,
                CrudOperation.Update,
                "Locale_Error_Update_BulkTransaction"
            ));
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
            // The service handles the database transaction and math validation
            await _transactionService.SplitTransactionAsync(originalId, children, conn: null, tx: null, ct);

            _logger.LogInformation("Successfully split transaction {OriginalId} into {ChildCount} children.", originalId, children.Count);

            // Broadcast a generic batch update message to silently refresh the UI grids
            _broker.Send(new BatchUpdateCompletedMessage(children.Count));
        }
        catch (InvalidOperationException ex)
        {
            // Catch the specific math validation exceptions thrown by the service layer
            _logger.LogWarning(ex, "Math validation failed during split of transaction {OriginalId}.", originalId);
            _broker.Send(new ToastNotificationMessage(ex.Message, NotificationType.Warning));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to split transaction {OriginalId}.", originalId);
            _broker.Send(new CrudErrorMessage(
                DomainEntity.Transaction,
                CrudOperation.Update,
                "Locale_Error_Split_Transaction"
            ));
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
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to revert split for {ParentId}.", parentTransactionId);
            _broker.Send(new CrudErrorMessage(DomainEntity.Transaction, CrudOperation.Delete, "Locale_Error_Revert_Split"));
            throw;
        }
    }

    public async Task LinkTransferAsync(int debitTransactionId, int creditTransactionId, int systemTransferTagId, CancellationToken ct = default)
    {
        try
        {
            await _transactionService.LinkTransferAsync(debitTransactionId, creditTransactionId, systemTransferTagId, conn: null, tx: null, ct);

            _logger.LogInformation("Successfully linked Debit {DebitId} and Credit {CreditId} as a transfer.", debitTransactionId, creditTransactionId);
            _broker.Send(new ToastNotificationMessage("Transactions successfully linked as a Transfer.", NotificationType.Success));

            // Trigger grid refresh
            _broker.Send(new BatchUpdateCompletedMessage(2));
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Math validation failed during transfer linking.");
            _broker.Send(new ToastNotificationMessage(ex.Message, NotificationType.Warning));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to link transfers {DebitId} and {CreditId}.", debitTransactionId, creditTransactionId);
            _broker.Send(new CrudErrorMessage(
                DomainEntity.Transaction,
                CrudOperation.Update,
                "Locale_Error_Link_Transfer"
            ));
            throw;
        }
    }

    public async Task<decimal> GetTotalGlobalBalanceAsync(CancellationToken ct = default)
    {
        try
        {
            return await _transactionService.GetTotalGlobalBalanceAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve total global balance.");
            _broker.Send(new CrudErrorMessage(
                DomainEntity.Transaction,
                CrudOperation.Read,
                "Locale_Error_Read_GlobalBalance"
            ));
            throw;
        }
    }

    public async Task<decimal> GetAccountsBalanceSumAsync(IReadOnlyList<int> accountIds, CancellationToken ct = default)
    {
        try
        {
            return await _transactionService.GetAccountsBalanceSumAsync(accountIds, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve balance sum for accounts: {AccountIds}.", string.Join(", ", accountIds));
            _broker.Send(new CrudErrorMessage(
                DomainEntity.Transaction,
                CrudOperation.Read,
                "Locale_Error_Read_AccountsBalance"
            ));
            throw;
        }
    }

    public async Task ApplyCorrectionsAsync(IReadOnlyCollection<TransactionCorrectionDTO> corrections, CancellationToken ct = default)
    {
        if (corrections == null || !corrections.Any()) return;
        try
        {
            // 1. Execute the Batch Update & Retroactive Sweep Atomically
            await _database.ExecuteInTransactionWithRetryAsync(async (conn, tx, cancelToken) =>
            {
                // A. Update the specific rows the user manually edited
                await _transactionService.UpdateTransactionsBulkAsync(corrections, conn, tx, cancelToken);

                // B. Delegate the Retroactive Sweeps
                foreach (var correction in corrections)
                {
                    if (string.IsNullOrWhiteSpace(correction.Source)) continue;

                    if (correction.PayeeId.HasValue)
                    {
                        await _payeeService.ExecuteRetroactiveSweepAsync(correction.Source, correction.PayeeId.Value, conn, tx, cancelToken);
                    }

                    if (correction.TargetTagId.HasValue)
                    {
                        await _transactionService.ExecuteRetroactiveSweepAsync(correction.Source, correction.TargetTagId.Value, conn, tx, cancelToken);
                    }
                }
            }, ct);

            // Evict RAM cache strictly after durable commit
            _transactionService.InvalidateCache();

            _logger.LogInformation("Successfully applied {Count} bulk transaction corrections.", corrections.Count);
            _broker.Send(new BatchUpdateCompletedMessage(corrections.Count));

            // 2. Dispatch Background Learning (The Ripple Effect)
            DispatchBackgroundLearning(corrections);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to apply bulk transaction corrections.");
            _broker.Send(new CrudErrorMessage(
                DomainEntity.Transaction,
                CrudOperation.Update,
                "Locale_Error_Update_BulkTransaction"
            ));
            throw;
        }
    }

    public async Task RevertImportBatchAsync(int batchId, CancellationToken ct = default)
    {
        try
        {
            // 100% All-or-Nothing Revert
            // If the transaction wipe succeeds but the batch record wipe fails, it all rolls back.
            await _database.ExecuteInTransactionWithRetryAsync(async (conn, tx, cancelToken) =>
            {
                // First, delete all child transactions tied to this batch
                await _transactionService.DeleteByBatchIdAsync(batchId, conn, tx, cancelToken);

                // Second, delete the master batch record
                await _importBatchService.DeleteBatchAsync(batchId, conn, tx, cancelToken);
            }, ct);

            // Evict RAM cache strictly after durable commit
            _transactionService.InvalidateCache();

            _logger.LogInformation("Successfully reverted and deleted Import Batch ID {BatchId}.", batchId);
            _broker.Send(new EntityDeletedMessage(DomainEntity.ImportBatch, $"Batch #{batchId}"));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to revert Import Batch ID {BatchId}.", batchId);
            _broker.Send(new CrudErrorMessage(
                DomainEntity.ImportBatch,
                CrudOperation.Delete,
                "Locale_Error_Delete_ImportBatch"
            ));
            throw;
        }
    }

    // =========================================================================
    // PRIVATE HELPERS
    // =========================================================================

    /// <summary>
    /// Dispatches background tag-rule learning so the UI thread returns immediately.
    /// Uses CancellationToken.None so learning completes even if the user navigates away.
    /// </summary>
    private void DispatchBackgroundLearning(IEnumerable<TransactionCorrectionDTO> corrections)
    {
        var learningPayload = corrections.ToList();

        _ = Task.Run(async () =>
        {
            foreach (var correction in learningPayload)
            {
                // Only learn if the user actually assigned a tag and raw description is present
                if (correction.TargetTagId.HasValue && !string.IsNullOrWhiteSpace(correction.RawDescription))
                {
                    try
                    {
                        await _tagService.LearnRuleFromOverrideAsync(
                            correction.RawDescription,
                            correction.TargetTagId.Value,
                            CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Background learning failed for Tx {TransactionId}.", correction.TransactionId);
                    }
                }
            }
        }, CancellationToken.None);
    }
}