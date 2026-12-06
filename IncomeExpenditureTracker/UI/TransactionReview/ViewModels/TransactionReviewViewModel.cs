using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Collections;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IncomeExpenditureTracker.Models;
using IncomeExpenditureTracker.Services.Messaging;
using IncomeExpenditureTracker.Services.Orchestration;
using IncomeExpenditureTracker.UI.Shared;

namespace IncomeExpenditureTracker.UI.TransactionReview;

/// <summary>
/// ViewModel for the Hybrid Ledger screen.
/// Manages cross-page SQLite filtering and sorting, MasterData taxonomy lookups,
/// inline editing, split transactions, transfer linking, bulk actions, and staged checkout.
/// </summary>
public partial class TransactionReviewViewModel : ViewModelBase, IDisposable
{
    // =============================================================================
    // 1. DEPENDENCIES & INTERNAL STATE
    // =============================================================================

    private readonly ITransactionReviewOrchestrator _orchestrator;
    private readonly IMasterDataOrchestrator _masterDataOrchestrator;

    private bool _isInitializing = true;
    private bool _isUpdatingSelection = false;
    private int _currentOffset = 0;
    private int _totalCount = 0;
    private CancellationTokenSource? _searchDebounceCts;

    // Fast O(1) MasterData lookup dictionaries for grid mapping and ID resolution
    private Dictionary<int, string> _accountNamesById = new();
    private Dictionary<int, string> _payeeNamesById = new();
    private Dictionary<int, string> _tagNamesById = new();
    private Dictionary<string, int> _payeeIdsByName = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, int> _tagIdsByName = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _refreshCts;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    private bool _isBusy = false;

    public bool IsNotBusy => !IsBusy;

    // =============================================================================
    // 2. ZONE 1: TOP ACTION BAR (FILTERS, SEARCH, SORTING & BALANCE WIDGET)
    // =============================================================================

    /// <summary>
    /// When enabled, filters the ledger to show only transactions with ReviewStatus > 0.
    /// </summary>
    [ObservableProperty]
    private bool _isTriageMode = false;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private DateTimeOffset? _startDate = null;

    [ObservableProperty]
    private DateTimeOffset? _endDate = null;

    // =============================================================================
    // MULTI-SELECT SEARCHABLE FILTERS (Account, Import Batch, Tag, Payee)
    // =============================================================================

    /// <summary>Multi-select filter for Accounts (formatted with Entity + masked number).</summary>
    public MultiSelectFilterViewModel AccountFilter { get; }

    /// <summary>Multi-select filter for Import Batches.</summary>
    public MultiSelectFilterViewModel BatchFilter { get; }

    /// <summary>Multi-select filter for Tags.</summary>
    public MultiSelectFilterViewModel TagFilter { get; }

    /// <summary>Multi-select filter for Payees.</summary>
    public MultiSelectFilterViewModel PayeeFilter { get; }

    /// <summary>Controls visibility of the conditional Selected Accounts balance pill.</summary>
    public bool HasFilteredAccounts => AccountFilter.SelectedCount > 0;

    /// <summary>
    /// Controls visibility of the destructive "Revert Batch" button.
    /// Enabled only when exactly 1 specific import batch is selected.
    /// </summary>
    public bool IsBatchSelected => BatchFilter.SelectedCount == 1;

    /// <summary>
    /// Controls visibility of the "Reset Filters" button in the top action bar.
    /// </summary>
    public bool HasActiveFilters =>
        IsTriageMode ||
        !string.IsNullOrWhiteSpace(SearchText) ||
        StartDate.HasValue ||
        EndDate.HasValue ||
        AccountFilter.HasSelection ||
        BatchFilter.HasSelection ||
        TagFilter.HasSelection ||
        PayeeFilter.HasSelection;

    /// <summary>
    /// Controls whether the Zone 1 Action Bar shows the full filter panel (true)
    /// or the compact quick-view strip (false).
    /// </summary>
    [ObservableProperty]
    private bool _isActionBarExpanded = true;

    /// <summary>
    /// Count of currently active filter dimensions, displayed as a badge when the action bar is collapsed.
    /// </summary>
    public int ActiveFilterCount =>
        (IsTriageMode ? 1 : 0) +
        (!string.IsNullOrWhiteSpace(SearchText) ? 1 : 0) +
        (StartDate.HasValue ? 1 : 0) +
        (EndDate.HasValue ? 1 : 0) +
        (AccountFilter.HasSelection ? 1 : 0) +
        (BatchFilter.HasSelection ? 1 : 0) +
        (TagFilter.HasSelection ? 1 : 0) +
        (PayeeFilter.HasSelection ? 1 : 0);

    // Highlighted Balance Widgets (Always-visible Global Total + Conditional Selected Accounts)
    [ObservableProperty]
    private decimal _totalGlobalBalance = 0m;

    [ObservableProperty]
    private decimal _filteredAccountBalance = 0m;

    // Cross-Page SQLite Sorting
    public ObservableCollection<string> SortByOptions { get; } = new() { "Date", "Debit", "Credit" };

    [ObservableProperty]
    private string _selectedSortBy = "Date";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SortDirectionIcon))]
    [NotifyPropertyChangedFor(nameof(SortDirectionTooltip))]
    private bool _isSortDescending = true;

    public string SortDirectionIcon => IsSortDescending ? "↓" : "↑";
    public string SortDirectionTooltip => IsSortDescending
        ? "Descending (Newest / High to Low)"
        : "Ascending (Oldest / Low to High)";

    // // Highlighted Balance Widget
    // [ObservableProperty]
    // private decimal _currentFilterBalance = 0m;

    // [ObservableProperty]
    // private string _balanceLabel = "Total Balance:";

    // Filter & Search Change Hooks
    partial void OnStartDateChanged(DateTimeOffset? value)
    {
        NotifyFilterStateChanged();
        var check = InputValidator.ValidateDateRange(StartDate, EndDate);
        DateRangeError = check.ErrorMessage;
        if (_isInitializing || !check.IsValid) return;
        _currentOffset = 0;
        _ = RefreshGridAsync();
    }

    partial void OnEndDateChanged(DateTimeOffset? value)
    {
        NotifyFilterStateChanged();
        var check = InputValidator.ValidateDateRange(StartDate, EndDate);
        DateRangeError = check.ErrorMessage;
        if (_isInitializing || !check.IsValid) return;
        _currentOffset = 0;
        _ = RefreshGridAsync();
    }

    // partial void OnSelectedImportBatchChanged(ImportBatchFilterItem? value)
    // {
    //     OnPropertyChanged(nameof(HasActiveFilters));
    //     if (_isInitializing) return;
    //     _currentOffset = 0;
    //     _ = RefreshGridAsync();
    // }

    partial void OnSelectedSortByChanged(string value)
    {
        if (_isInitializing) return;
        _currentOffset = 0;
        _ = RefreshGridAsync();
    }

    partial void OnSearchTextChanged(string value)
    {
        NotifyFilterStateChanged();
        var check = InputValidator.ValidateSearchQuery(value);
        SearchError = check.ErrorMessage;
        if (_isInitializing || !check.IsValid) return;

        // Debounce live search by 300ms to avoid firing a SQLite query on every keystroke
        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        _searchDebounceCts = new CancellationTokenSource();
        var token = _searchDebounceCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(300, token);
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    _currentOffset = 0;
                    await RefreshGridAsync();
                });
            }
            catch (OperationCanceledException) { }
        }, token);
    }

    private int _loadingOverlayCount = 0;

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

    // =============================================================================
    // 3. ZONE 2: DATAGRID DATA SOURCE & NATIVE GROUPING
    // =============================================================================

    private readonly ObservableCollection<TransactionRowViewModel> _rawTransactions = new();

    /// <summary>
    /// Grouped collection view bound directly to the Avalonia DataGrid.
    /// </summary>
    public DataGridCollectionView TransactionsView { get; }

    public ObservableCollection<string> GroupByOptions { get; } = new()
    {
        "None",
        "Date",
        "Payee",
        "Account"
    };

    [ObservableProperty]
    private string _selectedGroupBy = "None";

    partial void OnSelectedGroupByChanged(string value)
    {
        TransactionsView.GroupDescriptions.Clear();

        if (value == "Date")
            TransactionsView.GroupDescriptions.Add(new DataGridPathGroupDescription("Date"));
        else if (value == "Payee")
            TransactionsView.GroupDescriptions.Add(new DataGridPathGroupDescription("PayeeName"));
        else if (value == "Account")
            TransactionsView.GroupDescriptions.Add(new DataGridPathGroupDescription("AccountName"));
    }

    // =============================================================================
    // 4. ZONE 2 TOOLBAR & FLOATING BULK ACTIONS MODAL
    // =============================================================================

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedTransactions))]
    [NotifyPropertyChangedFor(nameof(SelectedCountText))]
    [NotifyPropertyChangedFor(nameof(CanLinkTransfer))]
    [NotifyPropertyChangedFor(nameof(CanOpenBulkActions))]
    [NotifyPropertyChangedFor(nameof(BulkActionsButtonText))]
    private int _selectedCount = 0;

    public bool HasSelectedTransactions => SelectedCount > 0;
    public string SelectedCountText => $"{SelectedCount} {(SelectedCount == 1 ? "Transaction" : "Transactions")} Selected";
    public bool CanLinkTransfer => SelectedCount == 2;
    public bool CanOpenBulkActions => SelectedCount >= 2;
    public string BulkActionsButtonText => SelectedCount >= 2 ? $"Bulk Actions ({SelectedCount})" : "Bulk Actions";

    [ObservableProperty]
    private bool _isBulkActionsModalVisible = false;

    [ObservableProperty]
    private bool _isAllSelected = false;

    [ObservableProperty]
    private string _bulkTag = string.Empty;

    [ObservableProperty]
    private string _bulkPayee = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBulkTagError))]
    private string? _bulkTagError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBulkPayeeError))]
    private string? _bulkPayeeError;

    public bool HasBulkTagError => !string.IsNullOrEmpty(BulkTagError);
    public bool HasBulkPayeeError => !string.IsNullOrEmpty(BulkPayeeError);
    public bool CanApplyBulkChanges =>
        HasSelectedTransactions &&
        !HasBulkTagError &&
        !HasBulkPayeeError &&
        (!string.IsNullOrWhiteSpace(BulkTag) || !string.IsNullOrWhiteSpace(BulkPayee));

    partial void OnBulkTagChanged(string value) => ValidateBulkInputs();
    partial void OnBulkPayeeChanged(string value) => ValidateBulkInputs();

    private bool ValidateBulkInputs()
    {
        var tagResult = InputValidator.ValidateTaxonomyName(BulkTag, "Tag", isRequired: false);
        var payeeResult = InputValidator.ValidateTaxonomyName(BulkPayee, "Payee", isRequired: false);

        BulkTagError = tagResult.ErrorMessage;
        BulkPayeeError = payeeResult.ErrorMessage;
        OnPropertyChanged(nameof(CanApplyBulkChanges));

        return tagResult.IsValid && payeeResult.IsValid;
    }

    partial void OnIsAllSelectedChanged(bool value)
    {
        if (_isUpdatingSelection) return;

        _isUpdatingSelection = true;
        try
        {
            foreach (var row in _rawTransactions)
            {
                row.IsSelected = value;
            }
            SelectedCount = value ? _rawTransactions.Count : 0;
        }
        finally
        {
            _isUpdatingSelection = false;
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDateRangeError))]
    private string? _dateRangeError;

    public bool HasDateRangeError => !string.IsNullOrEmpty(DateRangeError);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSearchError))]
    private string? _searchError;

    public bool HasSearchError => !string.IsNullOrEmpty(SearchError);

    // =============================================================================
    // 5. ZONE 3 (BOTTOM): PAGINATION PROPERTIES
    // =============================================================================

    [ObservableProperty]
    private string _pageInfo = "Showing 0 transactions";

    public ObservableCollection<int> PageSizeOptions { get; } = new() { 50, 100, 200 };

    [ObservableProperty]
    private int _selectedPageSize = 50;

    [ObservableProperty]
    private bool _canGoPrevious = false;

    [ObservableProperty]
    private bool _canGoNext = false;

    partial void OnSelectedPageSizeChanged(int value)
    {
        if (_isInitializing) return;
        _currentOffset = 0;
        _ = RefreshGridAsync();
    }

    /// <summary>Controls customized column visibility for the ledger DataGrid.</summary>
    public ColumnVisibilityViewModel ColumnVisibility { get; } = new();

    // =============================================================================
    // 6. ZONE 3 (RIGHT): SLIDE-IN EDIT PANEL, AUTOCOMPLETE & LIVE SPLIT SUMMARY
    // =============================================================================

    [ObservableProperty]
    private bool _isPanelVisible = false;

    [ObservableProperty]
    private TransactionRowViewModel? _selectedTransaction = null;

    [ObservableProperty]
    private DateTimeOffset? _editDate = DateTimeOffset.Now;

    [ObservableProperty] private string _editDebitText = "0.00";
    [ObservableProperty] private string _editCreditText = "0.00";

    [ObservableProperty]
    private string _editPayee = string.Empty;

    [ObservableProperty]
    private string _editTag = string.Empty;

    [ObservableProperty]
    private string _editMemo = string.Empty;

    [ObservableProperty]
    private string _rawAmountText = string.Empty;

    // Shared AutoCompleteBox sources (populated from MasterData)
    public ObservableCollection<string> AvailablePayees { get; } = new();
    public ObservableCollection<string> AvailableTags { get; } = new();

    // Split Transaction Lines & Live Allocation Summary
    public ObservableCollection<SplitLineViewModel> SplitTransactions { get; } = new();

    [ObservableProperty] private decimal _splitTargetAmount = 0m;
    [ObservableProperty] private decimal _splitAllocatedAmount = 0m;
    [ObservableProperty] private decimal _splitRemainingAmount = 0m;
    [ObservableProperty] private bool _canCommitSplit = false;
    [ObservableProperty] private string _splitStatusColor = "#9CA3AF";

    // Inline Edit Panel Validation Errors
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasEditDateError))] private string? _editDateError;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasEditDebitError))] private string? _editDebitError;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasEditCreditError))] private string? _editCreditError;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasEditAmountPairError))] private string? _editAmountPairError;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasEditPayeeError))] private string? _editPayeeError;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasEditTagError))] private string? _editTagError;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasEditMemoError))] private string? _editMemoError;
    [ObservableProperty] private bool _canStageUpdates = false;

    public bool CanEditCoreFields =>
        SelectedTransaction != null && !SelectedTransaction.IsSplitParent && !SelectedTransaction.IsSplitChild;

    public bool ShowSplitAmountLockNotice =>
        SelectedTransaction != null && (SelectedTransaction.IsSplitParent || SelectedTransaction.IsSplitChild);

    public bool CanShowSplitExpander =>
        SelectedTransaction != null &&
        !SelectedTransaction.IsSplitParent &&
        !SelectedTransaction.IsSplitChild &&
        !SelectedTransaction.IsTransfer;

    public bool CanRevertSplit =>
        SelectedTransaction != null && (SelectedTransaction.IsSplitParent || SelectedTransaction.IsSplitChild);

    public bool IsSplitMode => SplitTransactions.Count > 0;

    public bool CanExecutePrimaryPanelAction => IsSplitMode ? CanCommitSplit : CanStageUpdates;

    partial void OnSelectedTransactionChanged(TransactionRowViewModel? value)
    {
        OnPropertyChanged(nameof(CanEditCoreFields));
        OnPropertyChanged(nameof(ShowSplitAmountLockNotice));
        OnPropertyChanged(nameof(CanShowSplitExpander));
        OnPropertyChanged(nameof(CanRevertSplit));
        OnPropertyChanged(nameof(IsSplitMode));
        OnPropertyChanged(nameof(CanExecutePrimaryPanelAction));
    }

    public bool HasEditDateError => !string.IsNullOrEmpty(EditDateError);
    public bool HasEditDebitError => !string.IsNullOrEmpty(EditDebitError);
    public bool HasEditCreditError => !string.IsNullOrEmpty(EditCreditError);
    public bool HasEditAmountPairError => !string.IsNullOrEmpty(EditAmountPairError);
    public bool HasEditPayeeError => !string.IsNullOrEmpty(EditPayeeError);
    public bool HasEditTagError => !string.IsNullOrEmpty(EditTagError);
    public bool HasEditMemoError => !string.IsNullOrEmpty(EditMemoError);

    partial void OnEditDateChanged(DateTimeOffset? value) => ValidateEditForm();
    partial void OnEditDebitTextChanged(string value) => ValidateEditForm();
    partial void OnEditCreditTextChanged(string value) => ValidateEditForm();
    partial void OnEditPayeeChanged(string value) => ValidateEditForm();
    partial void OnEditTagChanged(string value) => ValidateEditForm();
    partial void OnEditMemoChanged(string value) => ValidateEditForm();

    /// <summary>
    /// Runs full Number, Date, and String validation on the Slide-In Edit Panel.
    /// </summary>
    private bool ValidateEditForm()
    {
        if (SelectedTransaction == null)
        {
            CanStageUpdates = false;
            return false;
        }

        var dateRes = InputValidator.ValidateDate(EditDate, "Date", isRequired: true, maxDate: DateTimeOffset.Now.AddDays(1));
        var debitRes = InputValidator.ValidateDecimal(EditDebitText, "Debit", isRequired: false, min: 0m, maxDecimalPlaces: 2);
        var creditRes = InputValidator.ValidateDecimal(EditCreditText, "Credit", isRequired: false, min: 0m, maxDecimalPlaces: 2);
        var payeeRes = InputValidator.ValidateTaxonomyName(EditPayee, "Payee", isRequired: false);
        var tagRes = InputValidator.ValidateTaxonomyName(EditTag, "Tag", isRequired: false);
        var memoRes = InputValidator.ValidateText(EditMemo, "Memo", isRequired: false, maxLength: 300, allowNewlines: true);

        EditDateError = dateRes.ErrorMessage;
        EditDebitError = debitRes.ErrorMessage;
        EditCreditError = creditRes.ErrorMessage;
        EditPayeeError = payeeRes.ErrorMessage;
        EditTagError = tagRes.ErrorMessage;
        EditMemoError = memoRes.ErrorMessage;

        if (debitRes.IsValid && creditRes.IsValid)
        {
            var pairRes = InputValidator.ValidateDebitCreditPair(debitRes.Value, creditRes.Value, requireNonZero: true);
            if (!pairRes.IsValid)
            {
                EditAmountPairError = pairRes.ErrorMessage;
            }
            else if ((SelectedTransaction.IsSplitParent || SelectedTransaction.IsSplitChild) &&
                     (debitRes.Value != SelectedTransaction.Debit ||
                      creditRes.Value != SelectedTransaction.Credit ||
                      (EditDate.HasValue && EditDate.Value.Date != SelectedTransaction.Date.Date)))
            {
                EditAmountPairError = "Date and amounts are locked on split transactions. Stage a Revert Split to re-allocate.";
            }
            else
            {
                EditAmountPairError = null;
            }
        }
        else
        {
            EditAmountPairError = null;
        }

        CanStageUpdates = dateRes.IsValid &&
                          debitRes.IsValid &&
                          creditRes.IsValid &&
                          !HasEditAmountPairError &&
                          payeeRes.IsValid &&
                          tagRes.IsValid &&
                          memoRes.IsValid;

        OnPropertyChanged(nameof(CanExecutePrimaryPanelAction));

        return CanStageUpdates;
    }

    // =============================================================================
    // 7. ZONE 4: STAGING REVIEW MODAL CONTROL
    // =============================================================================

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStagedEdits))]
    private int _stagedEditsCount = 0;

    public bool HasStagedEdits => StagedEditsCount > 0;

    [ObservableProperty]
    private bool _isStagingModalVisible = false;

    public StagingReviewModalViewModel StagingViewModel { get; }

    // =============================================================================
    // 8. CONSTRUCTOR & MASTERDATA INITIALIZATION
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

        StagingViewModel = new StagingReviewModalViewModel(orchestrator, masterDataOrchestrator, broker)
        {
            CloseAction = () => IsStagingModalVisible = false,
            OnCommitCompletedAsync = async () =>
            {
                ShowLoadingOverlay("Finalizing committed changes...");
                try
                {
                    _isInitializing = true;
                    try
                    {
                        await LoadMasterDataAsync();
                    }
                    finally
                    {
                        _isInitializing = false;
                    }

                    await RefreshGridAsync();
                }
                finally
                {
                    HideLoadingOverlay();
                }
            },
            OnDiscardCompletedAsync = RefreshGridAsync
        };

        // Keep badge count and row draft indicators synced with the staging cart
        StagingViewModel.StagedCorrections.CollectionChanged += OnStagedCorrectionsChanged;
        StagedEditsCount = StagingViewModel.StagedCorrections.Count;

        // Initialize multi-select searchable filter controls
        AccountFilter = new MultiSelectFilterViewModel("All Accounts", OnMultiSelectFilterChanged);
        BatchFilter = new MultiSelectFilterViewModel("All Batches", OnMultiSelectFilterChanged);
        TagFilter = new MultiSelectFilterViewModel("All Tags", OnMultiSelectFilterChanged);
        PayeeFilter = new MultiSelectFilterViewModel("All Payees", OnMultiSelectFilterChanged);

        _ = InitializeAsync();
    }

    /// <summary>
    /// Loads taxonomy and filter dropdowns first so the initial grid fetch resolves real names.
    /// </summary>
    private async Task InitializeAsync()
    {
        ShowLoadingOverlay("Loading ledger...");
        try
        {
            try
            {

                await LoadMasterDataAsync();
            }
            finally
            {
                _isInitializing = false;
            }

            await RefreshGridAsync();
        }
        finally
        {
            HideLoadingOverlay();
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

            // 1. Entities & Accounts (builds formatted "Institution (Type) •••• 1234" display strings)
            var accounts = accountsTask.Result;
            var entityNamesById = entitiesTask.Result.ToDictionary(e => e.Id, e => e.Name);

            _accountNamesById = accounts.ToDictionary(
                a => a.Id,
                a => FormatAccountDisplay(a, entityNamesById));

            AccountFilter.SetOptions(accounts.Select(a => (a.Id, _accountNamesById[a.Id])));

            // 2. Payees
            var payees = payeesTask.Result.ToList();
            _payeeNamesById = payees.ToDictionary(p => p.Id, p => p.Name);
            _payeeIdsByName = payees
                .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);

            AvailablePayees.Clear();
            foreach (var payee in payees.OrderBy(p => p.Name))
            {
                AvailablePayees.Add(payee.Name);
            }
            PayeeFilter.SetOptions(payees.OrderBy(p => p.Name).Select(p => (p.Id, p.Name)));

            // 3. Tags
            var tags = tagsTask.Result;
            _tagNamesById = tags.ToDictionary(t => t.Id, t => t.Name);
            _tagIdsByName = tags
                .GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);

            AvailableTags.Clear();
            foreach (var tag in tags.OrderBy(t => t.Name))
            {
                AvailableTags.Add(tag.Name);
            }
            TagFilter.SetOptions(tags.OrderBy(t => t.Name).Select(t => (t.Id, t.Name)));

            // 4. Import Batches
            var batches = batchesTask.Result;
            BatchFilter.SetOptions(
                batches.OrderByDescending(b => b.Id)
                       .Select(b => (b.Id, $"Batch #{b.Id} - {b.FileName}")));

            // SelectedImportBatch = AvailableImportBatches.FirstOrDefault();
        }
        catch (Exception)
        {
            Broker.Send(new ToastNotificationMessage("Failed to load filter & taxonomy data.", NotificationType.Error));
        }
    }

    // =============================================================================
    // 9. COMMANDS: GRID REFRESH, FILTERING & SORTING
    // =============================================================================

    [RelayCommand]
    private void ToggleActionBar()
    {
        IsActionBarExpanded = !IsActionBarExpanded;
    }

    [RelayCommand]
    private async Task RefreshGridAsync()
    {
        // Cancel any previous in-flight query so stale results never overwrite newer ones
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        _refreshCts = new CancellationTokenSource();
        var ct = _refreshCts.Token;

        ShowLoadingOverlay("Refreshing transactions...");
        try
        {
            // Collect multi-select filter IDs (pass null when empty so SQL skips the IN clause)
            var selectedBatchIds = BatchFilter.SelectedIds;
            var selectedAccountIds = AccountFilter.SelectedIds;
            var selectedTagIds = TagFilter.SelectedIds;
            var selectedPayeeIds = PayeeFilter.SelectedIds;

            var filters = new TransactionFilterArgs(
                BatchIds: selectedBatchIds.Count > 0 ? selectedBatchIds : null,
                AccountIds: selectedAccountIds.Count > 0 ? selectedAccountIds : null,
                TagIds: selectedTagIds.Count > 0 ? selectedTagIds : null,
                PayeeIds: selectedPayeeIds.Count > 0 ? selectedPayeeIds : null,
                SearchText: string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim(),
                IsTriageMode: IsTriageMode,
                DateFrom: StartDate?.DateTime,
                DateTo: EndDate?.DateTime,
                SortBy: SelectedSortBy,
                SortDescending: IsSortDescending,
                Limit: SelectedPageSize,
                Offset: _currentOffset
            );

            // Execute grid fetch and balance aggregations concurrently for lower latency
            var gridTask = _orchestrator.GetTransactionsAsync(filters, ct);
            var globalBalanceTask = _orchestrator.GetTotalGlobalBalanceAsync(ct);
            var filteredBalanceTask = selectedAccountIds.Count > 0
                ? _orchestrator.GetAccountsBalanceSumAsync(selectedAccountIds, ct)
                : Task.FromResult(0m);

            await Task.WhenAll(gridTask, globalBalanceTask, filteredBalanceTask);

            // Latest-wins guard: if a newer filter/search arrived while awaiting, discard these results
            if (ct.IsCancellationRequested) return;

            var result = gridTask.Result;
            var items = result.Items.ToList();
            _totalCount = result.TotalCount;

            // Update both the always-visible Total Balance and the conditional Selected Accounts Balance
            TotalGlobalBalance = globalBalanceTask.Result;
            FilteredAccountBalance = filteredBalanceTask.Result;
            OnPropertyChanged(nameof(HasFilteredAccounts));

            // Unsubscribe old rows before clearing to prevent memory leaks
            foreach (var oldRow in _rawTransactions)
            {
                oldRow.PropertyChanged -= OnTransactionRowPropertyChanged;
            }
            _rawTransactions.Clear();

            _isUpdatingSelection = true;
            SelectedCount = 0;
            IsAllSelected = false;
            _isUpdatingSelection = false;

            // Collect all staged transaction IDs (including Credit legs of staged Transfers)
            var stagedIds = new HashSet<long>();
            foreach (var correction in StagingViewModel.StagedCorrections)
            {
                stagedIds.Add(correction.TransactionId);
                if (correction.LinkedCreditTransactionId.HasValue)
                {
                    stagedIds.Add(correction.LinkedCreditTransactionId.Value);
                }
            }

            // Create a dictionary of staged edits by transaction ID

            var stagedEditsById = StagingViewModel.StagedCorrections
                .Where(c => c.OperationType == StagedOperationType.Edit)
                .ToDictionary(c => (int)c.TransactionId);

            foreach (var txn in items)
            {
                var accountName = _accountNamesById.TryGetValue(txn.AccountId, out var accName)
                    ? accName
                    : $"Account {txn.AccountId}";

                string? payeeName = txn.PayeeId.HasValue
                    ? (_payeeNamesById.TryGetValue(txn.PayeeId.Value, out var pName) ? pName : $"Payee {txn.PayeeId.Value}")
                    : null;

                string? tagName = txn.TagId.HasValue
                    ? (_tagNamesById.TryGetValue(txn.TagId.Value, out var tName) ? tName : $"Tag {txn.TagId.Value}")
                    : null;

                var row = TransactionRowViewModel.FromEntity(txn, accountName, payeeName, tagName);

                // Re-overlay pending staged edits so navigating pages never hides unsaved changes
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
                row.PropertyChanged += OnTransactionRowPropertyChanged;
                _rawTransactions.Add(row);
            }

            // Update Pagination Summary
            if (_totalCount == 0)
            {
                PageInfo = "Showing 0 transactions";
            }
            else
            {
                int start = _currentOffset + 1;
                int end = Math.Min(_currentOffset + items.Count, _totalCount);
                PageInfo = $"Showing {start}-{end} of {_totalCount:N0} transactions";
            }

            CanGoPrevious = _currentOffset > 0;
            CanGoNext = (_currentOffset + SelectedPageSize) < _totalCount;
        }
        catch (OperationCanceledException)
        {
            // Expected when user types rapidly or changes filters quickly; ignore silently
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
            HideLoadingOverlay();
        }
    }

    [RelayCommand]
    private async Task ToggleTriageModeAsync()
    {
        NotifyFilterStateChanged();
        _currentOffset = 0;
        await RefreshGridAsync();
    }

    [RelayCommand]
    private async Task ToggleSortDirectionAsync()
    {
        IsSortDescending = !IsSortDescending;
        _currentOffset = 0;
        await RefreshGridAsync();
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        _currentOffset = 0;
        await RefreshGridAsync();
    }

    [RelayCommand]
    private async Task ClearFiltersAsync()
    {
        _isInitializing = true;
        try
        {
            IsTriageMode = false;
            SearchText = string.Empty;
            StartDate = null;
            EndDate = null;
            AccountFilter.ClearSilently();
            BatchFilter.ClearSilently();
            TagFilter.ClearSilently();
            PayeeFilter.ClearSilently();
            SelectedGroupBy = "None";
            SelectedSortBy = "Date";
            IsSortDescending = true;
            DateRangeError = null;
            SearchError = null;
            _currentOffset = 0;
        }
        finally
        {
            _isInitializing = false;
            OnPropertyChanged(nameof(HasFilteredAccounts));
            OnPropertyChanged(nameof(IsBatchSelected));
            NotifyFilterStateChanged();
        }

        await RefreshGridAsync();
    }

    // =============================================================================
    // 10. COMMANDS: ROW EDITING & STAGING
    // =============================================================================

    [RelayCommand]
    private async Task ReviewPendingEditsAsync()
    {
        if (StagedEditsCount == 0) return;

        IsStagingModalVisible = true;
        await Task.CompletedTask;
    }

    [RelayCommand]
    private void SelectTransaction(TransactionRowViewModel? transaction)
    {
        ClearSplitLines();

        if (transaction == null)
        {
            IsPanelVisible = false;
            SelectedTransaction = null;
            RecalculateSplitSummary();
            return;
        }

        SelectedTransaction = transaction;
        EditDate = new DateTimeOffset(transaction.Date);
        EditDebitText = transaction.Debit.ToString("0.00");
        EditCreditText = transaction.Credit.ToString("0.00");
        EditPayee = transaction.PayeeName ?? string.Empty;
        EditTag = transaction.TagName ?? string.Empty;
        EditMemo = transaction.Memo ?? string.Empty;
        RawAmountText = transaction.RawAmountText ?? string.Empty;
        IsPanelVisible = true;

        ValidateEditForm();

        RecalculateSplitSummary();
    }

    [RelayCommand]
    private async Task StageUpdatesAsync()
    {
        if (SelectedTransaction == null) return;
        if (!ValidateEditForm())
        {
            Broker.Send(new ToastNotificationMessage("Fix the highlighted validation errors before staging.", NotificationType.Warning));
            return;
        }

        decimal parsedDebit = InputValidator.ValidateDecimal(EditDebitText, "Debit", isRequired: false).Value;
        decimal parsedCredit = InputValidator.ValidateDecimal(EditCreditText, "Credit", isRequired: false).Value;
        string sanitizedPayee = InputValidator.ValidateTaxonomyName(EditPayee, "Payee", isRequired: false).Value;
        string sanitizedTag = InputValidator.ValidateTaxonomyName(EditTag, "Tag", isRequired: false).Value;
        string sanitizedMemo = InputValidator.ValidateText(EditMemo, "Memo", isRequired: false, maxLength: 300, allowNewlines: true).Value;

        decimal originalDebit = SelectedTransaction.Debit;
        decimal originalCredit = SelectedTransaction.Credit;

        SelectedTransaction.Date = EditDate!.Value.DateTime;
        SelectedTransaction.Debit = parsedDebit;
        SelectedTransaction.Credit = parsedCredit;
        SelectedTransaction.PayeeName = string.IsNullOrEmpty(sanitizedPayee) ? null : sanitizedPayee;
        SelectedTransaction.TagName = string.IsNullOrEmpty(sanitizedTag) ? null : sanitizedTag;
        SelectedTransaction.Memo = string.IsNullOrEmpty(sanitizedMemo) ? null : sanitizedMemo;

        // Clear all resolved triage flags
        if ((parsedDebit > 0 || parsedCredit > 0) && SelectedTransaction.ReviewStatus.HasFlag(ReviewFlags.InvalidAmount))
            SelectedTransaction.ReviewStatus &= ~ReviewFlags.InvalidAmount;

        if (EditDate.HasValue && SelectedTransaction.ReviewStatus.HasFlag(ReviewFlags.InvalidDate))
            SelectedTransaction.ReviewStatus &= ~ReviewFlags.InvalidDate;

        if (!string.IsNullOrWhiteSpace(SelectedTransaction.PayeeName) && SelectedTransaction.ReviewStatus.HasFlag(ReviewFlags.MissingPayee))
            SelectedTransaction.ReviewStatus &= ~ReviewFlags.MissingPayee;

        if (!string.IsNullOrWhiteSpace(SelectedTransaction.TagName) && SelectedTransaction.ReviewStatus.HasFlag(ReviewFlags.MissingTag))
            SelectedTransaction.ReviewStatus &= ~ReviewFlags.MissingTag;

        StageOrUpdateCorrection(SelectedTransaction, originalDebit, originalCredit);
        SelectedTransaction.IsStaged = true;

        IsPanelVisible = false;
        SelectedTransaction = null;

        Broker.Send(new ToastNotificationMessage("Changes staged. Click 'Review Edits' to commit.", NotificationType.Success));
        await Task.CompletedTask;
    }

    [RelayCommand]
    private void CancelEdit()
    {
        ClearSplitLines();
        IsPanelVisible = false;
        SelectedTransaction = null;
    }

    /// <summary>
    /// Unified primary action for the Slide-In Edit Panel footer.
    /// Stages a Split when split lines are present; otherwise stages standard field updates.
    /// </summary>
    [RelayCommand]
    private async Task StagePanelActionAsync()
    {
        if (IsSplitMode)
            await CommitSplitAsync();
        else
            await StageUpdatesAsync();
    }

    // =============================================================================
    // 11. COMMANDS: BULK ACTIONS & TRANSFER LINKING
    // =============================================================================

    [RelayCommand]
    private void OpenBulkActionsModal()
    {
        if (!CanOpenBulkActions) return;
        IsBulkActionsModalVisible = true;
    }

    [RelayCommand]
    private void CloseBulkActionsModal()
    {
        IsBulkActionsModalVisible = false;
    }

    [RelayCommand]
    private async Task ApplyBulkChangesAsync()
    {
        var selectedRows = _rawTransactions.Where(t => t.IsSelected).ToList();
        if (!selectedRows.Any()) return;
        if (!ValidateBulkInputs()) return;

        bool hasTag = !string.IsNullOrWhiteSpace(BulkTag);
        bool hasPayee = !string.IsNullOrWhiteSpace(BulkPayee);

        if (!hasTag && !hasPayee)
        {
            Broker.Send(new ToastNotificationMessage("Enter a Tag or Payee to apply in bulk.", NotificationType.Warning));
            return;
        }

        foreach (var row in selectedRows)
        {
            if (hasTag)
            {
                row.TagName = BulkTag.Trim();
                if (row.ReviewStatus.HasFlag(ReviewFlags.MissingTag))
                    row.ReviewStatus &= ~ReviewFlags.MissingTag;
            }

            if (hasPayee)
            {
                row.PayeeName = BulkPayee.Trim();
                if (row.ReviewStatus.HasFlag(ReviewFlags.MissingPayee))
                    row.ReviewStatus &= ~ReviewFlags.MissingPayee;
            }

            StageOrUpdateCorrection(row, row.Debit, row.Credit);
            row.IsStaged = true;
        }

        Broker.Send(new ToastNotificationMessage($"Staged bulk changes for {selectedRows.Count} transactions.", NotificationType.Success));
        CancelSelection();
        await Task.CompletedTask;
    }

    [RelayCommand]
    private void CancelSelection()
    {
        _isUpdatingSelection = true;
        try
        {
            foreach (var row in _rawTransactions)
            {
                row.IsSelected = false;
            }
            SelectedCount = 0;
            IsAllSelected = false;
        }
        finally
        {
            _isUpdatingSelection = false;
        }

        BulkTag = string.Empty;
        BulkPayee = string.Empty;
        IsBulkActionsModalVisible = false;
    }

    // =========================================================================
    // STAGED TRANSFER LINKING (Deferred until Staging Modal Commit)
    // =========================================================================

    [RelayCommand]
    private async Task LinkAsTransferAsync()
    {
        var selectedTxns = _rawTransactions.Where(t => t.IsSelected).ToList();
        if (selectedTxns.Count != 2) return;

        var tx1 = selectedTxns[0];
        var tx2 = selectedTxns[1];

        var debitTx = tx1.Debit > 0 ? tx1 : (tx2.Debit > 0 ? tx2 : null);
        var creditTx = tx1.Credit > 0 ? tx1 : (tx2.Credit > 0 ? tx2 : null);

        if (debitTx == null || creditTx == null || debitTx.Id == creditTx.Id)
        {
            Broker.Send(new ToastNotificationMessage("Select one Debit transaction and one Credit transaction to link.", NotificationType.Warning));
            return;
        }

        if (debitTx.IsTransfer || creditTx.IsTransfer)
        {
            Broker.Send(new ToastNotificationMessage("One or both transactions are already linked as a transfer.", NotificationType.Warning));
            return;
        }

        if (debitTx.IsSplitParent || creditTx.IsSplitParent)
        {
            Broker.Send(new ToastNotificationMessage("Cannot link a split parent transaction as a transfer.", NotificationType.Warning));
            return;
        }

        if (debitTx.Debit != creditTx.Credit)
        {
            Broker.Send(new ToastNotificationMessage($"Transfer amounts must match exactly (Debit: {debitTx.Debit:N2} vs Credit: {creditTx.Credit:N2}).", NotificationType.Warning));
            return;
        }

        // Resolve or auto-create the system Transfer tag dynamically
        if (!_tagIdsByName.TryGetValue("Transfer", out int systemTransferTagId))
        {
            systemTransferTagId = await _masterDataOrchestrator.GetOrCreateTagAsync("Transfer");
            _tagIdsByName["Transfer"] = systemTransferTagId;
            _tagNamesById[systemTransferTagId] = "Transfer";
            if (!AvailableTags.Contains("Transfer")) AvailableTags.Add("Transfer");
        }

        // Remove any prior staged action on either transaction to prevent conflicting operations
        RemoveExistingStagedOperations(debitTx.Id, creditTx.Id);

        StagingViewModel.StagedCorrections.Add(new TransactionCorrectionRowViewModel
        {
            TransactionId = debitTx.Id,
            Date = debitTx.Date,
            OriginalMerchant = $"{debitTx.SanitizedSource} ↔ {creditTx.SanitizedSource}",
            NewPayee = debitTx.PayeeName,
            NewTag = "Transfer",
            OriginalDebit = debitTx.Debit,
            CorrectedDebit = debitTx.Debit,
            OriginalCredit = creditTx.Credit,
            CorrectedCredit = creditTx.Credit,
            OperationType = StagedOperationType.LinkTransfer,
            ActionSummary = $"Link Transfer (Tx #{debitTx.Id} ↔ #{creditTx.Id})",
            LinkedCreditTransactionId = creditTx.Id,
            SystemTransferTagId = systemTransferTagId
        });

        debitTx.IsStaged = true;
        creditTx.IsStaged = true;

        Broker.Send(new ToastNotificationMessage("Transfer link staged. Click 'Review Edits' to commit.", NotificationType.Success));
        CancelSelection();
    }

    // =============================================================================
    // 12. COMMANDS: SPLIT TRANSACTIONS
    // =============================================================================

    [RelayCommand]
    private void AddSplitLine()
    {
        var line = new SplitLineViewModel
        {
            LineNumber = SplitTransactions.Count + 1,
            SplitAmount = SplitRemainingAmount > 0 ? SplitRemainingAmount.ToString("0.00") : "0.00",
            SplitTag = string.Empty,
            SplitPayee = string.Empty
        };

        line.Validate();

        line.PropertyChanged += OnSplitLinePropertyChanged;
        SplitTransactions.Add(line);
        RecalculateSplitSummary();
    }

    [RelayCommand]
    private void RemoveSplitLine(SplitLineViewModel splitLine)
    {
        if (splitLine == null) return;

        splitLine.PropertyChanged -= OnSplitLinePropertyChanged;
        SplitTransactions.Remove(splitLine);

        // Re-index remaining split card headers
        for (int i = 0; i < SplitTransactions.Count; i++)
        {
            SplitTransactions[i].LineNumber = i + 1;
        }

        RecalculateSplitSummary();
    }

    // =========================================================================
    // STAGED SPLIT & REVERT SPLIT (Deferred until Staging Modal Commit)
    // =========================================================================

    [RelayCommand]
    private async Task CommitSplitAsync()
    {
        if (SelectedTransaction == null || !SplitTransactions.Any()) return;

        if (SelectedTransaction.IsSplitParent)
        {
            Broker.Send(new ToastNotificationMessage("This transaction is already split. Stage a Revert Split first.", NotificationType.Warning));
            return;
        }

        if (SelectedTransaction.ParentTransactionId.HasValue)
        {
            Broker.Send(new ToastNotificationMessage("Cannot split a child split transaction.", NotificationType.Warning));
            return;
        }

        if (SelectedTransaction.IsTransfer)
        {
            Broker.Send(new ToastNotificationMessage("Cannot split a linked transfer transaction.", NotificationType.Warning));
            return;
        }

        if (SplitTransactions.Any(s => !s.Validate()))
        {
            Broker.Send(new ToastNotificationMessage("Fix validation errors in split lines before staging.", NotificationType.Warning));
            return;
        }

        decimal targetTotal = SelectedTransaction.Debit > 0 ? SelectedTransaction.Debit : SelectedTransaction.Credit;
        decimal currentSplitTotal = 0m;

        var splitPreviews = new List<StagedSplitChildPreview>();
        var childTransactions = new List<Transaction>();

        foreach (var split in SplitTransactions)
        {
            if (decimal.TryParse(split.SplitAmount, out decimal amount) && amount > 0)
            {
                currentSplitTotal += amount;

                int? tagId = null;
                if (!string.IsNullOrWhiteSpace(split.SplitTag))
                {
                    var tagName = split.SplitTag.Trim();
                    if (!_tagIdsByName.TryGetValue(tagName, out int resolvedTagId))
                    {
                        resolvedTagId = await _masterDataOrchestrator.GetOrCreateTagAsync(tagName);
                        _tagIdsByName[tagName] = resolvedTagId;
                        _tagNamesById[resolvedTagId] = tagName;
                        if (!AvailableTags.Contains(tagName)) AvailableTags.Add(tagName);
                    }
                    tagId = resolvedTagId;
                }

                int? payeeId = null;
                if (!string.IsNullOrWhiteSpace(split.SplitPayee))
                {
                    var payeeName = split.SplitPayee.Trim();
                    if (!_payeeIdsByName.TryGetValue(payeeName, out int resolvedPayeeId))
                    {
                        var created = await _masterDataOrchestrator.CreatePayeeAsync(new Payee { Name = payeeName });
                        resolvedPayeeId = created.Id;
                        _payeeIdsByName[payeeName] = resolvedPayeeId;
                        _payeeNamesById[resolvedPayeeId] = payeeName;
                        if (!AvailablePayees.Contains(payeeName)) AvailablePayees.Add(payeeName);
                    }
                    payeeId = resolvedPayeeId;
                }

                var childFlags = ReviewFlags.None;
                if (!tagId.HasValue) childFlags |= ReviewFlags.MissingTag;
                if (!payeeId.HasValue) childFlags |= ReviewFlags.MissingPayee;

                childTransactions.Add(new Transaction
                {
                    Description = SelectedTransaction.RawDescription,
                    Debit = SelectedTransaction.Debit > 0 ? amount : 0,
                    Credit = SelectedTransaction.Credit > 0 ? amount : 0,
                    TagId = tagId,
                    PayeeId = payeeId,
                    ReviewStatus = childFlags,
                    RawAmountText = SelectedTransaction.Debit > 0 ? $"Dr: {amount:N2}" : $"Cr: {amount:N2}"
                });

                splitPreviews.Add(new StagedSplitChildPreview
                {
                    LineNumber = splitPreviews.Count + 1,
                    PayeeDisplay = string.IsNullOrWhiteSpace(split.SplitPayee) ? "—" : split.SplitPayee.Trim(),
                    TagDisplay = string.IsNullOrWhiteSpace(split.SplitTag) ? "—" : split.SplitTag.Trim(),
                    Debit = SelectedTransaction.Debit > 0 ? amount : 0m,
                    Credit = SelectedTransaction.Credit > 0 ? amount : 0m
                });
            }
        }

        if (childTransactions.Count < 2)
        {
            Broker.Send(new ToastNotificationMessage("Add at least two split lines with valid amounts.", NotificationType.Warning));
            return;
        }

        // FRACTIONAL MATH GUARDRAIL: Auto-correct minor rounding remainders (<= 0.05) on the final line
        decimal difference = targetTotal - currentSplitTotal;
        if (difference != 0 && Math.Abs(difference) <= 0.05m)
        {
            var lastChild = childTransactions.Last();
            var lastPreview = splitPreviews.Last();

            if (SelectedTransaction.Debit > 0)
            {
                lastChild.Debit += difference;
                lastPreview.Debit = lastChild.Debit;
            }
            else
            {
                lastChild.Credit += difference;
                lastPreview.Credit = lastChild.Credit;
            }

            lastChild.RawAmountText = SelectedTransaction.Debit > 0
                ? $"Dr: {lastChild.Debit:N2}"
                : $"Cr: {lastChild.Credit:N2}";

            Broker.Send(new ToastNotificationMessage($"Fractional difference of {difference:N2} auto-corrected on the last line.", NotificationType.Info));
        }
        else if (difference != 0)
        {
            Broker.Send(new ToastNotificationMessage($"Split total must equal {targetTotal:N2} (Remaining: {difference:N2}).", NotificationType.Warning));
            return;
        }

        // Replace any prior staged edit for this row with the staged split
        RemoveExistingStagedOperations(SelectedTransaction.Id);

        StagingViewModel.StagedCorrections.Add(new TransactionCorrectionRowViewModel
        {
            TransactionId = SelectedTransaction.Id,
            Date = SelectedTransaction.Date,
            OriginalMerchant = SelectedTransaction.SanitizedSource,
            NewPayee = SelectedTransaction.PayeeName,
            NewTag = $"Split ({childTransactions.Count} lines)",
            OriginalDebit = SelectedTransaction.Debit,
            CorrectedDebit = SelectedTransaction.Debit,
            OriginalCredit = SelectedTransaction.Credit,
            CorrectedCredit = SelectedTransaction.Credit,
            OperationType = StagedOperationType.Split,
            ActionSummary = $"Split into {childTransactions.Count} lines",
            SplitChildren = childTransactions,
            SplitPreviewLines = splitPreviews
        });

        SelectedTransaction.IsStaged = true;

        ClearSplitLines();
        IsPanelVisible = false;
        SelectedTransaction = null;

        Broker.Send(new ToastNotificationMessage($"Split into {childTransactions.Count} lines staged. Click 'Review Edits' to commit.", NotificationType.Success));
        await Task.CompletedTask;
    }

    [RelayCommand]
    private async Task RevertSplitAsync()
    {
        if (SelectedTransaction == null || !CanRevertSplit) return;

        int targetParentId = SelectedTransaction.ParentTransactionId ?? SelectedTransaction.Id;
        var parentRow = _rawTransactions.FirstOrDefault(r => r.Id == targetParentId) ?? SelectedTransaction;

        RemoveExistingStagedOperations(SelectedTransaction.Id);

        StagingViewModel.StagedCorrections.Add(new TransactionCorrectionRowViewModel
        {
            TransactionId = SelectedTransaction.Id,
            Date = SelectedTransaction.Date,
            OriginalMerchant = SelectedTransaction.SanitizedSource,
            NewPayee = SelectedTransaction.PayeeName,
            NewTag = SelectedTransaction.TagName,
            OriginalDebit = SelectedTransaction.Debit,
            CorrectedDebit = SelectedTransaction.Debit,
            OriginalCredit = SelectedTransaction.Credit,
            CorrectedCredit = SelectedTransaction.Credit,
            OperationType = StagedOperationType.RevertSplit,
            ActionSummary = "Revert Split"
        });

        parentRow.IsStaged = true;
        SelectedTransaction.IsStaged = true;

        ClearSplitLines();
        IsPanelVisible = false;
        SelectedTransaction = null;

        Broker.Send(new ToastNotificationMessage("Split revert staged. Click 'Review Edits' to commit.", NotificationType.Success));
        await Task.CompletedTask;
    }

    // =============================================================================
    // 13. COMMANDS: PAGINATION & IMPORT BATCH
    // =============================================================================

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
            var selectedBatchIds = BatchFilter.SelectedIds;
            if (selectedBatchIds.Count != 1)
            {
                Broker.Send(new ToastNotificationMessage("Select exactly one import batch to revert.", NotificationType.Warning));
                return;
            }

            await _orchestrator.RevertImportBatchAsync(selectedBatchIds[0]);

            _isInitializing = true;
            BatchFilter.ClearSilently();
            await LoadMasterDataAsync();
            _isInitializing = false;

            OnPropertyChanged(nameof(IsBatchSelected));
            NotifyFilterStateChanged();

            _currentOffset = 0;
            await RefreshGridAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    // =============================================================================
    // 14. INTERNAL EVENT HANDLERS & HELPERS
    // =============================================================================

    private void NotifyFilterStateChanged()
    {
        OnPropertyChanged(nameof(HasActiveFilters));
        OnPropertyChanged(nameof(ActiveFilterCount));
    }

    private void OnStagedCorrectionsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        StagedEditsCount = StagingViewModel.StagedCorrections.Count;

        // Sync draft row indicators (including Credit legs of staged Transfers)
        var stagedIds = new HashSet<long>();
        foreach (var correction in StagingViewModel.StagedCorrections)
        {
            stagedIds.Add(correction.TransactionId);
            if (correction.LinkedCreditTransactionId.HasValue)
            {
                stagedIds.Add(correction.LinkedCreditTransactionId.Value);
            }
        }

        foreach (var row in _rawTransactions)
        {
            row.IsStaged = stagedIds.Contains(row.Id);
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
        {
            StagingViewModel.StagedCorrections.Remove(item);
        }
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
                OperationType = StagedOperationType.Edit,
                ActionSummary = "Edit"
            });
        }
    }

    private void OnTransactionRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isUpdatingSelection || e.PropertyName != nameof(TransactionRowViewModel.IsSelected))
            return;

        _isUpdatingSelection = true;
        try
        {
            SelectedCount = _rawTransactions.Count(t => t.IsSelected);
            IsAllSelected = _rawTransactions.Count > 0 && SelectedCount == _rawTransactions.Count;
        }
        finally
        {
            _isUpdatingSelection = false;
        }
    }

    /// <summary>
    /// Triggered whenever any checkbox inside Account, Batch, Tag, or Payee filters is toggled.
    /// </summary>
    private void OnMultiSelectFilterChanged()
    {
        OnPropertyChanged(nameof(HasFilteredAccounts));
        OnPropertyChanged(nameof(IsBatchSelected));
        NotifyFilterStateChanged();

        if (_isInitializing) return;

        _currentOffset = 0;
        _ = RefreshGridAsync();
    }

    private void OnSplitLinePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SplitLineViewModel.SplitAmount)
            or nameof(SplitLineViewModel.SplitTag)
            or nameof(SplitLineViewModel.SplitPayee))
        {
            RecalculateSplitSummary();
        }
    }

    private void ClearSplitLines()
    {
        foreach (var line in SplitTransactions)
        {
            line.PropertyChanged -= OnSplitLinePropertyChanged;
        }
        SplitTransactions.Clear();
    }

    private void RecalculateSplitSummary()
    {
        SplitTargetAmount = SelectedTransaction == null
            ? 0m
            : (SelectedTransaction.Debit > 0 ? SelectedTransaction.Debit : SelectedTransaction.Credit);

        decimal allocated = 0m;
        int validLines = 0;
        bool allLinesValid = true;

        foreach (var line in SplitTransactions)
        {
            if (line.IsValid)
            {
                allocated += line.ParsedAmount;
                validLines++;
            }
            else
            {
                allLinesValid = false;
            }
        }

        SplitAllocatedAmount = allocated;
        SplitRemainingAmount = SplitTargetAmount - allocated;
        CanCommitSplit = allLinesValid && validLines >= 2 && Math.Abs(SplitRemainingAmount) <= 0.05m;

        SplitStatusColor = CanCommitSplit
            ? "#22C55E"                                       // Green: Balanced and ready
            : (SplitRemainingAmount < -0.05m ? "#EF4444"      // Red: Over-allocated
                                             : "#F59E0B");    // Amber: Remaining amount to allocate

        OnPropertyChanged(nameof(IsSplitMode));
        OnPropertyChanged(nameof(CanExecutePrimaryPanelAction));
    }

    /// <summary>
    /// Formats an Account into a readable label combining EntityName, AccountType, and masked Account/Card number.
    /// </summary>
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
        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();

        if (Interlocked.Exchange(ref _loadingOverlayCount, 0) > 0)
        {
            Broker.Send(new HideLoadingOverlayMessage());
        }

        StagingViewModel.StagedCorrections.CollectionChanged -= OnStagedCorrectionsChanged;

        foreach (var row in _rawTransactions)
            row.PropertyChanged -= OnTransactionRowPropertyChanged;

        ClearSplitLines();
        GC.SuppressFinalize(this);
    }
}

// =============================================================================
// 15. SUPPORTING VIEW MODELS
// =============================================================================

/// <summary>
/// Represents a single row in the Ledger DataGrid with priority-based status icon helpers.
/// </summary>
public partial class TransactionRowViewModel : ObservableObject
{
    private const ReviewFlags HighPriorityFlags =
        ReviewFlags.InvalidAmount | ReviewFlags.InvalidDate | ReviewFlags.InvalidDescription;

    private const ReviewFlags MediumPriorityFlags =
        ReviewFlags.MissingPayee | ReviewFlags.MissingTag;

    [ObservableProperty] private int _id;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isStaged;
    [ObservableProperty] private DateTime _date;
    [ObservableProperty] private string _accountName = string.Empty;
    [ObservableProperty] private string _sanitizedSource = string.Empty;
    [ObservableProperty] private string _rawDescription = string.Empty;
    [ObservableProperty] private string? _payeeName;
    [ObservableProperty] private string? _tagName;
    [ObservableProperty] private decimal _debit;
    [ObservableProperty] private decimal _credit;
    [ObservableProperty] private string? _rawAmountText;
    [ObservableProperty] private decimal _runningBalance;
    [ObservableProperty] private string? _memo;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSplitChild))]
    private int? _parentTransactionId;

    public bool IsSplitChild => ParentTransactionId.HasValue;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTransfer))]
    [NotifyPropertyChangedFor(nameof(StatusIcon))]
    [NotifyPropertyChangedFor(nameof(StatusColor))]
    [NotifyPropertyChangedFor(nameof(StatusTooltip))]
    private int? _linkedTransactionId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSplitParent))]
    [NotifyPropertyChangedFor(nameof(StatusDisplay))]
    [NotifyPropertyChangedFor(nameof(StatusIcon))]
    [NotifyPropertyChangedFor(nameof(StatusColor))]
    [NotifyPropertyChangedFor(nameof(StatusTooltip))]
    private ReviewFlags _reviewStatus;

    public bool IsSplitParent => ReviewStatus.HasFlag(ReviewFlags.IsSplitParent);
    public bool IsTransfer => LinkedTransactionId.HasValue;
    public string StatusDisplay => ReviewStatus == ReviewFlags.None ? "Clean" : ReviewStatus.ToString();

    public string StatusIcon
    {
        get
        {
            if ((ReviewStatus & HighPriorityFlags) != 0) return "⚠";
            if ((ReviewStatus & MediumPriorityFlags) != 0) return "⚑";
            if (IsTransfer) return "⇄";
            if (IsSplitParent) return "⑂";
            return "✓";
        }
    }

    public string StatusColor
    {
        get
        {
            if ((ReviewStatus & HighPriorityFlags) != 0) return "#EF4444";   // Red: High Priority Error
            if ((ReviewStatus & MediumPriorityFlags) != 0) return "#F59E0B"; // Amber: Missing Payee/Tag
            if (IsTransfer || IsSplitParent) return "#6366F1";               // Indigo: Linked Transfer / Split
            return "#22C55E";                                                // Green: Clean
        }
    }

    public string StatusTooltip
    {
        get
        {
            var notes = new List<string>();
            if (ReviewStatus.HasFlag(ReviewFlags.InvalidAmount)) notes.Add("Invalid Amount");
            if (ReviewStatus.HasFlag(ReviewFlags.InvalidDate)) notes.Add("Invalid Date");
            if (ReviewStatus.HasFlag(ReviewFlags.InvalidDescription)) notes.Add("Invalid Description");
            if (ReviewStatus.HasFlag(ReviewFlags.MissingPayee)) notes.Add("Missing Payee");
            if (ReviewStatus.HasFlag(ReviewFlags.MissingTag)) notes.Add("Missing Tag");
            if (IsSplitParent) notes.Add("Split Parent");
            if (IsTransfer) notes.Add("Linked Transfer");

            return notes.Count == 0 ? "Clean" : string.Join(" • ", notes);
        }
    }

    public static TransactionRowViewModel FromEntity(Transaction txn, string accountName, string? payeeName, string? tagName)
    {
        return new TransactionRowViewModel
        {
            Id = txn.Id,
            Date = txn.Date,
            AccountName = accountName,
            SanitizedSource = txn.Source,
            RawDescription = txn.Description,
            PayeeName = payeeName,
            TagName = tagName,
            Debit = txn.Debit,
            Credit = txn.Credit,
            ReviewStatus = txn.ReviewStatus,
            RawAmountText = txn.RawAmountText,
            RunningBalance = txn.RunningBalance,
            Memo = txn.Memo,
            ParentTransactionId = txn.ParentTransactionId,
            LinkedTransactionId = txn.LinkedTransactionId
        };
    }
}

// public class AccountFilterItem
// {
//     public int Id { get; set; }
//     public string DisplayName { get; set; } = string.Empty;
// }

// public class ImportBatchFilterItem
// {
//     public int Id { get; set; }
//     public string DisplayName { get; set; } = string.Empty;
// }

/// <summary>
/// Represents a single split allocation line inside the Slide-In Edit Panel.
/// </summary>

public partial class SplitLineViewModel : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LineHeader))]
    private int _lineNumber = 1;

    [ObservableProperty] private string _splitAmount = string.Empty;
    [ObservableProperty] private string _splitTag = string.Empty;
    [ObservableProperty] private string _splitPayee = string.Empty;

    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasAmountError))] private string? _amountError;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasTagError))] private string? _tagError;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasPayeeError))] private string? _payeeError;

    public string LineHeader => $"Split #{LineNumber}";
    public bool HasAmountError => !string.IsNullOrEmpty(AmountError);
    public bool HasTagError => !string.IsNullOrEmpty(TagError);
    public bool HasPayeeError => !string.IsNullOrEmpty(PayeeError);
    public bool IsValid => !HasAmountError && !HasTagError && !HasPayeeError;

    public decimal ParsedAmount { get; private set; }

    partial void OnSplitAmountChanged(string value) => Validate();
    partial void OnSplitTagChanged(string value) => Validate();
    partial void OnSplitPayeeChanged(string value) => Validate();

    public bool Validate()
    {
        bool wasValid = IsValid;

        var amountRes = InputValidator.ValidateDecimal(SplitAmount, "Split Amount", isRequired: true, min: 0m, maxDecimalPlaces: 2, allowZero: false);
        var tagRes = InputValidator.ValidateTaxonomyName(SplitTag, "Tag", isRequired: false);
        var payeeRes = InputValidator.ValidateTaxonomyName(SplitPayee, "Payee", isRequired: false);

        ParsedAmount = amountRes.IsValid ? amountRes.Value : 0m;
        AmountError = amountRes.ErrorMessage;
        TagError = tagRes.ErrorMessage;
        PayeeError = payeeRes.ErrorMessage;

        if (wasValid != IsValid)
        {
            OnPropertyChanged(nameof(IsValid));
        }

        return IsValid;
    }
}

public partial class MultiSelectFilterViewModel : ObservableObject
{
    private readonly string _defaultPlaceholder;
    private readonly Action _onSelectionChanged;
    private bool _isUpdating;

    public ObservableCollection<SelectableFilterOption> Options { get; } = new();

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private string _summaryText;

    [ObservableProperty]
    private bool _hasSelection;

    public MultiSelectFilterViewModel(string defaultPlaceholder, Action onSelectionChanged)
    {
        _defaultPlaceholder = defaultPlaceholder;
        _summaryText = defaultPlaceholder;
        _onSelectionChanged = onSelectionChanged;
    }

    public IReadOnlyList<int> SelectedIds => Options.Where(o => o.IsSelected).Select(o => o.Id).ToList();
    public int SelectedCount => Options.Count(o => o.IsSelected);

    partial void OnSearchQueryChanged(string value)
    {
        var query = value?.Trim() ?? string.Empty;
        foreach (var opt in Options)
        {
            opt.IsVisible = string.IsNullOrEmpty(query) ||
                            opt.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase);
        }
    }

    public void SetOptions(IEnumerable<(int Id, string DisplayName)> items)
    {
        var previouslySelected = SelectedIds.ToHashSet();

        foreach (var old in Options)
            old.PropertyChanged -= OnOptionPropertyChanged;

        Options.Clear();

        foreach (var (id, name) in items)
        {
            var option = new SelectableFilterOption
            {
                Id = id,
                DisplayName = name,
                IsSelected = previouslySelected.Contains(id)
            };
            option.PropertyChanged += OnOptionPropertyChanged;
            Options.Add(option);
        }

        SearchQuery = string.Empty;
        UpdateSummary();
    }

    [RelayCommand]
    public void ClearSelection()
    {
        if (!HasSelection && string.IsNullOrEmpty(SearchQuery)) return;

        _isUpdating = true;
        try
        {
            foreach (var opt in Options)
                opt.IsSelected = false;

            SearchQuery = string.Empty;
        }
        finally
        {
            _isUpdating = false;
        }

        UpdateSummary();
        _onSelectionChanged();
    }

    /// <summary>
    /// Clears selections silently without firing the change callback (used during Reset All Filters).
    /// </summary>
    public void ClearSilently()
    {
        _isUpdating = true;
        try
        {
            foreach (var opt in Options)
                opt.IsSelected = false;

            SearchQuery = string.Empty;
        }
        finally
        {
            _isUpdating = false;
        }

        UpdateSummary();
    }

    private void OnOptionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isUpdating || e.PropertyName != nameof(SelectableFilterOption.IsSelected))
            return;

        UpdateSummary();
        _onSelectionChanged();
    }

    private void UpdateSummary()
    {
        var selected = Options.Where(o => o.IsSelected).ToList();
        HasSelection = selected.Count > 0;

        SummaryText = selected.Count switch
        {
            0 => _defaultPlaceholder,
            1 => selected[0].DisplayName,
            _ => $"{selected.Count} selected"
        };
    }
}

public partial class SelectableFilterOption : ObservableObject
{
    public int Id { get; init; }
    public string DisplayName { get; init; } = string.Empty;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isVisible = true;
}

public partial class ColumnVisibilityViewModel : ObservableObject
{
    private bool _isUpdating;

    public ObservableCollection<ColumnToggleOption> Options { get; } = new();

    [ObservableProperty] private bool _isAllSelected = true;
    [ObservableProperty] private string _buttonText = "Columns";

    // Strongly-typed visibility flags for compiled DataGridColumn bindings
    [ObservableProperty] private bool _showDate = true;
    [ObservableProperty] private bool _showAccount = true;
    [ObservableProperty] private bool _showMerchant = true;
    [ObservableProperty] private bool _showPayee = true;
    [ObservableProperty] private bool _showTag = true;
    [ObservableProperty] private bool _showDebit = true;
    [ObservableProperty] private bool _showCredit = true;
    [ObservableProperty] private bool _showStatus = true;
    [ObservableProperty] private bool _showMemo = true;

    public ColumnVisibilityViewModel()
    {
        AddOption("Date", "Date", v => ShowDate = v);
        AddOption("Account", "Account", v => ShowAccount = v);
        AddOption("Merchant", "Merchant", v => ShowMerchant = v);
        AddOption("Payee", "Payee", v => ShowPayee = v);
        AddOption("Tag", "Tag", v => ShowTag = v);
        AddOption("Debit", "Debit", v => ShowDebit = v);
        AddOption("Credit", "Credit", v => ShowCredit = v);
        AddOption("Status", "Status", v => ShowStatus = v);
        AddOption("Memo", "Memo", v => ShowMemo = v);

        RestoreSavedState();
    }

    public void ResetToDefaults()
    {
        _isUpdating = true;
        try
        {
            foreach (var option in Options)
            {
                option.IsVisible = true;
                option.Apply(true);
            }

            IsAllSelected = true;
            UpdateButtonText();
        }
        finally
        {
            _isUpdating = false;
        }
    }

    private void AddOption(string key, string displayName, Action<bool> apply)
    {
        var option = new ColumnToggleOption(key, displayName, apply);
        option.PropertyChanged += OnOptionPropertyChanged;
        Options.Add(option);
    }

    private void RestoreSavedState()
    {
        var saved = LedgerColumnPreferencesStore.Load().Visibility;

        _isUpdating = true;
        try
        {
            foreach (var option in Options)
            {
                bool visible = !saved.TryGetValue(option.Key, out var storedValue) || storedValue;
                option.IsVisible = visible;
                option.Apply(visible);
            }

            IsAllSelected = Options.All(o => o.IsVisible);
            UpdateButtonText();
        }
        finally
        {
            _isUpdating = false;
        }
    }

    partial void OnIsAllSelectedChanged(bool value)
    {
        if (_isUpdating) return;

        _isUpdating = true;
        try
        {
            foreach (var option in Options)
            {
                option.IsVisible = value;
                option.Apply(value);
            }

            UpdateButtonText();
            LedgerColumnPreferencesStore.SaveVisibility(Options);
        }
        finally
        {
            _isUpdating = false;
        }
    }

    private void OnOptionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isUpdating || e.PropertyName != nameof(ColumnToggleOption.IsVisible) || sender is not ColumnToggleOption opt)
            return;

        _isUpdating = true;
        try
        {
            opt.Apply(opt.IsVisible);
            IsAllSelected = Options.All(o => o.IsVisible);
            UpdateButtonText();
            LedgerColumnPreferencesStore.SaveVisibility(Options);
        }
        finally
        {
            _isUpdating = false;
        }
    }

    private void UpdateButtonText()
    {
        int visibleCount = Options.Count(o => o.IsVisible);
        ButtonText = visibleCount == Options.Count
            ? "Columns"
            : $"Columns ({visibleCount}/{Options.Count})";
    }
}

public partial class ColumnToggleOption : ObservableObject
{
    public string Key { get; }
    public string DisplayName { get; }
    public Action<bool> Apply { get; }

    [ObservableProperty]
    private bool _isVisible = true;

    public ColumnToggleOption(string key, string displayName, Action<bool> apply)
    {
        Key = key;
        DisplayName = displayName;
        Apply = apply;
    }
}


