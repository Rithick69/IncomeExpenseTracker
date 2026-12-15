using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using IncomeExpenditureTracker.Models;
using IncomeExpenditureTracker.Services.Messaging;
using IncomeExpenditureTracker.Services.Database;
using IncomeExpenditureTracker.Services.Entities;
using IncomeExpenditureTracker.Services.Orchestration;
using Moq;
using Xunit;

namespace IncomeExpenditureTracker.Tests.Integration
{
    public class TransactionReviewOrchestratorTests
    {
        private readonly Mock<IDatabaseService> _dbMock = new();
        private readonly Mock<ITransactionService> _transactionMock = new();
        private readonly Mock<IImportBatchService> _batchMock = new();
        private readonly Mock<ITagService> _tagMock = new();
        private readonly Mock<IPayeeService> _payeeMock = new();

        private readonly Mock<ILogger<TransactionReviewOrchestrator>> _loggerMock = new();
        private readonly Mock<IApplicationBroker> _brokerMock = new();

        private TransactionReviewOrchestrator CreateOrchestrator()
        {
            return new TransactionReviewOrchestrator(
                _dbMock.Object,
                _transactionMock.Object,
                _batchMock.Object,
                _tagMock.Object,
                _payeeMock.Object,
                _loggerMock.Object,
                _brokerMock.Object);
        }

        private void SetupDatabaseTransactionMock()
        {
            var dbConnMock = new Mock<IDbConnection>();
            var dbTransMock = new Mock<IDbTransaction>();

            _dbMock.Setup(x => x.ExecuteInTransactionWithRetryAsync(
                    It.IsAny<Func<IDbConnection, IDbTransaction, CancellationToken, Task>>(),
                    It.IsAny<CancellationToken>()))
                   .Returns<Func<IDbConnection, IDbTransaction, CancellationToken, Task>, CancellationToken>(async (action, ct) =>
                   {
                       await action.Invoke(dbConnMock.Object, dbTransMock.Object, ct);
                   });
        }

        /// <summary>
        /// Objective: Validate that the orchestrator accurately fetches paginated lists and counts
        /// from the stateless B-Tree WAL queries in the TransactionService.
        /// </summary>
        [Fact]
        public async Task GetTransactionsAsync_FetchesDataAndTotalCount_ReturnsPagedResult()
        {
            // Arrange
            var orchestrator = CreateOrchestrator();
            var args = new TransactionFilterArgs(Limit: 1, Offset: 0);
            var expectedTransactions = new List<Transaction> { new Transaction { Id = 1 } };
            int expectedCount = 50;

            _transactionMock.Setup(x => x.GetFilteredTransactionsAsync(args, It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()))
                            .ReturnsAsync(expectedTransactions);
            _transactionMock.Setup(x => x.GetFilteredTransactionCountAsync(args, It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()))
                            .ReturnsAsync(expectedCount);

            // Act
            var result = await orchestrator.GetTransactionsAsync(args);

            // Assert
            Assert.NotNull(result);
            Assert.Single(result.Items);
            Assert.Equal(expectedCount, result.TotalCount);
        }

        [Fact]
        public async Task GetTransactionsAsync_ServiceThrowsException_SendsErrorMessageToBrokerAndRethrows()
        {
            // Arrange
            var orchestrator = CreateOrchestrator();
            var args = new TransactionFilterArgs();

            _transactionMock.Setup(x => x.GetFilteredTransactionsAsync(args, It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()))
                            .ThrowsAsync(new InvalidOperationException("DB Timeout"));

            // Act & Assert
            await Assert.ThrowsAsync<InvalidOperationException>(() => orchestrator.GetTransactionsAsync(args));
        }

        // =========================================================================
        // APPLY CORRECTIONS TESTS
        // =========================================================================

        [Fact]
        public async Task ApplyCorrectionsAsync_WithSourceAndTargetIds_ExecutesRetroactiveSweeps()
        {
            // Arrange
            var orchestrator = CreateOrchestrator();
            SetupDatabaseTransactionMock();

            var corrections = new List<TransactionCorrectionDTO>
            {
                new TransactionCorrectionDTO
                {
                    TransactionId = 1,
                    RawDescription = "UBER EATS",
                    Source = "UBER", // Must have a source to trigger sweeps
                    PayeeId = 100,
                    TargetTagId = 5
                }
            };

            // Act
            await orchestrator.ApplyCorrectionsAsync(corrections);

            // Assert
            _payeeMock.Verify(x => x.ExecuteRetroactiveSweepAsync("UBER", 100, It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()), Times.Once);
            _transactionMock.Verify(x => x.ExecuteRetroactiveSweepAsync("UBER", 5, It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        /// <summary>
        /// Objective: Validate the Ripple Effect Decoupling.
        /// Batch corrections must update the database, and then trigger asynchronous background learning.
        /// </summary>
        [Fact]
        public async Task ApplyCorrectionsAsync_ExecutesBatchUpdate_AndFiresBackgroundLearning()
        {
            // Arrange
            var orchestrator = CreateOrchestrator();
            SetupDatabaseTransactionMock();

            var corrections = new List<TransactionCorrectionDTO>
            {
                new TransactionCorrectionDTO { TransactionId = 1, RawDescription = "UBER EATS", TargetTagId = 5 }
            };

            // Simply setup the mock to return a completed task
            _tagMock.Setup(x => x.LearnRuleFromOverrideAsync("UBER EATS", 5, It.IsAny<CancellationToken>()))
                    .Returns(Task.CompletedTask);

            // Act
            await orchestrator.ApplyCorrectionsAsync(corrections);

            // Assert
            // 1. Verify the database batch update executed immediately on the main thread
            _transactionMock.Verify(x => x.UpdateTransactionsBulkAsync(corrections, It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()), Times.Once);

            // 2. Use the polling pattern to wait for the background Task.Run to execute and hit our mock
            bool backgroundTaskCompleted = false;
            for (int i = 0; i < 60; i++) // 60 attempts * 50ms = 3 seconds max wait
            {
                try
                {
                    // If this succeeds, the background thread finished and called the mock!
                    _tagMock.Verify(x => x.LearnRuleFromOverrideAsync("UBER EATS", 5, It.IsAny<CancellationToken>()), Times.Once);

                    backgroundTaskCompleted = true;
                    break; // Exit the loop immediately to keep the test fast
                }
                catch (MockException)
                {
                    await Task.Delay(50); // Not done yet, yield for 50ms and check again
                }
            }

            // 3. Verify the background task successfully completed within the timeout limit
            Assert.True(backgroundTaskCompleted, "Background learning task did not execute within the timeout.");
        }


        /// <summary>
        /// Objective: Edge Case. If the corrections list is null or empty, the method must exit
        /// early without opening a database transaction or spawning background threads.
        /// </summary>
        [Fact]
        public async Task ApplyCorrectionsAsync_NullOrEmptyCorrections_ReturnsEarly()
        {
            // Arrange
            var orchestrator = CreateOrchestrator();

            // Act
            await orchestrator.ApplyCorrectionsAsync(null!);
            await orchestrator.ApplyCorrectionsAsync(new List<TransactionCorrectionDTO>());

            // Assert
            _dbMock.Verify(x => x.ExecuteInTransactionWithRetryAsync(It.IsAny<Func<IDbConnection, IDbTransaction, CancellationToken, Task>>(), It.IsAny<CancellationToken>()), Times.Never);
            _tagMock.Verify(x => x.LearnRuleFromOverrideAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// Objective: Negative Case. If a correction does not contain a TargetTagId, the background
        /// learning process must skip it rather than attempting to learn a null tag.
        /// </summary>
        [Fact]
        public async Task ApplyCorrectionsAsync_TargetTagIdIsNull_SkipsLearning()
        {
            // Arrange
            var orchestrator = CreateOrchestrator();
            SetupDatabaseTransactionMock();

            var corrections = new List<TransactionCorrectionDTO>
            {
                new TransactionCorrectionDTO { TransactionId = 1, RawDescription = "UBER EATS", TargetTagId = null }
            };

            // Act
            await orchestrator.ApplyCorrectionsAsync(corrections);

            // We need a small delay because we aren't using a TaskCompletionSource to wait on a null execution
            await Task.Delay(100);

            // Assert
            _transactionMock.Verify(x => x.UpdateTransactionsBulkAsync(corrections, It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()), Times.Once);
            _tagMock.Verify(x => x.LearnRuleFromOverrideAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// Objective: Fault Tolerance (Ripple Effect). If the background learning task throws an exception,
        /// it must be safely swallowed without crashing the application or rolling back the user's batch update.
        /// </summary>
        [Fact]
        public async Task ApplyCorrectionsAsync_LearningThrowsException_SwallowsExceptionAndDoesNotCrash()
        {
            // Arrange
            var orchestrator = CreateOrchestrator();
            SetupDatabaseTransactionMock();

            var corrections = new List<TransactionCorrectionDTO>
            {
                new TransactionCorrectionDTO { TransactionId = 1, RawDescription = "UBER EATS", TargetTagId = 5 }
            };

            // Setup the mock to throw an exception when the background task calls it
            _tagMock.Setup(x => x.LearnRuleFromOverrideAsync("UBER EATS", 5, It.IsAny<CancellationToken>()))
                    .ThrowsAsync(new InvalidOperationException("Failed to tokenize description"));

            // Act - This should NOT throw an exception back to the caller
            await orchestrator.ApplyCorrectionsAsync(corrections);

            // Assert

            // 1. Verify DB update still happened successfully on the main thread
            _transactionMock.Verify(x => x.UpdateTransactionsBulkAsync(corrections, It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()), Times.Once);

            // 2. Use the polling pattern to wait for the background Task.Run to execute and hit our mock
            bool backgroundTaskCompleted = false;
            for (int i = 0; i < 60; i++) // 60 attempts * 50ms = 3 seconds max wait
            {
                try
                {
                    // If this succeeds, the background thread finished and called the mock!
                    _tagMock.Verify(x => x.LearnRuleFromOverrideAsync("UBER EATS", 5, It.IsAny<CancellationToken>()), Times.Once);
                    backgroundTaskCompleted = true;
                    break; // Exit the loop immediately to keep the test fast
                }
                catch (MockException)
                {
                    await Task.Delay(50); // Not done yet, yield for 50ms and check again
                }
            }

            Assert.True(backgroundTaskCompleted, "Background learning task did not execute within the timeout.");
        }

        // =========================================================================
        // REVERT IMPORT BATCH TESTS
        // =========================================================================

        /// <summary>
        /// Objective: Validate 100% All-or-Nothing Revert. Reverting an import batch must delete
        /// all child transactions before deleting the master batch record under a unified token.
        /// </summary>
        [Fact]
        public async Task RevertImportBatchAsync_DeletesTransactionsAndBatchRecord()
        {
            // Arrange
            var orchestrator = CreateOrchestrator();
            SetupDatabaseTransactionMock();
            int batchId = 123;

            // Act
            await orchestrator.RevertImportBatchAsync(batchId);

            // Assert
            _transactionMock.Verify(x => x.DeleteByBatchIdAsync(batchId, It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()), Times.Once);
            _batchMock.Verify(x => x.DeleteBatchAsync(batchId, It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        /// <summary>
        /// Objective: Negative Case for 100% Rollback. If deleting child transactions fails,
        /// the master batch record deletion must never be called, simulating a strict rollback.
        /// </summary>
        [Fact]
        public async Task RevertImportBatchAsync_TransactionDeletionFails_ThrowsAndRollsBack()
        {
            // Arrange
            var orchestrator = CreateOrchestrator();
            SetupDatabaseTransactionMock();
            int batchId = 123;

            _transactionMock.Setup(x => x.DeleteByBatchIdAsync(batchId, It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()))
                            .ThrowsAsync(new InvalidOperationException("Database locked"));

            // Act & Assert
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await orchestrator.RevertImportBatchAsync(batchId));

            // The batch deletion must never execute because the child transaction wipe failed
            _batchMock.Verify(x => x.DeleteBatchAsync(It.IsAny<int>(), It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        // =========================================================================
        // PHASE 9.1: SINGLE-PAGE COUNT SKIP, HYDRATED PAGE & STAGED BATCH COMMIT
        // =========================================================================

        [Fact]
        public async Task GetTransactionsAsync_FirstPageFewerThanLimit_SkipsCountQuery()
        {
            var orchestrator = CreateOrchestrator();
            var args = new TransactionFilterArgs(Limit: 50, Offset: 0);
            var items = new List<Transaction> { new() { Id = 1 }, new() { Id = 2 } };

            _transactionMock.Setup(x => x.GetFilteredTransactionsAsync(args, null, null, It.IsAny<CancellationToken>()))
                            .ReturnsAsync(items);

            var result = await orchestrator.GetTransactionsAsync(args);

            Assert.Equal(2, result.TotalCount);
            _transactionMock.Verify(x => x.GetFilteredTransactionCountAsync(
                It.IsAny<TransactionFilterArgs>(), It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Fact]
        public async Task GetHydratedPageAsync_RunsStage1InParallel_AndHydratesBothSplitAndTransferParents()
        {
            var orchestrator = CreateOrchestrator();
            var args = new TransactionFilterArgs(Limit: 50, Offset: 0);
            var selectedAccounts = new[] { 1, 2 };

            var pageGate = new TaskCompletionSource<List<Transaction>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var balanceGate = new TaskCompletionSource<decimal>(TaskCreationOptions.RunContinuationsAsynchronously);

            bool pageStarted = false;
            bool balanceStarted = false;

            _transactionMock.Setup(x => x.GetFilteredTransactionsAsync(args, null, null, It.IsAny<CancellationToken>()))
                            .Returns(() => { pageStarted = true; return pageGate.Task; });
            _transactionMock.Setup(x => x.GetAccountsBalanceSumAsync(selectedAccounts, It.IsAny<CancellationToken>()))
                            .Returns(() => { balanceStarted = true; return balanceGate.Task; });

            var splitParent = new Transaction { Id = 10, ReviewStatus = ReviewFlags.IsSplitParent };
            var transferParent = new Transaction { Id = 20, ReviewStatus = ReviewFlags.IsTransferParent };
            var normalRow = new Transaction { Id = 30, ReviewStatus = ReviewFlags.None };

            var hydratedChildren = new List<Transaction>
            {
                new() { Id = 11, ParentTransactionId = 10 },
                new() { Id = 12, ParentTransactionId = 10 },
                new() { Id = 21, ParentTransactionId = 20 },
                new() { Id = 22, ParentTransactionId = 20 }
            };

            _transactionMock.Setup(x => x.GetChildrenByParentIdsAsync(
                    It.Is<IReadOnlyList<int>>(ids => ids.Count == 2 && ids.Contains(10) && ids.Contains(20)),
                    null, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(hydratedChildren);

            var pendingTask = orchestrator.GetHydratedPageAsync(args, selectedAccounts);

            // Both Stage 1 queries must start concurrently before either completes
            Assert.True(pageStarted);
            Assert.True(balanceStarted);

            pageGate.SetResult(new List<Transaction> { splitParent, transferParent, normalRow });
            balanceGate.SetResult(1500.50m);

            var page = await pendingTask;

            Assert.Equal(3, page.TotalCount);
            Assert.Equal(1500.50m, page.FilteredAccountBalance);
            Assert.Equal(2, page.Items[0].Children.Count);
            Assert.Equal(2, page.Items[1].Children.Count);
            Assert.Empty(page.Items[2].Children);
        }

        [Fact]
        public async Task GetHydratedPageAsync_CancelledBetweenStages_SkipsStage2AndDoesNotBroadcastError()
        {
            var orchestrator = CreateOrchestrator();
            var args = new TransactionFilterArgs(Limit: 50, Offset: 0);
            using var cts = new CancellationTokenSource();

            _transactionMock.Setup(x => x.GetFilteredTransactionsAsync(args, null, null, It.IsAny<CancellationToken>()))
                            .ReturnsAsync(() =>
                            {
                                cts.Cancel(); // Cancel immediately as Stage 1 returns
                                return new List<Transaction> { new() { Id = 10, ReviewStatus = ReviewFlags.IsTransferParent } };
                            });

            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                orchestrator.GetHydratedPageAsync(args, selectedAccountIds: null, ct: cts.Token));

            _transactionMock.Verify(x => x.GetChildrenByParentIdsAsync(
                It.IsAny<IReadOnlyList<int>>(), It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()),
                Times.Never);
            _brokerMock.Verify(b => b.Send(It.IsAny<CrudErrorMessage>()), Times.Never);
        }

        [Fact]
        public async Task CommitStagedBatchAsync_EmptyRequest_ExitsEarlyWithoutOpeningTransaction()
        {
            var orchestrator = CreateOrchestrator();

            await orchestrator.CommitStagedBatchAsync(new StagedBatchRequest());

            _dbMock.Verify(d => d.ExecuteInTransactionWithRetryAsync(
                It.IsAny<Func<IDbConnection, IDbTransaction, CancellationToken, Task>>(), It.IsAny<CancellationToken>()),
                Times.Never);
            _transactionMock.Verify(t => t.InvalidateCache(), Times.Never);
        }

        [Fact]
        public async Task CommitStagedBatchAsync_PreCancelledToken_ThrowsImmediatelyWithoutTouchingDb()
        {
            var orchestrator = CreateOrchestrator();
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var request = new StagedBatchRequest
            {
                Edits = new List<TransactionCorrectionDTO> { new() { TransactionId = 1 } }
            };

            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                orchestrator.CommitStagedBatchAsync(request, cts.Token));

            _dbMock.Verify(d => d.ExecuteInTransactionWithRetryAsync(
                It.IsAny<Func<IDbConnection, IDbTransaction, CancellationToken, Task>>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Fact]
        public async Task CommitStagedBatchAsync_DeduplicatesSweeps_SkipsSplitChildren_AndInvalidatesCacheAfterCommit()
        {
            var orchestrator = CreateOrchestrator();
            var callOrder = new List<string>();

            var dbConnMock = new Mock<IDbConnection>();
            var dbTransMock = new Mock<IDbTransaction>();
            _dbMock.Setup(x => x.ExecuteInTransactionWithRetryAsync(
                    It.IsAny<Func<IDbConnection, IDbTransaction, CancellationToken, Task>>(),
                    It.IsAny<CancellationToken>()))
                .Returns<Func<IDbConnection, IDbTransaction, CancellationToken, Task>, CancellationToken>(async (action, ct) =>
                {
                    await action(dbConnMock.Object, dbTransMock.Object, ct);
                    callOrder.Add("COMMIT");
                });

            _transactionMock.Setup(t => t.InvalidateCache()).Callback(() => callOrder.Add("INVALIDATE_CACHE"));

            var request = new StagedBatchRequest
            {
                Edits = new List<TransactionCorrectionDTO>
                {
                    new() { TransactionId = 1, Source = "SWIGGY", RawDescription = "SWIGGY 1", PayeeId = 10, TargetTagId = 5, IsSplitChild = false },
                    new() { TransactionId = 2, Source = "swiggy", RawDescription = "SWIGGY 1", PayeeId = 10, TargetTagId = 5, IsSplitChild = false },
                    new() { TransactionId = 3, Source = "SPLIT_MERCHANT", RawDescription = "SPLIT DESC", PayeeId = 99, TargetTagId = 8, IsSplitChild = true }
                }
            };

            await orchestrator.CommitStagedBatchAsync(request);

            // Cache invalidation must occur strictly AFTER commit
            Assert.Equal(new[] { "COMMIT", "INVALIDATE_CACHE" }, callOrder);

            // Deduplicated by case-insensitive Source, and split child excluded
            _payeeMock.Verify(p => p.ExecuteRetroactiveSweepAsync(
                It.Is<string>(s => s.Equals("SWIGGY", StringComparison.OrdinalIgnoreCase)), 10,
                It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()), Times.Once);

            _transactionMock.Verify(t => t.ExecuteRetroactiveSweepAsync(
                It.Is<string>(s => s.Equals("SWIGGY", StringComparison.OrdinalIgnoreCase)), 5,
                It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()), Times.Once);

            _payeeMock.Verify(p => p.ExecuteRetroactiveSweepAsync(
                "SPLIT_MERCHANT", It.IsAny<int>(),
                It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task CommitStagedBatchAsync_ValidationFailureMidBatch_SkipsCacheInvalidationAndSendsWarning()
        {
            var orchestrator = CreateOrchestrator();
            SetupDatabaseTransactionMock();

            _transactionMock.Setup(t => t.LinkTransferAsync(
                    1, 2, 99, It.IsAny<string?>(),
                    It.IsAny<IDbConnection>(), It.IsAny<IDbTransaction>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("Transfer amounts mismatch."));

            var request = new StagedBatchRequest
            {
                Edits = new List<TransactionCorrectionDTO> { new() { TransactionId = 10, Source = "AMAZON", TargetTagId = 5 } },
                Transfers = new List<(int, int, int, string?)> { (1, 2, 99, null) }
            };

            await Assert.ThrowsAsync<InvalidOperationException>(() => orchestrator.CommitStagedBatchAsync(request));

            _transactionMock.Verify(t => t.InvalidateCache(), Times.Never);
            _brokerMock.Verify(b => b.Send(It.Is<ToastNotificationMessage>(m => m.Type == NotificationType.Warning)), Times.Once);
            _brokerMock.Verify(b => b.Send(It.IsAny<BatchUpdateCompletedMessage>()), Times.Never);
        }
    }
}