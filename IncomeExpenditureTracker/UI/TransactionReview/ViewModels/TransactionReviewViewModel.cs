using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using IncomeExpenditureTracker.Models;
using IncomeExpenditureTracker.Services.Messaging;
using IncomeExpenditureTracker.Services.Orchestration;
using IncomeExpenditureTracker.UI.Shared;

namespace IncomeExpenditureTracker.UI.TransactionReview;

/// <summary>
/// Lean coordinator ViewModel for the Hybrid Ledger screen.
/// Composes focused child ViewModels for Zone 1 (FilterBar), Zone 3 (EditPanel),
/// Zone 4A (BulkActions), Zone 4B (StagingViewModel), and ColumnVisibility,
/// while owning pagination, DataGrid hydration, and latest-request concurrency control.
/// </summary>
public partial class TransactionReviewViewModel : ViewModelBase
{
    // =============================================================================
    // 1. DEPENDENCIES & INTERNAL STATE
    // =============================================================================

    private readonly ITransactionReviewOrchestrator _orchestrator;
    private readonly IMasterDataOrchestrator _masterDataOrchestrator;
    private readonly ILogger<TransactionReviewViewModel> _logger;

    public Task InitializationTask { get; }

    private bool _isInitialized = false;
    private bool _isDisposed = false;
    private bool _isUpdatingSelection = false;
    private bool _isBatchStaging = false;
    private bool _isNavigatingPage = false;
    private bool _isOverlayActive = false;

    private int _currentOffset = 0;
    private int _totalCount = 0;
    private long _latestRequestId = 0;
    private CancellationTokenSource? _refreshCts;

    // Tracks which parent IDs currently have their child rows inserted in _rawTransactions (O(1) expand/collapse).
    private readonly HashSet<int> _expandedParentIds = new();

    // Fast O(1) MasterData lookup dictionaries for mapping DB IDs to display names.
    // Replaced atomically on reload so background Task.Run snapshots are thread-safe.
    private Dictionary<int, string> _accountNamesById = new();
    private Dictionary<int, string> _payeeNamesById = new();
    private Dictionary<int, string> _tagNamesById = new();

    // Shared AutoCompleteBox sources passed to EditPanel and BulkActions
    public RangeObservableCollection<string> AvailablePayees { get; } = new();
    public RangeObservableCollection<string> AvailableTags { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    private bool _isBusy = false;

    public bool IsNotBusy => !IsBusy;

    // =============================================================================
    // 2. COMPOSED CHILD VIEWMODELS
    // =============================================================================

    public LedgerFilterBarViewModel FilterBar { get; }
    public TransactionEditPanelViewModel EditPanel { get; }
    public BulkActionsViewModel BulkActions { get; }
    public StagingReviewModalViewModel StagingViewModel { get; }
    public ColumnVisibilityViewModel ColumnVisibility { get; } = new();

    // =============================================================================
    // 3. ZONE 2: DATAGRID DATA SOURCE, SELECTION & PAGINATION
    // =============================================================================

    private readonly RangeObservableCollection<TransactionRowViewModel> _rawTransactions = new();

    /// <summary>Grouped collection view bound directly to the Avalonia DataGrid.</summary>
    public DataGridCollectionView TransactionsView { get; }

    [ObservableProperty] private bool _isAllSelected = false;
    [ObservableProperty] private string _pageInfo = "Showing 0 transactions";
    [ObservableProperty] private int _selectedPageSize = 50;
    [ObservableProperty] private bool _canGoPrevious = false;
    [ObservableProperty] private bool _canGoNext = false;

    public ObservableCollection<int> PageSizeOptions { get; } = new() { 50, 100, 200 };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStagedEdits))]
    private int _stagedEditsCount = 0;

    public bool HasStagedEdits => StagedEditsCount > 0;

    [ObservableProperty] private bool _isStagingModalVisible = false;

    partial void OnSelectedPageSizeChanged(int value)
    {
        if (!PageSizeOptions.Contains(value))
        {
            SelectedPageSize = 50;
            return;
        }

        if (!_isInitialized) return;

        _currentOffset = 0;
        _ = RefreshGridAsync();
    }

    partial void OnIsAllSelectedChanged(bool value)
    {
        if (_isUpdatingSelection) return;

        _isUpdatingSelection = true;
        try
        {
            int count = 0;
            foreach (var row in _rawTransactions)
            {
                if (!row.CanSelectRow) continue;
                row.IsSelected = value;
                if (value) count++;
            }
            BulkActions.UpdateSelectionCount(count);
        }
        finally
        {
            _isUpdatingSelection = false;
        }
    }

    // =============================================================================
    // 4. CONSTRUCTOR & INITIALIZATION
    // =============================================================================

    public TransactionReviewViewModel(
        ITransactionReviewOrchestrator orchestrator,
        IMasterDataOrchestrator masterDataOrchestrator,
        IApplicationBroker broker,
        ILogger<TransactionReviewViewModel>? logger = null)
        : base(broker)
    {
        _orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
        _masterDataOrchestrator = masterDataOrchestrator ?? throw new ArgumentNullException(nameof(masterDataOrchestrator));
        _logger = logger ?? NullLogger<TransactionReviewViewModel>.Instance;

        TransactionsView = new DataGridCollectionView(_rawTransactions);

        // Zone 4B: Staging Checkout Cart
        StagingViewModel = new StagingReviewModalViewModel(orchestrator, masterDataOrchestrator, broker)
        {
            CloseAction = () => IsStagingModalVisible = false,
            OnCommitCompletedAsync = HandleCommitCompletedAsync,
            OnDiscardCompletedAsync = RefreshGridAsync
        };
        StagingViewModel.StagedCorrections.CollectionChanged += OnStagedCorrectionsChanged;
        StagedEditsCount = StagingViewModel.StagedCorrections.Count;

        // Zone 1: Filter Bar
        FilterBar = new LedgerFilterBarViewModel(
            onFiltersChanged: () =>
            {
                if (!_isInitialized) return;
                _currentOffset = 0;
                _ = RefreshGridAsync();
            },
            onGroupByChanged: ApplyGroupBy,
            runOnUiThread: RunOnUIThread);

        // Zone 3: 2-Tab Slide-In Edit Panel
        EditPanel = new TransactionEditPanelViewModel(
            broker: broker,
            availablePayees: AvailablePayees,
            availableTags: AvailableTags,
            hasPendingStagedOp: StagingViewModel.HasAnyStagedOperation,
            onStageEdit: StageSingleEdit,
            onStageSplit: StageSplit,
            onStageRevertSplit: StageRevertSplit,
            onStageUnlinkTransfer: StageUnlinkTransfer);

        // Zone 4A: Bulk Actions & Transfer Linking
        BulkActions = new BulkActionsViewModel(
            broker: broker,
            availableTags: AvailableTags,
            availablePayees: AvailablePayees,
            getSelectedRows: () => _rawTransactions.Where(t => t.IsSelected).ToList(),
            hasConflictingStagedOp: StagingViewModel.HasConflictingStagedOperation,
            hasAnyStagedOp: StagingViewModel.HasAnyStagedOperation,
            onStageBulkEdit: StageBulkEdits,
            onStageLinkTransfer: StageLinkTransfer,
            onCancelSelection: ClearRowSelection);

        InitializationTask = InitializeAsync();
    }

    /// <summary>
    /// Loads taxonomy dropdowns and Global Balance concurrently, then hydrates the first page
    /// under a single continuous loading overlay with zero flicker.
    /// </summary>
    private async Task InitializeAsync()
    {
        ShowOverlay("Loading ledger...");
        FilterBar.SetSuppressNotifications(true);
        try
        {
            await Task.WhenAll(LoadMasterDataAsync(), RefreshGlobalBalanceAsync());
            _isInitialized = true;
            await RefreshGridCoreAsync(suppressOverlay: true);
        }
        finally
        {
            FilterBar.SetSuppressNotifications(false);
            HideOverlay();
        }
    }

    private async Task HandleCommitCompletedAsync(bool taxonomyCreated)
    {
        IsBusy = true;
        try
        {
            if (taxonomyCreated)
            {
                FilterBar.SetSuppressNotifications(true);
                try
                {
                    await LoadMasterDataAsync();
                }
                finally
                {
                    FilterBar.SetSuppressNotifications(false);
                }
            }

            await RefreshGlobalBalanceAsync();
            await RefreshGridCoreAsync(suppressOverlay: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadMasterDataAsync()
    {
        try
        {
            var accountsTask = _masterDataOrchestrator.GetAllAccountsAsync();
            var payeesTask = _masterDataOrchestrator.GetAllPayeesAsync();
            var tagsTask = _masterDataOrchestrator.GetAllTagsAsync();
            var batchesTask = _masterDataOrchestrator.GetAllImportBatchesAsync();
            var entitiesTask = _masterDataOrchestrator.GetAllEntitiesAsync();

            await Task.WhenAll(accountsTask, payeesTask, tagsTask, batchesTask, entitiesTask);

            var accounts = accountsTask.Result;
            var entityNamesById = entitiesTask.Result
                .GroupBy(e => e.Id)
                .ToDictionary(g => g.Key, g => g.First().Name);

            var nextAccountNames = accounts
                .GroupBy(a => a.Id)
                .ToDictionary(g => g.Key, g => FormatAccountDisplay(g.First(), entityNamesById));

            var payees = payeesTask.Result.OrderBy(p => p.Name).ToList();
            var nextPayeeNames = payees
                .GroupBy(p => p.Id)
                .ToDictionary(g => g.Key, g => g.First().Name);

            var tags = tagsTask.Result.OrderBy(t => t.Name).ToList();
            var nextTagNames = tags
                .GroupBy(t => t.Id)
                .ToDictionary(g => g.Key, g => g.First().Name);

            var batches = batchesTask.Result
                .OrderByDescending(b => b.Id)
                .Select(b => (b.Id, $"Batch #{b.Id} - {b.FileName}"))
                .ToList();

            // Atomic reference swaps for thread-safe snapshots during Task.Run projection.
            _accountNamesById = nextAccountNames;
            _payeeNamesById = nextPayeeNames;
            _tagNamesById = nextTagNames;

            RunOnUIThread(() =>
            {
                if (_isDisposed) return;

                FilterBar.AccountFilter.SetOptions(accounts.Select(a => (a.Id, nextAccountNames[a.Id])));
                AvailablePayees.ReplaceAll(payees.Select(p => p.Name));
                FilterBar.PayeeFilter.SetOptions(payees.Select(p => (p.Id, p.Name)));
                AvailableTags.ReplaceAll(tags.Select(t => t.Name));
                FilterBar.TagFilter.SetOptions(tags.Select(t => (t.Id, t.Name)));
                FilterBar.BatchFilter.SetOptions(batches);
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load filter & taxonomy master data.");
            Broker.Send(new ToastNotificationMessage("Failed to load filter & taxonomy data.", NotificationType.Error));
        }
    }

    private async Task RefreshGlobalBalanceAsync(CancellationToken ct = default)
    {
        try
        {
            var balance = await _orchestrator.GetTotalGlobalBalanceAsync(ct);
            RunOnUIThread(() =>
            {
                if (!_isDisposed)
                    FilterBar.TotalGlobalBalance = balance;
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to refresh total global balance.");
        }
    }

    // =============================================================================
    // 5. COMMANDS: GRID REFRESH, SELECTION, PAGINATION & BATCH REVERT
    // =============================================================================

    [RelayCommand]
    private Task RefreshGridAsync() => RefreshGridCoreAsync(suppressOverlay: false);

    private async Task<bool> RefreshGridCoreAsync(bool suppressOverlay = false)
    {
        if (_isDisposed) return false;

        // Latest-request ownership: only the newest request can apply grid results or hide the overlay.
        long requestId = Interlocked.Increment(ref _latestRequestId);

        // Safe CTS handoff: cancel previous request without disposing it while it may still be in-flight.
        var cts = new CancellationTokenSource();
        var previousCts = Interlocked.Exchange(ref _refreshCts, cts);
        try { previousCts?.Cancel(); } catch (ObjectDisposedException) { }
        var ct = cts.Token;

        if (!suppressOverlay)
            ShowOverlay("Refreshing transactions...");

        try
        {
            var filters = FilterBar.BuildFilterArgs(SelectedPageSize, _currentOffset);
            var selectedAccountIds = FilterBar.AccountFilter.SelectedIds;

            // Single orchestrator call: Stage 1 (page + filtered balance) & Stage 2 (unified Split + Transfer children).
            var page = await _orchestrator.GetHydratedPageAsync(filters, selectedAccountIds, ct);
            if (ct.IsCancellationRequested || requestId != Volatile.Read(ref _latestRequestId))
                return false;

            // Capture immutable snapshots so off-thread ViewModel construction never races UI state.
            var accountNamesSnapshot = _accountNamesById;
            var payeeNamesSnapshot = _payeeNamesById;
            var tagNamesSnapshot = _tagNamesById;
            var stagedIdsSnapshot = StagingViewModel.GetAffectedTransactionIdsSnapshot();
            var stagedEditsSnapshot = StagingViewModel.GetStagedEditsSnapshot();

            bool autoExpandSplits = FilterBar.HasChildLevelFilters;
            bool autoExpandTransfers = FilterBar.SelectedTypeFilter == "Transfers" ||
                                       FilterBar.HasChildLevelFilters ||
                                       FilterBar.HasFilteredAccounts;

            // Off-thread ViewModel projection: keeps Avalonia UI thread free of mapping/allocation work.
            var projection = await Task.Run(() =>
                BuildDisplayRows(
                    page.Items,
                    accountNamesSnapshot,
                    payeeNamesSnapshot,
                    tagNamesSnapshot,
                    stagedIdsSnapshot,
                    stagedEditsSnapshot,
                    autoExpandSplits,
                    autoExpandTransfers,
                    ct), ct);

            if (ct.IsCancellationRequested || requestId != Volatile.Read(ref _latestRequestId))
                return false;

            RunOnUIThread(() =>
            {
                if (_isDisposed || requestId != Volatile.Read(ref _latestRequestId))
                    return;

                _totalCount = page.TotalCount;
                FilterBar.FilteredAccountBalance = page.FilteredAccountBalance;
                FilterBar.NotifySelectionStates();

                UnsubscribeAllRows();
                _expandedParentIds.Clear();

                foreach (var row in projection.AllSubscribedRows)
                    row.PropertyChanged += OnTransactionRowPropertyChanged;

                foreach (var expandedId in projection.ExpandedParentIds)
                    _expandedParentIds.Add(expandedId);

                _isUpdatingSelection = true;
                try
                {
                    IsAllSelected = false;
                    BulkActions.UpdateSelectionCount(0);
                }
                finally
                {
                    _isUpdatingSelection = false;
                }

                // Single batched UI swap (one Reset notification instead of 50-200+ Add events).
                using (TransactionsView.DeferRefresh())
                {
                    _rawTransactions.ReplaceAll(projection.VisibleRows);
                }

                UpdatePaginationState(page.Items.Count);
            });

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load hydrated transaction page (offset={Offset}, size={PageSize}).", _currentOffset, SelectedPageSize);
            if (!ct.IsCancellationRequested && requestId == Volatile.Read(ref _latestRequestId))
            {
                Broker.Send(new ToastNotificationMessage("Failed to load transactions.", NotificationType.Error));
            }
            return false;
        }
        finally
        {
            Interlocked.CompareExchange(ref _refreshCts, null, cts);
            cts.Dispose();

            // Only the latest request owns hiding the overlay.
            if (!suppressOverlay && requestId == Volatile.Read(ref _latestRequestId))
                HideOverlay();
        }
    }

    private sealed record RowProjectionResult(
        List<TransactionRowViewModel> VisibleRows,
        List<TransactionRowViewModel> AllSubscribedRows,
        List<int> ExpandedParentIds);

    private static RowProjectionResult BuildDisplayRows(
        IReadOnlyList<HydratedTransactionNodeDto> nodes,
        Dictionary<int, string> accountNames,
        Dictionary<int, string> payeeNames,
        Dictionary<int, string> tagNames,
        HashSet<int> stagedIds,
        Dictionary<int, TransactionCorrectionRowViewModel> stagedEditsById,
        bool autoExpandSplits,
        bool autoExpandTransfers,
        CancellationToken ct)
    {
        var visibleRows = new List<TransactionRowViewModel>(nodes.Count * 2);
        var allSubscribed = new List<TransactionRowViewModel>(nodes.Count * 2);
        var expandedParentIds = new List<int>();

        foreach (var node in nodes)
        {
            ct.ThrowIfCancellationRequested();

            var rootEntity = node.Root;
            var rootAccountName = ResolveAccountName(rootEntity.AccountId, accountNames);
            var row = MapToRowViewModel(
                rootEntity,
                rootAccountName,
                payeeNames,
                tagNames,
                stagedIds,
                stagedEditsById,
                isTransferLeg: false);

            if (node.Children.Count > 0)
            {
                bool isTransferParent = row.IsTransferParent;

                for (int i = 0; i < node.Children.Count; i++)
                {
                    var childEntity = node.Children[i];
                    var childAccountName = ResolveAccountName(childEntity.AccountId, accountNames);

                    var childRow = MapToRowViewModel(
                        childEntity,
                        childAccountName,
                        payeeNames,
                        tagNames,
                        stagedIds,
                        stagedEditsById,
                        isTransferLeg: isTransferParent);

                    childRow.IsChildRow = true;
                    childRow.IsLastChildRow = (i == node.Children.Count - 1);
                    childRow.InheritGroupingFrom(row);

                    row.ChildRows.Add(childRow);
                    allSubscribed.Add(childRow);
                }

                row.NotifyChildrenChanged();

                // Show draft stripe on collapsed TransferParent if either the parent or any leg is staged.
                if (isTransferParent && !row.IsStaged)
                    row.IsStaged = row.ChildRows.Any(c => c.IsStaged);

                row.IsExpanded = (isTransferParent ? autoExpandTransfers : autoExpandSplits) && row.HasChildren;
            }

            allSubscribed.Add(row);
            visibleRows.Add(row);

            if (row.IsExpanded)
            {
                expandedParentIds.Add(row.Id);
                foreach (var childRow in row.ChildRows)
                    visibleRows.Add(childRow);
            }
        }

        return new RowProjectionResult(visibleRows, allSubscribed, expandedParentIds);
    }

    private static string ResolveAccountName(int? accountId, Dictionary<int, string> accountNames)
    {
        if (!accountId.HasValue) return string.Empty;
        return accountNames.TryGetValue(accountId.Value, out var name) ? name : $"Account {accountId.Value}";
    }

    [RelayCommand]
    private void SelectTransaction(TransactionRowViewModel? transaction)
    {
        EditPanel.OpenForTransaction(transaction);
    }

    [RelayCommand]
    private void ReviewPendingEdits()
    {
        if (StagedEditsCount == 0) return;
        IsStagingModalVisible = true;
    }

    [RelayCommand]
    private async Task PreviousPageAsync()
    {
        if (IsBusy || _isNavigatingPage || !CanGoPrevious) return;

        _isNavigatingPage = true;
        int previousOffset = _currentOffset;
        try
        {
            _currentOffset = Math.Max(0, _currentOffset - SelectedPageSize);
            bool loaded = await RefreshGridCoreAsync(suppressOverlay: false);
            if (!loaded)
                _currentOffset = previousOffset;
        }
        finally
        {
            _isNavigatingPage = false;
        }
    }

    [RelayCommand]
    private async Task NextPageAsync()
    {
        if (IsBusy || _isNavigatingPage || !CanGoNext) return;

        _isNavigatingPage = true;
        int previousOffset = _currentOffset;
        try
        {
            _currentOffset += SelectedPageSize;
            bool loaded = await RefreshGridCoreAsync(suppressOverlay: false);
            if (!loaded)
                _currentOffset = previousOffset;
        }
        finally
        {
            _isNavigatingPage = false;
        }
    }

    [RelayCommand]
    private async Task RevertBatchAsync()
    {
        if (IsBusy) return;

        if (HasStagedEdits)
        {
            Broker.Send(new ToastNotificationMessage(
                "Commit or discard pending staged changes before reverting an import batch.",
                NotificationType.Warning));
            return;
        }

        IsBusy = true;
        try
        {
            var selectedBatchIds = FilterBar.BatchFilter.SelectedIds;
            if (selectedBatchIds.Count != 1)
            {
                Broker.Send(new ToastNotificationMessage("Select exactly one import batch to revert.", NotificationType.Warning));
                return;
            }

            await _orchestrator.RevertImportBatchAsync(selectedBatchIds[0]);

            FilterBar.SetSuppressNotifications(true);
            try
            {
                FilterBar.BatchFilter.ClearSilently();
                await LoadMasterDataAsync();
            }
            finally
            {
                FilterBar.SetSuppressNotifications(false);
                FilterBar.NotifySelectionStates();
            }

            await RefreshGlobalBalanceAsync();
            _currentOffset = 0;
            await RefreshGridAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    // =============================================================================
    // 6. STAGING CALLBACKS (INVOKED BY EDIT PANEL & BULK ACTIONS)
    // =============================================================================

    private void StageSingleEdit(TransactionRowViewModel row, decimal originalDebit, decimal originalCredit)
    {
        StageOrUpdateCorrection(row, originalDebit, originalCredit);
        row.IsStaged = true;
        Broker.Send(new ToastNotificationMessage("Changes staged. Click 'Review Edits' to commit.", NotificationType.Success));
    }

    private void StageBulkEdits(IReadOnlyList<TransactionRowViewModel> rows, string? newTag, string? newPayee)
    {
        _isBatchStaging = true;
        try
        {
            StagingViewModel.ExecuteBatch(() =>
            {
                foreach (var row in rows)
                {
                    if (newTag != null && !row.IsTransfer)
                    {
                        row.TagName = newTag;
                        row.ReviewStatus &= ~ReviewFlags.MissingTag;
                    }

                    if (newPayee != null)
                    {
                        row.PayeeName = newPayee;
                        row.ReviewStatus &= ~ReviewFlags.MissingPayee;
                    }

                    StageOrUpdateCorrection(row, row.Debit, row.Credit);
                    row.IsStaged = true;
                }
            });
        }
        finally
        {
            _isBatchStaging = false;
            SyncStagedRowIndicators();
        }
    }

    private void StageSplit(TransactionRowViewModel parentRow, List<StagedSplitChildPreview> splitPreviews)
    {
        _isBatchStaging = true;
        try
        {
            StagingViewModel.ExecuteBatch(() =>
            {
                StagingViewModel.RemoveOperationsForIds(parentRow.Id);

                StagingViewModel.StagedCorrections.Add(new TransactionCorrectionRowViewModel
                {
                    TransactionId = parentRow.Id,
                    Date = parentRow.Date,
                    OriginalMerchant = parentRow.SanitizedSource,
                    Source = parentRow.SanitizedSource,
                    RawDescription = parentRow.RawDescription,
                    NewPayee = parentRow.PayeeName,
                    NewTag = $"Split ({splitPreviews.Count} lines)",
                    OriginalDebit = parentRow.Debit,
                    CorrectedDebit = parentRow.Debit,
                    OriginalCredit = parentRow.Credit,
                    CorrectedCredit = parentRow.Credit,
                    OperationType = StagedOperationType.Split,
                    ActionSummary = $"Split into {splitPreviews.Count} lines",
                    SplitPreviewLines = splitPreviews
                });
            });
        }
        finally
        {
            _isBatchStaging = false;
            SyncStagedRowIndicators();
        }

        Broker.Send(new ToastNotificationMessage(
            $"Split into {splitPreviews.Count} lines staged. Click 'Review Edits' to commit.",
            NotificationType.Success));
    }

    private void StageRevertSplit(TransactionRowViewModel selectedRow)
    {
        int targetParentId = selectedRow.ParentTransactionId ?? selectedRow.Id;
        var parentRow = _rawTransactions.FirstOrDefault(r => r.Id == targetParentId) ?? selectedRow;

        var familyIds = parentRow.ChildRows
            .Select(c => c.Id)
            .Append(targetParentId)
            .Distinct()
            .ToArray();

        _isBatchStaging = true;
        try
        {
            StagingViewModel.ExecuteBatch(() =>
            {
                StagingViewModel.RemoveOperationsForIds(familyIds);

                StagingViewModel.StagedCorrections.Add(new TransactionCorrectionRowViewModel
                {
                    TransactionId = targetParentId,
                    Date = parentRow.Date,
                    OriginalMerchant = parentRow.SanitizedSource,
                    NewPayee = parentRow.PayeeName,
                    NewTag = parentRow.TagName,
                    OriginalDebit = parentRow.Debit,
                    CorrectedDebit = parentRow.Debit,
                    OriginalCredit = parentRow.Credit,
                    CorrectedCredit = parentRow.Credit,
                    OperationType = StagedOperationType.RevertSplit,
                    ActionSummary = "Revert Split",
                    AffectedTransactionIds = familyIds.ToList()
                });
            });
        }
        finally
        {
            _isBatchStaging = false;
            SyncStagedRowIndicators();
        }

        Broker.Send(new ToastNotificationMessage("Split revert staged. Click 'Review Edits' to commit.", NotificationType.Success));
    }

    private void StageLinkTransfer(
        TransactionRowViewModel debitTx,
        TransactionRowViewModel creditTx,
        string tagName,
        string? memo)
    {
        var effectiveTag = string.IsNullOrWhiteSpace(tagName) ? "Transfer" : tagName.Trim();

        var legPreviews = new List<StagedSplitChildPreview>
        {
            new StagedSplitChildPreview
            {
                LineNumber = 1,
                LabelOverride = "↳ Debit Leg",
                DescriptionDisplay = $"{debitTx.AccountName} — {debitTx.SanitizedSource}",
                PayeeDisplay = debitTx.PayeeName ?? "—",
                TagDisplay = effectiveTag,
                Debit = debitTx.Debit,
                Credit = 0m
            },
            new StagedSplitChildPreview
            {
                LineNumber = 2,
                LabelOverride = "↳ Credit Leg",
                DescriptionDisplay = $"{creditTx.AccountName} — {creditTx.SanitizedSource}",
                PayeeDisplay = creditTx.PayeeName ?? "—",
                TagDisplay = effectiveTag,
                Debit = 0m,
                Credit = creditTx.Credit
            }
        };

        _isBatchStaging = true;
        try
        {
            StagingViewModel.ExecuteBatch(() =>
            {
                StagingViewModel.RemoveOperationsForIds(debitTx.Id, creditTx.Id);

                StagingViewModel.StagedCorrections.Add(new TransactionCorrectionRowViewModel
                {
                    TransactionId = debitTx.Id,
                    Date = debitTx.Date,
                    OriginalMerchant = $"{debitTx.AccountName} → {creditTx.AccountName}",
                    NewPayee = null,
                    NewTag = effectiveTag,
                    NewMemo = memo,
                    OriginalDebit = debitTx.Debit,
                    CorrectedDebit = debitTx.Debit,
                    OriginalCredit = creditTx.Credit,
                    CorrectedCredit = creditTx.Credit,
                    OperationType = StagedOperationType.LinkTransfer,
                    ActionSummary = "Link Transfer (2 legs)",
                    LinkedCreditTransactionId = creditTx.Id,
                    AffectedTransactionIds = new List<int> { debitTx.Id, creditTx.Id },
                    SplitPreviewLines = legPreviews
                });
            });
        }
        finally
        {
            _isBatchStaging = false;
            SyncStagedRowIndicators();
        }
    }

    private void StageUnlinkTransfer(TransactionRowViewModel transferRow)
    {
        // Option B: works whether the user clicked Unlink on the TransferParent OR on any child leg.
        int targetParentId = transferRow.IsTransferParent
            ? transferRow.Id
            : (transferRow.ParentTransactionId ?? transferRow.Id);

        var parentRow = _rawTransactions.FirstOrDefault(r => r.Id == targetParentId) ?? transferRow;

        var familyIds = parentRow.ChildRows
            .Select(c => c.Id)
            .Append(targetParentId)
            .Distinct()
            .ToArray();

        _isBatchStaging = true;
        try
        {
            StagingViewModel.ExecuteBatch(() =>
            {
                StagingViewModel.RemoveOperationsForIds(familyIds);

                StagingViewModel.StagedCorrections.Add(new TransactionCorrectionRowViewModel
                {
                    TransactionId = targetParentId,
                    Date = parentRow.Date,
                    OriginalMerchant = parentRow.SanitizedSource,
                    NewPayee = parentRow.PayeeName,
                    NewTag = parentRow.TagName,
                    OriginalDebit = parentRow.Debit,
                    CorrectedDebit = parentRow.Debit,
                    OriginalCredit = parentRow.Credit,
                    CorrectedCredit = parentRow.Credit,
                    OperationType = StagedOperationType.UnlinkTransfer,
                    ActionSummary = parentRow.ChildRows.Count > 0
                        ? $"Unlink Transfer ({parentRow.ChildRows.Count} legs)"
                        : "Unlink Transfer",
                    AffectedTransactionIds = familyIds.ToList()
                });
            });
        }
        finally
        {
            _isBatchStaging = false;
            SyncStagedRowIndicators();
        }

        Broker.Send(new ToastNotificationMessage("Transfer unlink staged. Click 'Review Edits' to commit.", NotificationType.Success));
    }

    // =============================================================================
    // 7. INTERNAL HELPERS & CLEANUP
    // =============================================================================

    private static TransactionRowViewModel MapToRowViewModel(
        Transaction txn,
        string accountName,
        Dictionary<int, string> payeeNamesById,
        Dictionary<int, string> tagNamesById,
        HashSet<int> stagedIds,
        Dictionary<int, TransactionCorrectionRowViewModel> stagedEditsById,
        bool isTransferLeg)
    {
        string? payeeName = txn.PayeeId.HasValue
            ? (payeeNamesById.TryGetValue(txn.PayeeId.Value, out var pName) ? pName : $"Payee {txn.PayeeId.Value}")
            : null;

        string? tagName = txn.TagId.HasValue
            ? (tagNamesById.TryGetValue(txn.TagId.Value, out var tName) ? tName : $"Tag {txn.TagId.Value}")
            : null;

        var row = TransactionRowViewModel.FromEntity(txn, accountName, payeeName, tagName, isTransferLeg);

        if (stagedEditsById.TryGetValue(row.Id, out var stagedEdit))
        {
            row.Date = stagedEdit.Date;
            row.Debit = stagedEdit.CorrectedDebit;
            row.Credit = stagedEdit.CorrectedCredit;
            row.PayeeName = stagedEdit.NewPayee;
            row.TagName = stagedEdit.NewTag;
            row.Memo = stagedEdit.NewMemo;
            row.ReviewStatus = stagedEdit.ReviewStatus;
        }

        row.IsStaged = stagedIds.Contains(row.Id);
        return row;
    }

    private void StageOrUpdateCorrection(TransactionRowViewModel row, decimal originalDebit, decimal originalCredit)
    {
        if (StagingViewModel.TryGetStagedEdit(row.Id, out var existing) && existing != null)
        {
            existing.Date = row.Date;
            existing.NewPayee = row.PayeeName;
            existing.NewTag = row.TagName;
            existing.NewMemo = row.Memo;
            existing.CorrectedDebit = row.Debit;
            existing.CorrectedCredit = row.Credit;
            existing.ReviewStatus = row.ReviewStatus;
            return;
        }

        StagingViewModel.RemoveOperationsForIds(row.Id);
        StagingViewModel.StagedCorrections.Add(new TransactionCorrectionRowViewModel
        {
            TransactionId = row.Id,
            Date = row.Date,
            OriginalMerchant = row.SanitizedSource,
            NewPayee = row.PayeeName,
            NewTag = row.TagName,
            NewMemo = row.Memo,
            OriginalDebit = originalDebit,
            CorrectedDebit = row.Debit,
            OriginalCredit = originalCredit,
            CorrectedCredit = row.Credit,
            Source = row.SanitizedSource,
            RawDescription = row.RawDescription,
            ReviewStatus = row.ReviewStatus,
            IsSplitChild = row.IsSplitChild,
            OperationType = StagedOperationType.Edit,
            ActionSummary = row.IsSplitChild ? "Edit Split Line" : "Edit"
        });
    }

    private void OnStagedCorrectionsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_isBatchStaging) return;
        SyncStagedRowIndicators();
    }

    private void SyncStagedRowIndicators()
    {
        StagedEditsCount = StagingViewModel.StagedCorrections.Count;

        foreach (var row in _rawTransactions)
        {
            if (row.IsTransferParent)
            {
                foreach (var child in row.ChildRows)
                    child.IsStaged = StagingViewModel.HasAnyStagedOperation(child.Id);

                row.IsStaged = StagingViewModel.HasAnyStagedOperation(row.Id) ||
                               row.ChildRows.Any(c => c.IsStaged);
            }
            else
            {
                row.IsStaged = StagingViewModel.HasAnyStagedOperation(row.Id);
                foreach (var child in row.ChildRows)
                    child.IsStaged = StagingViewModel.HasAnyStagedOperation(child.Id);
            }
        }

        EditPanel.NotifyStagedStateChanged();
    }

    private void ClearRowSelection()
    {
        _isUpdatingSelection = true;
        try
        {
            foreach (var row in _rawTransactions)
                row.IsSelected = false;

            IsAllSelected = false;
            BulkActions.UpdateSelectionCount(0);
        }
        finally
        {
            _isUpdatingSelection = false;
        }
    }

    private void OnTransactionRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is TransactionRowViewModel parentRow &&
            e.PropertyName == nameof(TransactionRowViewModel.IsExpanded))
        {
            SyncChildRowsInGrid(parentRow);
            return;
        }

        if (_isUpdatingSelection || e.PropertyName != nameof(TransactionRowViewModel.IsSelected))
            return;

        _isUpdatingSelection = true;
        try
        {
            int selectableCount = 0;
            int selectedCount = 0;

            foreach (var row in _rawTransactions)
            {
                if (!row.CanSelectRow) continue;
                selectableCount++;
                if (row.IsSelected) selectedCount++;
            }

            BulkActions.UpdateSelectionCount(selectedCount);
            IsAllSelected = selectableCount > 0 && selectedCount == selectableCount;
        }
        finally
        {
            _isUpdatingSelection = false;
        }
    }

    /// <summary>
    /// Inserts or removes a parent's child rows in a single batch notification,
    /// using _expandedParentIds to avoid O(N * M) Contains scans.
    /// </summary>
    private void SyncChildRowsInGrid(TransactionRowViewModel parentRow)
    {
        if (parentRow.ChildRows.Count == 0) return;

        if (parentRow.IsExpanded)
        {
            if (!_expandedParentIds.Add(parentRow.Id)) return;

            int parentIndex = _rawTransactions.IndexOf(parentRow);
            if (parentIndex < 0)
            {
                _expandedParentIds.Remove(parentRow.Id);
                return;
            }

            using (TransactionsView.DeferRefresh())
            {
                _rawTransactions.InsertRange(parentIndex + 1, parentRow.ChildRows);
            }
        }
        else
        {
            if (!_expandedParentIds.Remove(parentRow.Id)) return;

            using (TransactionsView.DeferRefresh())
            {
                _rawTransactions.RemoveRange(parentRow.ChildRows);
            }
        }
    }

    private void ApplyGroupBy(string groupBy)
    {
        using (TransactionsView.DeferRefresh())
        {
            TransactionsView.GroupDescriptions.Clear();

            // Uses EffectiveGroup* keys so expanded Split/Transfer children stay under their parent's group.
            if (groupBy == "Date")
                TransactionsView.GroupDescriptions.Add(new DataGridPathGroupDescription(nameof(TransactionRowViewModel.EffectiveGroupDate)));
            else if (groupBy == "Payee")
                TransactionsView.GroupDescriptions.Add(new DataGridPathGroupDescription(nameof(TransactionRowViewModel.EffectiveGroupPayee)));
            else if (groupBy == "Account")
                TransactionsView.GroupDescriptions.Add(new DataGridPathGroupDescription(nameof(TransactionRowViewModel.EffectiveGroupAccount)));
        }
    }

    private void UpdatePaginationState(int loadedCount)
    {
        if (_totalCount == 0)
        {
            PageInfo = "Showing 0 transactions";
        }
        else
        {
            int start = _currentOffset + 1;
            int end = Math.Min(_currentOffset + loadedCount, _totalCount);
            PageInfo = $"Showing {start}-{end} of {_totalCount:N0} transactions";
        }

        CanGoPrevious = _currentOffset > 0;
        CanGoNext = (_currentOffset + SelectedPageSize) < _totalCount;
    }

    private void ShowOverlay(string message = "Loading...")
    {
        _isOverlayActive = true;
        Broker.Send(new ShowLoadingOverlayMessage(message));
    }

    private void HideOverlay()
    {
        if (_isOverlayActive)
        {
            _isOverlayActive = false;
            Broker.Send(new HideLoadingOverlayMessage());
        }
    }

    private void UnsubscribeAllRows()
    {
        var visited = new HashSet<TransactionRowViewModel>();
        foreach (var row in _rawTransactions)
        {
            if (visited.Add(row))
                row.PropertyChanged -= OnTransactionRowPropertyChanged;

            foreach (var child in row.ChildRows)
            {
                if (visited.Add(child))
                    child.PropertyChanged -= OnTransactionRowPropertyChanged;
            }
        }
    }

    private static string FormatAccountDisplay(Account acc, Dictionary<int, string> entityNamesById)
    {
        var institution = !string.IsNullOrWhiteSpace(acc.EntityName)
            ? acc.EntityName.Trim()
            : (acc.EntityId.HasValue && entityNamesById.TryGetValue(acc.EntityId.Value, out var entityName)
                ? entityName
                : "Account");

        var rawNumber = !string.IsNullOrWhiteSpace(acc.CardNumber)
            ? acc.CardNumber.Trim()
            : acc.AccountNumber?.Trim();

        var masked = !string.IsNullOrWhiteSpace(rawNumber)
            ? (rawNumber.Length > 4 ? $"•••• {rawNumber[^4..]}" : rawNumber)
            : string.Empty;

        if (!string.IsNullOrWhiteSpace(acc.AccountType) && !string.IsNullOrWhiteSpace(masked))
            return $"{institution} ({acc.AccountType}) {masked}";
        if (!string.IsNullOrWhiteSpace(masked))
            return $"{institution} {masked}";
        if (!string.IsNullOrWhiteSpace(acc.AccountType))
            return $"{institution} ({acc.AccountType})";

        return institution;
    }

    public override void Dispose()
    {
        _isDisposed = true;

        var previous = Interlocked.Exchange(ref _refreshCts, null);
        try { previous?.Cancel(); } catch (ObjectDisposedException) { }

        HideOverlay();

        StagingViewModel.StagedCorrections.CollectionChanged -= OnStagedCorrectionsChanged;
        UnsubscribeAllRows();

        FilterBar.Dispose();
        EditPanel.Dispose();
        BulkActions.Dispose();
        StagingViewModel.Dispose();
        ColumnVisibility.Dispose();

        base.Dispose();
        GC.SuppressFinalize(this);
    }
}