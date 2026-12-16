using System;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IncomeExpenditureTracker.Models;
using IncomeExpenditureTracker.UI.Shared;

namespace IncomeExpenditureTracker.UI.TransactionReview;

/// <summary>
/// Owns Zone 1 (Top Action & Filter Bar): debounced search & multi-select filters,
/// date range, triage toggle, cross-page sort controls, grouping, balance pills, and collapsible bar state.
/// </summary>
public partial class LedgerFilterBarViewModel : ObservableObject, IDisposable
{
    private const int SearchDebounceMs = 300;
    private const int MultiSelectDebounceMs = 200;

    private readonly Action _onFiltersChanged;
    private readonly Action<string> _onGroupByChanged;
    private readonly Action<Action> _runOnUiThread;

    private CancellationTokenSource? _debounceCts;
    private bool _suppressNotifications;
    private bool _isDisposed;

    // =========================================================================
    // FILTER & SEARCH PROPERTIES
    // =========================================================================

    /// <summary>When enabled, filters the ledger to show only transactions with ReviewStatus != 0 (excluding Split Parents).</summary>
    [ObservableProperty] private bool _isTriageMode = false;
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private DateTimeOffset? _startDate = null;
    [ObservableProperty] private DateTimeOffset? _endDate = null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDateRangeError))]
    private string? _dateRangeError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSearchError))]
    private string? _searchError;

    public bool HasDateRangeError => !string.IsNullOrEmpty(DateRangeError);
    public bool HasSearchError => !string.IsNullOrEmpty(SearchError);

    public MultiSelectFilterViewModel AccountFilter { get; }
    public MultiSelectFilterViewModel BatchFilter { get; }
    public MultiSelectFilterViewModel TagFilter { get; }
    public MultiSelectFilterViewModel PayeeFilter { get; }

    public bool HasFilteredAccounts => AccountFilter.SelectedCount > 0;

    /// <summary>Controls visibility of the destructive "Revert Batch" button (enabled only when 1 batch is selected).</summary>
    public bool IsBatchSelected => BatchFilter.SelectedCount == 1;

    /// <summary>Controls visibility of the "Reset Filters" button in the top action bar.</summary>
    public bool HasActiveFilters =>
        IsTriageMode ||
        !string.IsNullOrWhiteSpace(SearchText) ||
        StartDate.HasValue ||
        EndDate.HasValue ||
        AccountFilter.HasSelection ||
        BatchFilter.HasSelection ||
        TagFilter.HasSelection ||
        PayeeFilter.HasSelection ||
        SelectedTypeFilter != "All";

    /// <summary>
    /// True when a filter that can match inside split children is active,
    /// telling the grid to auto-expand matching Split Parents.
    /// </summary>
    public bool HasChildLevelFilters =>
        IsTriageMode ||
        TagFilter.HasSelection ||
        PayeeFilter.HasSelection ||
        !string.IsNullOrWhiteSpace(SearchText);

    /// <summary>Controls whether Zone 1 shows the full filter panel (true) or compact strip (false).</summary>
    [ObservableProperty] private bool _isActionBarExpanded = true;

    /// <summary>Count of active filter dimensions shown as a badge when the action bar is collapsed.</summary>
    public int ActiveFilterCount =>
        (IsTriageMode ? 1 : 0) +
        (!string.IsNullOrWhiteSpace(SearchText) ? 1 : 0) +
        (StartDate.HasValue ? 1 : 0) +
        (EndDate.HasValue ? 1 : 0) +
        (AccountFilter.HasSelection ? 1 : 0) +
        (BatchFilter.HasSelection ? 1 : 0) +
        (TagFilter.HasSelection ? 1 : 0) +
        (PayeeFilter.HasSelection ? 1 : 0) +
        (SelectedTypeFilter != "All" ? 1 : 0);

    // =========================================================================
    // BALANCE PILLS, GROUPING & CROSS-PAGE SORTING
    // =========================================================================

    [ObservableProperty] private decimal _totalGlobalBalance = 0m;
    [ObservableProperty] private decimal _filteredAccountBalance = 0m;

    public ObservableCollection<string> GroupByOptions { get; } = new() { "None", "Date", "Payee", "Account" };
    [ObservableProperty] private string _selectedGroupBy = "None";

    public ObservableCollection<string> SortByOptions { get; } = new() { "Date", "Debit", "Credit" };
    [ObservableProperty] private string _selectedSortBy = "Date";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SortDirectionIcon))]
    [NotifyPropertyChangedFor(nameof(SortDirectionTooltip))]
    private bool _isSortDescending = true;

    public string SortDirectionIcon => IsSortDescending ? "↓" : "↑";
    public string SortDirectionTooltip => IsSortDescending
        ? "Descending (Newest / High to Low)"
        : "Ascending (Oldest / Low to High)";

    public ObservableCollection<string> TypeFilterOptions { get; } = new() { "All", "Splits", "Transfers" };
    [ObservableProperty] private string _selectedTypeFilter = "All";

    // =========================================================================
    // CONSTRUCTOR
    // =========================================================================

    public LedgerFilterBarViewModel(
        Action onFiltersChanged,
        Action<string> onGroupByChanged,
        Action<Action> runOnUiThread)
    {
        _onFiltersChanged = onFiltersChanged ?? throw new ArgumentNullException(nameof(onFiltersChanged));
        _onGroupByChanged = onGroupByChanged ?? throw new ArgumentNullException(nameof(onGroupByChanged));
        _runOnUiThread = runOnUiThread ?? throw new ArgumentNullException(nameof(runOnUiThread));

        AccountFilter = new MultiSelectFilterViewModel("All Accounts", OnMultiSelectFilterChanged);
        BatchFilter = new MultiSelectFilterViewModel("All Batches", OnMultiSelectFilterChanged);
        TagFilter = new MultiSelectFilterViewModel("All Tags", OnMultiSelectFilterChanged);
        PayeeFilter = new MultiSelectFilterViewModel("All Payees", OnMultiSelectFilterChanged);
    }

    /// <summary>Temporarily mutes automatic grid reloads during startup or bulk filter resets.</summary>
    public void SetSuppressNotifications(bool suppress) => _suppressNotifications = suppress;

    /// <summary>Builds the immutable SQLite filter struct for the current bar state.</summary>
    public TransactionFilterArgs BuildFilterArgs(int limit, int offset)
    {
        var batchIds = BatchFilter.SelectedIds;
        var accountIds = AccountFilter.SelectedIds;
        var tagIds = TagFilter.SelectedIds;
        var payeeIds = PayeeFilter.SelectedIds;
        var typeFilter = SelectedTypeFilter switch
        {
            "Splits" => TransactionTypeFilter.SplitsOnly,
            "Transfers" => TransactionTypeFilter.TransfersOnly,
            _ => TransactionTypeFilter.All
        };

        return new TransactionFilterArgs(
            BatchIds: batchIds.Count > 0 ? batchIds : null,
            AccountIds: accountIds.Count > 0 ? accountIds : null,
            TagIds: tagIds.Count > 0 ? tagIds : null,
            PayeeIds: payeeIds.Count > 0 ? payeeIds : null,
            SearchText: string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim(),
            IsTriageMode: IsTriageMode,
            DateFrom: StartDate?.DateTime,
            DateTo: EndDate?.DateTime,
            SortBy: SelectedSortBy,
            TypeFilter: typeFilter,
            SortDescending: IsSortDescending,
            Limit: limit,
            Offset: offset);
    }

    public void NotifySelectionStates()
    {
        OnPropertyChanged(nameof(HasFilteredAccounts));
        OnPropertyChanged(nameof(IsBatchSelected));
        NotifyFilterStateChanged();
    }

    // =========================================================================
    // CHANGE HOOKS & COMMANDS
    // =========================================================================

    partial void OnSelectedTypeFilterChanged(string value)
    {
        NotifyFilterStateChanged();
        if (_suppressNotifications) return;
        TriggerImmediateFilterChange();
    }

    partial void OnStartDateChanged(DateTimeOffset? value)
    {
        NotifyFilterStateChanged();
        var check = InputValidator.ValidateDateRange(StartDate, EndDate);
        DateRangeError = check.ErrorMessage;
        if (_suppressNotifications || !check.IsValid) return;
        TriggerImmediateFilterChange();
    }

    partial void OnEndDateChanged(DateTimeOffset? value)
    {
        NotifyFilterStateChanged();
        var check = InputValidator.ValidateDateRange(StartDate, EndDate);
        DateRangeError = check.ErrorMessage;
        if (_suppressNotifications || !check.IsValid) return;
        TriggerImmediateFilterChange();
    }

    partial void OnSelectedSortByChanged(string value)
    {
        if (_suppressNotifications) return;
        TriggerImmediateFilterChange();
    }

    partial void OnSelectedGroupByChanged(string value)
    {
        _onGroupByChanged(value);
    }

    partial void OnSearchTextChanged(string value)
    {
        NotifyFilterStateChanged();
        var check = InputValidator.ValidateSearchQuery(value);
        SearchError = check.ErrorMessage;
        if (_suppressNotifications || !check.IsValid) return;

        ScheduleDebouncedFilterChange(SearchDebounceMs);
    }

    [RelayCommand]
    private void ToggleActionBar() => IsActionBarExpanded = !IsActionBarExpanded;

    [RelayCommand]
    private void ToggleTriageMode()
    {
        NotifyFilterStateChanged();
        if (!_suppressNotifications)
            TriggerImmediateFilterChange();
    }

    [RelayCommand]
    private void ToggleSortDirection()
    {
        IsSortDescending = !IsSortDescending;
        if (!_suppressNotifications)
            TriggerImmediateFilterChange();
    }

    [RelayCommand]
    private void Search()
    {
        if (!HasSearchError)
            TriggerImmediateFilterChange();
    }

    [RelayCommand]
    public void ClearFilters()
    {
        CancelPendingDebounce();

        _suppressNotifications = true;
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
            SelectedTypeFilter = "All";
            IsSortDescending = true;
            DateRangeError = null;
            SearchError = null;
        }
        finally
        {
            _suppressNotifications = false;
            NotifySelectionStates();
        }

        _onFiltersChanged();
    }

    private void OnMultiSelectFilterChanged()
    {
        NotifySelectionStates();
        if (!_suppressNotifications)
            ScheduleDebouncedFilterChange(MultiSelectDebounceMs);
    }

    private void TriggerImmediateFilterChange()
    {
        CancelPendingDebounce();
        _onFiltersChanged();
    }

    private void CancelPendingDebounce()
    {
        var previous = Interlocked.Exchange(ref _debounceCts, null);
        try { previous?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void ScheduleDebouncedFilterChange(int delayMs)
    {
        if (_isDisposed) return;

        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _debounceCts, cts);
        try { previous?.Cancel(); } catch (ObjectDisposedException) { }

        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token);
                if (!token.IsCancellationRequested && !_isDisposed)
                {
                    _runOnUiThread(() => _onFiltersChanged());
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                Interlocked.CompareExchange(ref _debounceCts, null, cts);
                cts.Dispose();
            }
        }, CancellationToken.None);
    }

    private void NotifyFilterStateChanged()
    {
        OnPropertyChanged(nameof(HasActiveFilters));
        OnPropertyChanged(nameof(ActiveFilterCount));
    }

    public void Dispose()
    {
        _isDisposed = true;
        CancelPendingDebounce();
        AccountFilter.Dispose();
        BatchFilter.Dispose();
        TagFilter.Dispose();
        PayeeFilter.Dispose();
        GC.SuppressFinalize(this);
    }
}