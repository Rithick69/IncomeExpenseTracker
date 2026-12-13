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
using IncomeExpenditureTracker.Models;
using IncomeExpenditureTracker.Services.Messaging;
using IncomeExpenditureTracker.Services.Orchestration;
using IncomeExpenditureTracker.UI.Shared;

namespace IncomeExpenditureTracker.UI.TransactionReview;

/// <summary>
/// Lean coordinator ViewModel for the Hybrid Ledger screen.
/// Composes focused child ViewModels for Zone 1 (FilterBar), Zone 3 (EditPanel),
/// Zone 4A (BulkActions), Zone 4B (StagingViewModel), and ColumnVisibility,
/// while owning pagination, DataGrid hydration, and loading/concurrency locks.
/// </summary>
public partial class TransactionReviewViewModel : ViewModelBase
{
    // =============================================================================
    // 1. DEPENDENCIES & INTERNAL STATE
    // =============================================================================

    private readonly ITransactionReviewOrchestrator _orchestrator;
    private readonly IMasterDataOrchestrator _masterDataOrchestrator;

    private bool _isUpdatingSelection = false;
    private bool _isBatchStaging = false;
    private int _currentOffset = 0;
    private int _totalCount = 0;
    private int _loadingOverlayCount = 0;
    private CancellationTokenSource? _refreshCts;

    // Fast O(1) MasterData lookup dictionaries for mapping DB IDs to display names
    private Dictionary<int, string> _accountNamesById = new();
    private Dictionary<int, string> _payeeNamesById = new();
    private Dictionary<int, string> _tagNamesById = new();

    // Shared AutoCompleteBox sources passed to EditPanel and BulkActions
    public ObservableCollection<string> AvailablePayees { get; } = new();
    public ObservableCollection<string> AvailableTags { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    private bool _isBusy = false;

    public bool IsNotBusy => !IsBusy;

    // =============================================================================
    // 2. COMPOSED CHILD VIEWMODELS
    // =============================================================================

    /// <summary>Zone 1: Collapsible search, date range, multi-select filters, sort, group, and balance pills.</summary>
    public LedgerFilterBarViewModel FilterBar { get; }

    /// <summary>Zone 3: Slide-in 2-tab (Details | Split) edit panel with hard mutual-exclusion gates.</summary>
    public TransactionEditPanelViewModel EditPanel { get; }

    /// <summary>Zone 4A: Floating Bulk Actions modal and Transfer Linking with conflict filtering.</summary>
    public BulkActionsViewModel BulkActions { get; }

    /// <summary>Zone 4B: Full-screen atomic Checkout Cart modal.</summary>
    public StagingReviewModalViewModel StagingViewModel { get; }

    /// <summary>Zone 2: Persisted column visibility and display order.</summary>
    public ColumnVisibilityViewModel ColumnVisibility { get; } = new();

    // =============================================================================
    // 3. ZONE 2: DATAGRID DATA SOURCE, SELECTION & PAGINATION
    // =============================================================================

    private readonly ObservableCollection<TransactionRowViewModel> _rawTransactions = new();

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
                if (row.CanSelectRow) continue;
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
        IApplicationBroker broker)
        : base(broker)
    {
        _orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
        _masterDataOrchestrator = masterDataOrchestrator ?? throw new ArgumentNullException(nameof(masterDataOrchestrator));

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

        // Zone 1: Filter Bar (routes debounced search callbacks through ViewModelBase.RunOnUIThread)
        FilterBar = new LedgerFilterBarViewModel(
            onFiltersChanged: () =>
            {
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

        _ = InitializeAsync();
    }

    /// <summary>
    /// Loads taxonomy dropdowns, initial Global Balance, and the first ledger page on screen open.
    /// </summary>
    private async Task InitializeAsync()
    {
        ShowLoadingOverlay("Loading ledger...");
        FilterBar.SetSuppressNotifications(true);
        try
        {
            await LoadMasterDataAsync();
            await RefreshGlobalBalanceAsync();
        }
        finally
        {
            FilterBar.SetSuppressNotifications(false);
            HideLoadingOverlay();
        }

        await RefreshGridAsync();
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

            // 1. Entities & Accounts ("Institution (Type) •••• 1234")
            var accounts = accountsTask.Result;
            var entityNamesById = entitiesTask.Result.ToDictionary(e => e.Id, e => e.Name);

            _accountNamesById = accounts.ToDictionary(
                a => a.Id,
                a => FormatAccountDisplay(a, entityNamesById));

            FilterBar.AccountFilter.SetOptions(accounts.Select(a => (a.Id, _accountNamesById[a.Id])));

            // 2. Payees
            var payees = payeesTask.Result.OrderBy(p => p.Name).ToList();
            _payeeNamesById = payees.ToDictionary(p => p.Id, p => p.Name);

            AvailablePayees.Clear();
            foreach (var payee in payees) AvailablePayees.Add(payee.Name);
            FilterBar.PayeeFilter.SetOptions(payees.Select(p => (p.Id, p.Name)));

            // 3. Tags
            var tags = tagsTask.Result.OrderBy(t => t.Name).ToList();
            _tagNamesById = tags.ToDictionary(t => t.Id, t => t.Name);

            AvailableTags.Clear();
            foreach (var tag in tags) AvailableTags.Add(tag.Name);
            FilterBar.TagFilter.SetOptions(tags.Select(t => (t.Id, t.Name)));

            // 4. Import Batches
            var batches = batchesTask.Result;
            FilterBar.BatchFilter.SetOptions(
                batches.OrderByDescending(b => b.Id)
                       .Select(b => (b.Id, $"Batch #{b.Id} - {b.FileName}")));
        }
        catch (Exception)
        {
            Broker.Send(new ToastNotificationMessage("Failed to load filter & taxonomy data.", NotificationType.Error));
        }
    }

    private async Task RefreshGlobalBalanceAsync(CancellationToken ct = default)
    {
        try
        {
            FilterBar.TotalGlobalBalance = await _orchestrator.GetTotalGlobalBalanceAsync(ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            // Orchestrator already broadcasted CrudErrorMessage
        }
    }

    // =============================================================================
    // 5. COMMANDS: GRID REFRESH, SELECTION, PAGINATION & BATCH REVERT
    // =============================================================================

    [RelayCommand]
    private Task RefreshGridAsync()
    => RefreshGridCoreAsync(suppressOverlay: false);

    private async Task RefreshGridCoreAsync(bool suppressOverlay = false)
    {
        // Latest-wins cancellation: abort any older in-flight query when filters/search change rapidly.
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        _refreshCts = new CancellationTokenSource();
        var ct = _refreshCts.Token;

        if (!suppressOverlay)
            ShowLoadingOverlay("Refreshing transactions...");
        try
        {
            var filters = FilterBar.BuildFilterArgs(SelectedPageSize, _currentOffset);
            var selectedAccountIds = FilterBar.AccountFilter.SelectedIds;

            // Fetch grid page and conditional Selected Accounts balance concurrently.
            // TotalGlobalBalance is NOT re-queried here because it only changes on commit or batch revert.
            var gridTask = _orchestrator.GetTransactionsAsync(filters, ct);
            var filteredBalanceTask = selectedAccountIds.Count > 0
                ? _orchestrator.GetAccountsBalanceSumAsync(selectedAccountIds, ct)
                : Task.FromResult(0m);

            await Task.WhenAll(gridTask, filteredBalanceTask);
            if (ct.IsCancellationRequested) return;

            var result = gridTask.Result;
            var items = result.Items.ToList();

            // Hydrate split children for all Split Parents on this page in one batched SQL query.
            var itemsById = items.ToDictionary(t => t.Id);

            // 1. Collect IDs for batched hydration: Split Parents AND Transfer counterparts not on this page.
            var splitParentIds = items
                .Where(t => t.ReviewStatus.HasFlag(ReviewFlags.IsSplitParent))
                .Select(t => t.Id)
                .ToList();

            var missingTransferIds = items
                .Where(t => t.LinkedTransactionId.HasValue && !itemsById.ContainsKey(t.LinkedTransactionId.Value))
                .Select(t => t.LinkedTransactionId!.Value)
                .Distinct()
                .ToList();

            // Fetch split children and missing transfer counterparts concurrently.
            var splitChildrenTask = splitParentIds.Count > 0
                ? _orchestrator.GetSplitChildrenByParentIdsAsync(splitParentIds, ct)
                : Task.FromResult<IReadOnlyList<Transaction>>(Array.Empty<Transaction>());

            var transferCounterpartsTask = missingTransferIds.Count > 0
                ? _orchestrator.GetTransactionsByIdsAsync(missingTransferIds, ct)
                : Task.FromResult<IReadOnlyList<Transaction>>(Array.Empty<Transaction>());

            await Task.WhenAll(splitChildrenTask, transferCounterpartsTask);
            if (ct.IsCancellationRequested) return;

            var childrenByParentId = splitChildrenTask.Result
                .Where(c => c.ParentTransactionId.HasValue)
                .GroupBy(c => c.ParentTransactionId!.Value)
                .ToDictionary(g => g.Key, g => g.ToList());

            var counterpartsById = transferCounterpartsTask.Result.ToDictionary(t => t.Id);

            _totalCount = result.TotalCount;
            FilterBar.FilteredAccountBalance = filteredBalanceTask.Result;
            FilterBar.NotifySelectionStates();

            bool autoExpandSplits = FilterBar.HasChildLevelFilters;
            bool autoExpandTransfers = FilterBar.SelectedTypeFilter == "Transfers" ||
                                       FilterBar.HasChildLevelFilters ||
                                       FilterBar.HasFilteredAccounts;

            var stagedIds = CollectStagedTransactionIds();
            var stagedEditsById = StagingViewModel.StagedCorrections
                .Where(c => c.OperationType == StagedOperationType.Edit)
                .ToDictionary(c => (int)c.TransactionId);

            foreach (var oldRow in _rawTransactions)
                oldRow.PropertyChanged -= OnTransactionRowPropertyChanged;

            _rawTransactions.Clear();

            _isUpdatingSelection = true;
            IsAllSelected = false;
            BulkActions.UpdateSelectionCount(0);
            _isUpdatingSelection = false;

            // Tracks transfer legs already paired into a visual header so a pair never renders twice.
            var consumedTransferIds = new HashSet<int>();

            foreach (var txn in items)
            {
                if (consumedTransferIds.Contains(txn.Id))
                    continue;

                // CASE A: Linked Transfer Pair -> wrap both real legs under one visual Transfer Group Header.
                if (txn.LinkedTransactionId.HasValue)
                {
                    Transaction? counterpart = null;
                    if (!itemsById.TryGetValue(txn.LinkedTransactionId.Value, out counterpart))
                    {
                        counterpartsById.TryGetValue(txn.LinkedTransactionId.Value, out counterpart);
                    }

                    if (counterpart != null)
                    {
                        consumedTransferIds.Add(txn.Id);
                        consumedTransferIds.Add(counterpart.Id);

                        // Order Debit leg first, Credit leg second.
                        var (debitEntity, creditEntity) = txn.Debit > 0m ? (txn, counterpart) : (counterpart, txn);

                        var debitRow = MapToRowViewModel(debitEntity, ResolveAccountName(debitEntity.AccountId), stagedIds, stagedEditsById);
                        var creditRow = MapToRowViewModel(creditEntity, ResolveAccountName(creditEntity.AccountId), stagedIds, stagedEditsById);

                        var transferHeader = TransactionRowViewModel.CreateTransferGroupHeader(debitRow, creditRow);
                        transferHeader.IsExpanded = autoExpandTransfers;
                        transferHeader.PropertyChanged += OnTransactionRowPropertyChanged;

                        _rawTransactions.Add(transferHeader);

                        if (transferHeader.IsExpanded)
                        {
                            foreach (var leg in transferHeader.ChildRows)
                                _rawTransactions.Add(leg);
                        }

                        continue;
                    }
                }

                // CASE B: Standard Transaction or Split Parent
                var accountName = ResolveAccountName(txn.AccountId);
                var row = MapToRowViewModel(txn, accountName, stagedIds, stagedEditsById);

                if (childrenByParentId.TryGetValue(row.Id, out var childEntities))
                {
                    for (int i = 0; i < childEntities.Count; i++)
                    {
                        var childRow = MapToRowViewModel(childEntities[i], accountName, stagedIds, stagedEditsById);
                        childRow.IsChildRow = true;
                        childRow.IsLastChildRow = (i == childEntities.Count - 1);
                        row.ChildRows.Add(childRow);
                    }

                    row.NotifyChildrenChanged();
                    row.IsExpanded = autoExpandSplits && row.HasChildren;
                }

                row.PropertyChanged += OnTransactionRowPropertyChanged;
                _rawTransactions.Add(row);

                if (row.IsExpanded)
                {
                    foreach (var childRow in row.ChildRows)
                        _rawTransactions.Add(childRow);
                }
            }

            UpdatePaginationState(items.Count);
        }
        catch (OperationCanceledException)
        {
            // Expected during rapid typing or filter switching; ignore silently.
        }
        catch (Exception)
        {
            if (!ct.IsCancellationRequested)
            {
                Broker.Send(new ToastNotificationMessage("Failed to load transactions.", NotificationType.Error));
            }
        }
        finally
        {
            if (!suppressOverlay)
                HideLoadingOverlay();
        }
    }

    private string ResolveAccountName(int accountId) => _accountNamesById.TryGetValue(accountId, out var name) ? name : $"Account {accountId}";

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
        if (IsBusy || !CanGoPrevious) return;

        _currentOffset = Math.Max(0, _currentOffset - SelectedPageSize);
        await RefreshGridAsync();
    }

    [RelayCommand]
    private async Task NextPageAsync()
    {
        if (IsBusy || !CanGoNext) return;

        _currentOffset += SelectedPageSize;
        await RefreshGridAsync();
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
        // Batch-mute OnStagedCorrectionsChanged so staging 50 rows syncs UI stripes once (O(B + R)) instead of 50 times.
        _isBatchStaging = true;
        try
        {
            foreach (var row in rows)
            {
                // Preserve the locked "Transfer" tag on linked transfers.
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
        }
        finally
        {
            _isBatchStaging = false;
            SyncStagedRowIndicators();
        }
    }

    private void StageSplit(TransactionRowViewModel parentRow, List<StagedSplitChildPreview> splitPreviews)
    {
        RemoveExistingStagedOperations(parentRow.Id);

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

        parentRow.IsStaged = true;
        Broker.Send(new ToastNotificationMessage(
            $"Split into {splitPreviews.Count} lines staged. Click 'Review Edits' to commit.",
            NotificationType.Success));
    }

    private void StageRevertSplit(TransactionRowViewModel selectedRow)
    {
        // Always stage the PARENT ID (even if clicked from a child row) so SQL deletes the child rows cleanly.
        int targetParentId = selectedRow.ParentTransactionId ?? selectedRow.Id;
        var parentRow = _rawTransactions.FirstOrDefault(r => r.Id == targetParentId) ?? selectedRow;

        var familyIds = parentRow.ChildRows
            .Select(c => (long)c.Id)
            .Append(targetParentId)
            .ToArray();

        _isBatchStaging = true;
        try
        {
            RemoveExistingStagedOperations(familyIds);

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
                ActionSummary = "Revert Split"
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
            RemoveExistingStagedOperations(debitTx.Id, creditTx.Id);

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
                ActionSummary = $"Link Transfer (2 legs)",
                LinkedCreditTransactionId = creditTx.Id,
                SplitPreviewLines = legPreviews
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
        var idsToClear = transferRow.LinkedTransactionId.HasValue
            ? new long[] { transferRow.Id, transferRow.LinkedTransactionId.Value }
            : new long[] { transferRow.Id };

        _isBatchStaging = true;
        try
        {
            RemoveExistingStagedOperations(idsToClear);

            StagingViewModel.StagedCorrections.Add(new TransactionCorrectionRowViewModel
            {
                TransactionId = transferRow.Id,
                Date = transferRow.Date,
                OriginalMerchant = transferRow.SanitizedSource,
                NewPayee = transferRow.PayeeName,
                NewTag = transferRow.TagName,
                OriginalDebit = transferRow.Debit,
                CorrectedDebit = transferRow.Debit,
                OriginalCredit = transferRow.Credit,
                CorrectedCredit = transferRow.Credit,
                OperationType = StagedOperationType.UnlinkTransfer,
                ActionSummary = transferRow.LinkedTransactionId.HasValue
                    ? $"Unlink Transfer (Tx #{transferRow.Id} ✕ #{transferRow.LinkedTransactionId})"
                    : "Unlink Transfer",
                LinkedCreditTransactionId = transferRow.LinkedTransactionId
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

    private TransactionRowViewModel MapToRowViewModel(
        Transaction txn,
        string accountName,
        HashSet<long> stagedIds,
        Dictionary<int, TransactionCorrectionRowViewModel> stagedEditsById)
    {
        string? payeeName = txn.PayeeId.HasValue
            ? (_payeeNamesById.TryGetValue(txn.PayeeId.Value, out var pName) ? pName : $"Payee {txn.PayeeId.Value}")
            : null;

        string? tagName = txn.TagId.HasValue
            ? (_tagNamesById.TryGetValue(txn.TagId.Value, out var tName) ? tName : $"Tag {txn.TagId.Value}")
            : null;

        var row = TransactionRowViewModel.FromEntity(txn, accountName, payeeName, tagName);

        // Re-overlay pending staged edits so navigating pages never hides unsaved changes.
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
        var existing = StagingViewModel.StagedCorrections
            .FirstOrDefault(c => c.TransactionId == row.Id && c.OperationType == StagedOperationType.Edit);

        if (existing != null)
        {
            existing.Date = row.Date;
            existing.NewPayee = row.PayeeName;
            existing.NewTag = row.TagName;
            existing.NewMemo = row.Memo;
            existing.CorrectedDebit = row.Debit;
            existing.CorrectedCredit = row.Credit;
            existing.ReviewStatus = row.ReviewStatus;
        }
        else
        {
            RemoveExistingStagedOperations(row.Id);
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
    }

    private void RemoveExistingStagedOperations(params long[] transactionIds)
    {
        var idSet = transactionIds.ToHashSet();
        var toRemove = StagingViewModel.StagedCorrections
            .Where(c => idSet.Contains(c.TransactionId) ||
                        (c.LinkedCreditTransactionId.HasValue && idSet.Contains(c.LinkedCreditTransactionId.Value)))
            .ToList();

        foreach (var item in toRemove)
            StagingViewModel.StagedCorrections.Remove(item);
    }

    private HashSet<long> CollectStagedTransactionIds()
    {
        var stagedIds = new HashSet<long>();
        foreach (var correction in StagingViewModel.StagedCorrections)
        {
            stagedIds.Add(correction.TransactionId);
            if (correction.LinkedCreditTransactionId.HasValue)
                stagedIds.Add(correction.LinkedCreditTransactionId.Value);
        }
        return stagedIds;
    }

    private void OnStagedCorrectionsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_isBatchStaging) return;
        SyncStagedRowIndicators();
    }

    private void SyncStagedRowIndicators()
    {
        StagedEditsCount = StagingViewModel.StagedCorrections.Count;
        var stagedIds = CollectStagedTransactionIds();

        foreach (var row in _rawTransactions)
        {
            if (row.IsVirtualGroupHeader)
            {
                foreach (var child in row.ChildRows)
                    child.IsStaged = stagedIds.Contains(child.Id);

                // Show the Indigo draft stripe on the collapsed Transfer Header if either leg is staged.
                row.IsStaged = row.ChildRows.Any(c => c.IsStaged);
            }
            else
            {
                row.IsStaged = stagedIds.Contains(row.Id);
                foreach (var child in row.ChildRows)
                    child.IsStaged = stagedIds.Contains(child.Id);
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
    /// Inserts or removes a parent's child rows (Split Allocations or Linked Transfer legs)
    /// directly beneath it in the DataGrid.
    /// </summary>
    private void SyncChildRowsInGrid(TransactionRowViewModel parentRow)
    {
        if (parentRow.ChildRows.Count == 0) return;

        if (parentRow.IsExpanded)
        {
            int parentIndex = _rawTransactions.IndexOf(parentRow);
            if (parentIndex < 0) return;

            int insertIndex = parentIndex + 1;
            foreach (var child in parentRow.ChildRows)
            {
                if (!_rawTransactions.Contains(child))
                {
                    _rawTransactions.Insert(insertIndex++, child);
                }
            }
        }
        else
        {
            foreach (var child in parentRow.ChildRows)
            {
                _rawTransactions.Remove(child);
            }
        }
    }

    private void ApplyGroupBy(string groupBy)
    {
        TransactionsView.GroupDescriptions.Clear();

        if (groupBy == "Date")
            TransactionsView.GroupDescriptions.Add(new DataGridPathGroupDescription("Date"));
        else if (groupBy == "Payee")
            TransactionsView.GroupDescriptions.Add(new DataGridPathGroupDescription("PayeeName"));
        else if (groupBy == "Account")
            TransactionsView.GroupDescriptions.Add(new DataGridPathGroupDescription("AccountName"));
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

    private void ShowLoadingOverlay(string message = "Loading...")
    {
        Interlocked.Increment(ref _loadingOverlayCount);
        Broker.Send(new ShowLoadingOverlayMessage(message));
    }

    private void HideLoadingOverlay()
    {
        if (Interlocked.Decrement(ref _loadingOverlayCount) <= 0)
        {
            Interlocked.Exchange(ref _loadingOverlayCount, 0);
            Broker.Send(new HideLoadingOverlayMessage());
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
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();

        if (Interlocked.Exchange(ref _loadingOverlayCount, 0) > 0)
        {
            Broker.Send(new HideLoadingOverlayMessage());
        }

        StagingViewModel.StagedCorrections.CollectionChanged -= OnStagedCorrectionsChanged;

        foreach (var row in _rawTransactions)
            row.PropertyChanged -= OnTransactionRowPropertyChanged;

        FilterBar.Dispose();
        EditPanel.Dispose();
        StagingViewModel.Dispose();
        ColumnVisibility.Dispose();

        // Unregister from IApplicationBroker via ViewModelBase so no zombie handlers remain.
        base.Dispose();
        GC.SuppressFinalize(this);
    }
}