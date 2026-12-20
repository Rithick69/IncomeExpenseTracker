using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Xunit;
using IncomeExpenditureTracker.Models;
using IncomeExpenditureTracker.Services.Messaging;
using IncomeExpenditureTracker.Services.Orchestration;
using IncomeExpenditureTracker.UI.Shared;
using IncomeExpenditureTracker.UI.TransactionReview;

namespace IncomeExpenditureTracker.Tests.UI.ViewModels.TransactionReview;

public class StagingReviewModalViewModelTests : IDisposable
{
    private readonly Mock<ITransactionReviewOrchestrator> _orchestratorMock = new();
    private readonly Mock<IMasterDataOrchestrator> _masterDataMock = new();
    private readonly Mock<IApplicationBroker> _brokerMock = new();
    private readonly StagingReviewModalViewModel _vm;

    public StagingReviewModalViewModelTests()
    {
        ViewModelBase.IsTestEnvironment = true;

        _masterDataMock.Setup(m => m.GetTagIdsByNamesAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { { "Food", 1 }, { "Transfer", 2 } });
        _masterDataMock.Setup(m => m.GetPayeeIdsByNamesAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { { "Swiggy", 10 } });

        _vm = new StagingReviewModalViewModel(
            _orchestratorMock.Object,
            _masterDataMock.Object,
            _brokerMock.Object);
    }

    public void Dispose()
    {
        _vm.Dispose();
    }

    // =========================================================================
    // 1. O(1) INDEXES, BATCHING & SNAPSHOT ISOLATION
    // =========================================================================

    [Fact]
    public void ExecuteBatch_EmitsSingleReset_AndMaintainsO1ConflictAndAffectedIndexes()
    {
        int resetEvents = 0;
        _vm.DisplayRows.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset)
                resetEvents++;
        };

        _vm.ExecuteBatch(() =>
        {
            for (int i = 1; i <= 50; i++)
            {
                _vm.StagedCorrections.Add(new TransactionCorrectionRowViewModel
                {
                    TransactionId = i,
                    OperationType = StagedOperationType.Edit,
                    NewTag = "Food"
                });
            }

            _vm.StagedCorrections.Add(new TransactionCorrectionRowViewModel
            {
                TransactionId = 100,
                OperationType = StagedOperationType.UnlinkTransfer,
                AffectedTransactionIds = new List<int> { 100, 101, 102 }
            });
        });

        Assert.Equal(1, resetEvents);
        Assert.Equal(51, _vm.TotalEditsCount);

        // O(1) checks across primary ID and AffectedTransactionIds
        Assert.True(_vm.HasAnyStagedOperation(101));
        Assert.True(_vm.HasAnyStagedOperation(102));
        Assert.True(_vm.HasConflictingStagedOperation(101));
        Assert.False(_vm.HasConflictingStagedOperation(1)); // Standard Edit is not a structural conflict

        // Snapshot isolation: subsequent mutations must not alter taken snapshots
        var editsSnapshot = _vm.GetStagedEditsSnapshot();
        var idsSnapshot = _vm.GetAffectedTransactionIdsSnapshot();

        _vm.RemoveOperationsForIds(1, 102);

        Assert.Equal(50, editsSnapshot.Count);
        Assert.Contains(102, idsSnapshot);
        Assert.False(_vm.HasAnyStagedOperation(1));
        Assert.False(_vm.HasAnyStagedOperation(100)); // Removing by leg 102 removes parent op 100
    }

    // =========================================================================
    // 2. RACE & RE-ENTRANCY GUARDS WHILE COMMIT IS IN FLIGHT
    // =========================================================================

    [Fact]
    public async Task CommitUpdatesAsync_WhileInFlight_BlocksDuplicateCommitCloseAndDiscard()
    {
        var commitGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool closeInvoked = false;

        _vm.IsVisible = true;
        _vm.CloseAction = () => closeInvoked = true;
        _vm.StagedCorrections.Add(new TransactionCorrectionRowViewModel
        {
            TransactionId = 1,
            OperationType = StagedOperationType.Edit,
            NewTag = "Food",
            NewPayee = "Swiggy"
        });

        _orchestratorMock
            .Setup(o => o.CommitStagedBatchAsync(It.IsAny<StagedBatchRequest>(), It.IsAny<CancellationToken>()))
            .Returns(() => commitGate.Task);

        // Start first commit (suspends mid-flight)
        var firstCommit = _vm.CommitUpdatesCommand.ExecuteAsync(null);

        Assert.True(_vm.IsCommitting);
        Assert.False(_vm.CanCommit);

        // Attempt re-entrant commit, close, discard, and discard-all while in flight
        await _vm.CommitUpdatesCommand.ExecuteAsync(null);
        await _vm.CloseCommand.ExecuteAsync(null);
        await _vm.DiscardCorrectionCommand.ExecuteAsync(_vm.StagedCorrections[0]);
        await _vm.DiscardAllCommand.ExecuteAsync(null);

        Assert.Single(_vm.StagedCorrections);
        Assert.False(closeInvoked);
        _orchestratorMock.Verify(
            o => o.CommitStagedBatchAsync(It.IsAny<StagedBatchRequest>(), It.IsAny<CancellationToken>()),
            Times.Once);

        // Release commit
        commitGate.SetResult(true);
        await firstCommit;

        Assert.False(_vm.IsCommitting);
        Assert.Empty(_vm.StagedCorrections);
        Assert.False(_vm.IsVisible);
        Assert.True(closeInvoked);
    }

    // =========================================================================
    // 3. PARALLEL TAXONOMY RESOLUTION & DEDUPLICATED CREATION
    // =========================================================================

    [Fact]
    public async Task CommitUpdatesAsync_CreatesNewTagOnce_AndPassesTaxonomyCreatedTrue()
    {
        bool? receivedTaxonomyCreated = null;
        _vm.OnCommitCompletedAsync = created =>
        {
            receivedTaxonomyCreated = created;
            return Task.CompletedTask;
        };

        _masterDataMock.Setup(m => m.GetOrCreateTagAsync("Travel", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(99);

        _vm.StagedCorrections.Add(new TransactionCorrectionRowViewModel { TransactionId = 1, NewTag = "Travel" });
        _vm.StagedCorrections.Add(new TransactionCorrectionRowViewModel { TransactionId = 2, NewTag = "travel" });

        await _vm.CommitUpdatesCommand.ExecuteAsync(null);

        _masterDataMock.Verify(m => m.GetOrCreateTagAsync("Travel", null, It.IsAny<CancellationToken>()), Times.Once);
        Assert.True(receivedTaxonomyCreated);
    }

    // =========================================================================
    // 4. FAILURE / CANCEL ROLLBACK & EXIT (DISPOSE)
    // =========================================================================

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommitUpdatesAsync_ThrowsValidationOrCancel_PreservesCartAndHidesOverlay(bool isCancel)
    {
        _vm.IsVisible = true;
        _vm.StagedCorrections.Add(new TransactionCorrectionRowViewModel
        {
            TransactionId = 5,
            OperationType = StagedOperationType.Edit,
            NewTag = "Food"
        });

        Exception ex = isCancel
            ? new OperationCanceledException()
            : new InvalidOperationException("Split math mismatch.");

        _orchestratorMock
            .Setup(o => o.CommitStagedBatchAsync(It.IsAny<StagedBatchRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(ex);

        await _vm.CommitUpdatesCommand.ExecuteAsync(null);

        Assert.Single(_vm.StagedCorrections);
        Assert.True(_vm.IsVisible);
        Assert.False(_vm.IsCommitting);
        _brokerMock.Verify(b => b.Send(It.IsAny<HideLoadingOverlayMessage>()), Times.Once);
    }

    [Fact]
    public async Task DiscardCorrectionAsync_RemovesItem_TriggersCallback_AndAutoClosesWhenEmpty()
    {
        int discardCallbacks = 0;
        bool closed = false;
        _vm.IsVisible = true;
        _vm.CloseAction = () => closed = true;
        _vm.OnDiscardCompletedAsync = () => { discardCallbacks++; return Task.CompletedTask; };

        var first = new TransactionCorrectionRowViewModel { TransactionId = 1 };
        var second = new TransactionCorrectionRowViewModel { TransactionId = 2 };
        _vm.StagedCorrections.Add(first);
        _vm.StagedCorrections.Add(second);

        await _vm.DiscardCorrectionCommand.ExecuteAsync(first);
        Assert.Single(_vm.StagedCorrections);
        Assert.True(_vm.IsVisible);
        Assert.False(closed);

        await _vm.DiscardCorrectionCommand.ExecuteAsync(second);
        Assert.Empty(_vm.StagedCorrections);
        Assert.False(_vm.IsVisible);
        Assert.True(closed);
        Assert.Equal(2, discardCallbacks);
    }

    [Fact]
    public void Dispose_UnsubscribesCollectionChanged_AndUnregistersBroker()
    {
        _vm.Dispose();

        // Adding after dispose must not rebuild DisplayRows
        _vm.StagedCorrections.Add(new TransactionCorrectionRowViewModel { TransactionId = 99 });

        Assert.Empty(_vm.DisplayRows);
        _brokerMock.Verify(b => b.UnregisterAll(_vm), Times.Once);
    }

    [Fact]
    public async Task DiscardCorrectionAsync_WhileInFlight_BlocksConcurrentCommitAndDuplicateDiscard()
    {
        var discardGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _vm.OnDiscardCompletedAsync = () => discardGate.Task;

        var item1 = new TransactionCorrectionRowViewModel { TransactionId = 1, NewTag = "Food" };
        var item2 = new TransactionCorrectionRowViewModel { TransactionId = 2, NewTag = "Food" };
        _vm.StagedCorrections.Add(item1);
        _vm.StagedCorrections.Add(item2);

        // Start discarding item1 (suspends awaiting grid refresh)
        var firstDiscard = _vm.DiscardCorrectionCommand.ExecuteAsync(item1);

        Assert.True(_vm.IsDiscarding);
        Assert.False(_vm.CanCommit);

        // Concurrent Commit and Discard on item2 must both be ignored while discard is in flight
        await _vm.CommitUpdatesCommand.ExecuteAsync(null);
        await _vm.DiscardCorrectionCommand.ExecuteAsync(item2);

        Assert.Single(_vm.StagedCorrections);
        Assert.Equal(2, _vm.StagedCorrections[0].TransactionId);
        _orchestratorMock.Verify(
            o => o.CommitStagedBatchAsync(It.IsAny<StagedBatchRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);

        discardGate.SetResult(true);
        await firstDiscard;

        Assert.False(_vm.IsDiscarding);
        Assert.True(_vm.CanCommit);
    }
}