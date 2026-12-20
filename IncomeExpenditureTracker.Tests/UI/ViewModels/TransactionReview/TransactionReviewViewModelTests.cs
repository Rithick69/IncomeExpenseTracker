using System;
using System.Collections.Generic;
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

public class TransactionReviewViewModelTests : IDisposable
{
    private readonly Mock<ITransactionReviewOrchestrator> _orchestratorMock = new();
    private readonly Mock<IMasterDataOrchestrator> _masterDataMock = new();
    private readonly Mock<IApplicationBroker> _brokerMock = new();
    private TransactionReviewViewModel? _vm;

    public TransactionReviewViewModelTests()
    {
        ViewModelBase.IsTestEnvironment = true;
        SetupDefaultMasterData();
    }

    public void Dispose()
    {
        _vm?.Dispose();
    }

    // =========================================================================
    // 1. STARTUP GATE (_isInitialized) & SINGLE CONTINUOUS OVERLAY
    // =========================================================================

    [Fact]
    public async Task InitializeAsync_GatesEarlyPageSizeChanges_AndShowsSingleOverlay()
    {
        var accountsGate = new TaskCompletionSource<IReadOnlyList<AccountDisplayDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _masterDataMock.Setup(m => m.GetAccountDisplaysAsync(It.IsAny<CancellationToken>()))
            .Returns(() => accountsGate.Task);

        _orchestratorMock.Setup(o => o.GetTotalGlobalBalanceAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(2500m);
        _orchestratorMock.Setup(o => o.GetHydratedPageAsync(
                It.IsAny<TransactionFilterArgs>(), It.IsAny<IReadOnlyList<int>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreatePage(totalCount: 1, CreateRowNode(1, accountId: 1, debit: 100m)));

        _vm = CreateViewModel();

        // While startup is still suspended, changing SelectedPageSize must NOT fire a premature DB query
        _vm.SelectedPageSize = 100;
        _orchestratorMock.Verify(o => o.GetHydratedPageAsync(
            It.IsAny<TransactionFilterArgs>(), It.IsAny<IReadOnlyList<int>?>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // Release master data
        accountsGate.SetResult(new List<AccountDisplayDto>
        {
            new() { Id = 1, InstitutionName = "HDFC", AccountType = "Savings", MaskedNumber = "•••• 0001" }
        });
        await _vm.InitializationTask;

        Assert.Single(GetVisibleRows(_vm));

        Assert.Equal(2500m, _vm.FilterBar.TotalGlobalBalance);
        _brokerMock.Verify(b => b.Send(It.IsAny<ShowLoadingOverlayMessage>()), Times.Once);
        _brokerMock.Verify(b => b.Send(It.IsAny<HideLoadingOverlayMessage>()), Times.Once);
    }

    // =========================================================================
    // 2. LATEST-REQUEST WINS, STALE RESPONSE DROP & OVERLAY OWNERSHIP
    // =========================================================================

    [Fact]
    public async Task RefreshGridAsync_LatestRequestWins_DiscardsStaleResponseAndOwnsOverlay()
    {
        int callNumber = 0;
        var req1Gate = new TaskCompletionSource<HydratedTransactionPageDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var req2Gate = new TaskCompletionSource<HydratedTransactionPageDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken req1Token = default;

        _orchestratorMock.Setup(o => o.GetHydratedPageAsync(
                It.IsAny<TransactionFilterArgs>(), It.IsAny<IReadOnlyList<int>?>(), It.IsAny<CancellationToken>()))
            .Returns<TransactionFilterArgs, IReadOnlyList<int>?, CancellationToken>((_, _, ct) =>
            {
                int current = Interlocked.Increment(ref callNumber);
                if (current == 1)
                    return Task.FromResult(CreatePage(1, CreateRowNode(1, accountId: 1, debit: 10m)));

                if (current == 2)
                {
                    req1Token = ct;
                    return req1Gate.Task;
                }

                return req2Gate.Task;
            });

        _vm = CreateViewModel();
        await _vm.InitializationTask;
        _brokerMock.Invocations.Clear();

        // Fire Request #1 (suspended) and then immediately fire Request #2 (newer)
        var task1 = _vm.RefreshGridCommand.ExecuteAsync(null);
        var task2 = _vm.RefreshGridCommand.ExecuteAsync(null);

        Assert.True(req1Token.IsCancellationRequested);

        // Complete Request #2 first -> grid must show Row #200 and hide overlay once
        req2Gate.SetResult(CreatePage(1, CreateRowNode(200, accountId: 1, debit: 200m)));
        await task2;

        Assert.Equal(200, Assert.Single(GetVisibleRows(_vm)).Id);
        _brokerMock.Verify(b => b.Send(It.IsAny<HideLoadingOverlayMessage>()), Times.Once);

        // Now complete stale Request #1 with Row #100 (even ignoring CT) -> must be ignored completely
        req1Gate.SetResult(CreatePage(1, CreateRowNode(100, accountId: 1, debit: 100m)));
        await task1;

        Assert.Equal(200, Assert.Single(GetVisibleRows(_vm)).Id);
        _brokerMock.Verify(b => b.Send(It.IsAny<HideLoadingOverlayMessage>()), Times.Once);
    }

    // =========================================================================
    // 3. EXIT / DISPOSE MID-FLIGHT
    // =========================================================================

    [Fact]
    public async Task Dispose_WhileRefreshInFlight_CancelsTokenHidesOverlayAndIgnoresLateResult()
    {
        int calls = 0;
        var inFlightGate = new TaskCompletionSource<HydratedTransactionPageDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken inFlightToken = default;

        _orchestratorMock.Setup(o => o.GetHydratedPageAsync(
                It.IsAny<TransactionFilterArgs>(), It.IsAny<IReadOnlyList<int>?>(), It.IsAny<CancellationToken>()))
            .Returns<TransactionFilterArgs, IReadOnlyList<int>?, CancellationToken>((_, _, ct) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                    return Task.FromResult(CreatePage(1, CreateRowNode(1, accountId: 1, debit: 50m)));

                inFlightToken = ct;
                return inFlightGate.Task;
            });

        _vm = CreateViewModel();
        await _vm.InitializationTask;
        _brokerMock.Invocations.Clear();

        var refreshTask = _vm.RefreshGridCommand.ExecuteAsync(null);

        // Dispose while refresh is still suspended
        _vm.Dispose();

        Assert.True(inFlightToken.IsCancellationRequested);
        _brokerMock.Verify(b => b.Send(It.IsAny<HideLoadingOverlayMessage>()), Times.Once);

        // Late completion after Dispose must not overwrite rows or broadcast error toast
        inFlightGate.SetResult(CreatePage(1, CreateRowNode(999, accountId: 1, debit: 999m)));
        await refreshTask;

        Assert.Equal(1, Assert.Single(GetVisibleRows(_vm)).Id);
        _brokerMock.Verify(b => b.Send(It.Is<ToastNotificationMessage>(m => m.Type == NotificationType.Error)), Times.Never);
    }

    // =========================================================================
    // 4. PAGINATION LOCK, OFFSET ROLLBACK & INVALID PAGE SIZE GUARD
    // =========================================================================

    [Fact]
    public async Task NextPageAsync_FailedFetch_RollsBackOffsetSoRetryRequestsSamePage()
    {
        var requestedOffsets = new List<int>();
        int callCount = 0;

        _orchestratorMock.Setup(o => o.GetHydratedPageAsync(
                It.IsAny<TransactionFilterArgs>(), It.IsAny<IReadOnlyList<int>?>(), It.IsAny<CancellationToken>()))
            .Returns<TransactionFilterArgs, IReadOnlyList<int>?, CancellationToken>((args, _, _) =>
            {
                requestedOffsets.Add(args.Offset ?? 0);
                int current = Interlocked.Increment(ref callCount);

                if (current == 1)
                    return Task.FromResult(CreatePage(totalCount: 120, CreateRowNode(1, accountId: 1, debit: 10m)));

                if (current == 2)
                    return Task.FromException<HydratedTransactionPageDto>(new InvalidOperationException("SQLITE_IOERR"));

                return Task.FromResult(CreatePage(totalCount: 120, CreateRowNode(51, accountId: 1, debit: 20m)));
            });

        _vm = CreateViewModel();
        await _vm.InitializationTask;

        Assert.True(_vm.CanGoNext);

        // First NextPage fails -> offset must roll back from 50 to 0
        await _vm.NextPageCommand.ExecuteAsync(null);
        // Retry NextPage -> must request offset 50 again (not 100)
        await _vm.NextPageCommand.ExecuteAsync(null);

        Assert.Equal(new[] { 0, 50, 50 }, requestedOffsets);
        Assert.Equal(51, Assert.Single(GetVisibleRows(_vm)).Id);
    }


    [Fact]
    public async Task NextPageAsync_ConcurrentDoubleClick_FetchesOnceAndAdvancesSinglePage()
    {
        var requestedOffsets = new List<int>();
        var page2Gate = new TaskCompletionSource<HydratedTransactionPageDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        int callCount = 0;

        _orchestratorMock.Setup(o => o.GetHydratedPageAsync(
                It.IsAny<TransactionFilterArgs>(), It.IsAny<IReadOnlyList<int>?>(), It.IsAny<CancellationToken>()))
            .Returns<TransactionFilterArgs, IReadOnlyList<int>?, CancellationToken>((args, _, _) =>
            {
                requestedOffsets.Add(args.Offset ?? 0);
                if (Interlocked.Increment(ref callCount) == 1)
                    return Task.FromResult(CreatePage(totalCount: 200, CreateRowNode(1, accountId: 1, debit: 10m)));

                return page2Gate.Task;
            });

        _vm = CreateViewModel();
        await _vm.InitializationTask;

        // Fire two NextPage clicks concurrently while page 2 is suspended
        var click1 = _vm.NextPageCommand.ExecuteAsync(null);
        var click2 = _vm.NextPageCommand.ExecuteAsync(null);

        page2Gate.SetResult(CreatePage(totalCount: 200, CreateRowNode(51, accountId: 1, debit: 20m)));
        await Task.WhenAll(click1, click2);

        // Only one page-2 fetch (offset 50), never offset 100
        Assert.Equal(new[] { 0, 50 }, requestedOffsets);
        Assert.Equal(51, Assert.Single(GetVisibleRows(_vm)).Id);
    }

    [Fact]
    public async Task RevertBatchAsync_ConcurrentDoubleClick_ExecutesOrchestratorOnce()
    {
        var revertGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        _orchestratorMock.Setup(o => o.GetHydratedPageAsync(
                It.IsAny<TransactionFilterArgs>(), It.IsAny<IReadOnlyList<int>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreatePage(1, CreateRowNode(1, accountId: 1, debit: 10m)));

        _orchestratorMock.Setup(o => o.RevertImportBatchAsync(1, It.IsAny<CancellationToken>()))
            .Returns(() => revertGate.Task);

        _vm = CreateViewModel();
        await _vm.InitializationTask;

        // Select batch #1 in FilterBar.BatchFilter
        // (Adjust property name if MultiSelectFilterViewModel uses Items/AllOptions instead of Options)
        _vm.FilterBar.BatchFilter.Options[0].IsSelected = true;

        // Fire two RevertBatch clicks concurrently while the first is suspended
        var click1 = _vm.RevertBatchCommand.ExecuteAsync(null);
        var click2 = _vm.RevertBatchCommand.ExecuteAsync(null);

        Assert.True(_vm.IsBusy);

        revertGate.SetResult(true);
        await Task.WhenAll(click1, click2);

        Assert.False(_vm.IsBusy);
        _orchestratorMock.Verify(
            o => o.RevertImportBatchAsync(1, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task BulkStageEdit_RepeatedOnSameRow_UpdatesInPlaceWithoutDuplicatingCart()
    {
        _orchestratorMock.Setup(o => o.GetHydratedPageAsync(
                It.IsAny<TransactionFilterArgs>(), It.IsAny<IReadOnlyList<int>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreatePage(1, CreateRowNode(20, accountId: 1, debit: 75m)));

        _vm = CreateViewModel();
        await _vm.InitializationTask;

        var row = Assert.Single(GetVisibleRows(_vm));

        // Stage #1: apply "Food"
        row.IsSelected = true;
        _vm.BulkActions.BulkTag = "Food";
        _vm.BulkActions.ApplyBulkChangesCommand.Execute(null);

        // Immediate double-click without re-selecting is a no-op (selection cleared)
        _vm.BulkActions.ApplyBulkChangesCommand.Execute(null);

        Assert.Equal(1, _vm.StagedEditsCount);
        Assert.Equal("Food", Assert.Single(_vm.StagingViewModel.StagedCorrections).NewTag);

        // Stage #2 on the same row: apply "Travel" -> updates in-place, still 1 cart entry
        row.IsSelected = true;
        _vm.BulkActions.BulkTag = "Travel";
        _vm.BulkActions.ApplyBulkChangesCommand.Execute(null);

        Assert.Equal(1, _vm.StagedEditsCount);
        Assert.Equal("Travel", Assert.Single(_vm.StagingViewModel.StagedCorrections).NewTag);
    }

    [Fact]
    public async Task SelectedPageSize_InvalidValue_ResetsToDefault50()
    {
        _orchestratorMock.Setup(o => o.GetHydratedPageAsync(
                It.IsAny<TransactionFilterArgs>(), It.IsAny<IReadOnlyList<int>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreatePage(0));

        _vm = CreateViewModel();
        await _vm.InitializationTask;
        await WaitUntilAsync(() => _vm.PageInfo == "Showing 0 transactions");

        _vm.SelectedPageSize = 999;

        Assert.Equal(50, _vm.SelectedPageSize);
    }

    // =========================================================================
    // 5. SELECTION (IsAllSelected) & GROUP-SAFE EXPANSION (Option B)
    // =========================================================================

    [Fact]
    public async Task IsAllSelected_AndExpandTransferParent_SelectsOnlySelectableRowsAndInheritsGroupKeys()
    {
        var transferParent = new Transaction
        {
            Id = 10,
            Date = new DateTime(2026, 3, 31),
            AccountId = null,
            Source = "HDFC → SBI",
            Debit = 500m,
            Credit = 500m,
            ReviewStatus = ReviewFlags.IsTransferParent
        };
        var debitLeg = new Transaction
        {
            Id = 11,
            Date = new DateTime(2026, 3, 31),
            AccountId = 1,
            ParentTransactionId = 10,
            Debit = 500m
        };
        var creditLeg = new Transaction
        {
            Id = 12,
            Date = new DateTime(2026, 4, 2), // Cross-date settlement
            AccountId = 2,
            ParentTransactionId = 10,
            Credit = 500m
        };

        var standardRow = CreateRowNode(20, accountId: 1, debit: 75m);

        _orchestratorMock.Setup(o => o.GetHydratedPageAsync(
                It.IsAny<TransactionFilterArgs>(), It.IsAny<IReadOnlyList<int>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreatePage(
                totalCount: 2,
                new HydratedTransactionNodeDto(transferParent, new[] { debitLeg, creditLeg }),
                standardRow));

        _vm = CreateViewModel();
        await _vm.InitializationTask;

        // Expand TransferParent -> 2 child legs inserted directly beneath it
        var parentRowVm = GetVisibleRows(_vm).Single(r => r.Id == 10);
        parentRowVm.IsExpanded = true;

        var visibleAfterExpand = GetVisibleRows(_vm);
        Assert.Equal(4, visibleAfterExpand.Count);
        Assert.Equal(new[] { 10, 11, 12, 20 }, visibleAfterExpand.Select(r => r.Id).ToArray());

        // Group-safe expansion: credit leg (April 2) inherits parent's March 31 EffectiveGroupDate
        var creditLegVm = visibleAfterExpand.Single(r => r.Id == 12);
        Assert.Equal(new DateTime(2026, 3, 31), creditLegVm.EffectiveGroupDate);
        Assert.True(creditLegVm.IsTransferLeg);
        Assert.False(creditLegVm.IsSplitChild);

        // Select All -> must select ONLY standardRow (Id 20), skipping TransferParent (10) and child legs (11, 12)
        _vm.IsAllSelected = true;

        Assert.False(parentRowVm.IsSelected);
        Assert.False(creditLegVm.IsSelected);
        Assert.True(visibleAfterExpand.Single(r => r.Id == 20).IsSelected);
        Assert.Equal(1, _vm.BulkActions.SelectedCount);
    }

    // =========================================================================
    // HELPERS
    // =========================================================================

    private TransactionReviewViewModel CreateViewModel() =>
        new(_orchestratorMock.Object, _masterDataMock.Object, _brokerMock.Object);

    private void SetupDefaultMasterData()
    {
        _masterDataMock.Setup(m => m.GetAccountDisplaysAsync(It.IsAny<CancellationToken>()))
        .ReturnsAsync(new List<AccountDisplayDto>
        {
            new() { Id = 1, InstitutionName = "HDFC", AccountType = "Savings", MaskedNumber = "•••• 0001" },
            new() { Id = 2, InstitutionName = "SBI", AccountType = "Savings", MaskedNumber = "•••• 0002" }
        });
        _masterDataMock.Setup(m => m.GetAllPayeesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Payee> { new() { Id = 1, Name = "Swiggy" } });
        _masterDataMock.Setup(m => m.GetAllTagsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Tag> { new() { Id = 1, Name = "Food" }, new() { Id = 2, Name = "Transfer" } });
        _masterDataMock.Setup(m => m.GetPagedImportBatchesAsync(
            It.IsAny<TaxonomyPageRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PagedResult<ImportBatch>
                {
                    Items = new List<ImportBatch> { new() { Id = 1, FileName = "Statement_Jan.xlsx" } },
                    TotalCount = 1
                });
        _masterDataMock.Setup(m => m.GetAllEntitiesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Entity> { new() { Id = 1, Name = "HDFC" } });
        _orchestratorMock.Setup(o => o.GetTotalGlobalBalanceAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(1000m);
    }

    private static HydratedTransactionNodeDto CreateRowNode(int id, int accountId, decimal debit = 0m, decimal credit = 0m) =>
        new(
            new Transaction
            {
                Id = id,
                Date = DateTime.Today,
                AccountId = accountId,
                Source = $"MERCHANT_{id}",
                Description = $"DESC_{id}",
                Debit = debit,
                Credit = credit
            },
            Array.Empty<Transaction>());

    private static HydratedTransactionPageDto CreatePage(int totalCount, params HydratedTransactionNodeDto[] nodes) =>
        new(nodes, totalCount, 0m);

    private static List<TransactionRowViewModel> GetVisibleRows(TransactionReviewViewModel vm) =>
        vm.TransactionsView.Cast<TransactionRowViewModel>().ToList();

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 2000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Condition was not met within timeout.");
            await Task.Delay(10);
        }
    }
}