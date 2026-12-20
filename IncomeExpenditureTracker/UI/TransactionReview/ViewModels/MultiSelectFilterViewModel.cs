using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IncomeExpenditureTracker.UI.Shared;

namespace IncomeExpenditureTracker.UI.TransactionReview;

/// <summary>
/// Reusable searchable multi-select checkbox flyout ViewModel used for Accounts, Tags, Payees, and Batches.
/// Supports two modes:
/// 1. In-Memory Mode (default): Filters all loaded Options locally (ideal for small lists like Accounts).
/// 2. Server-Search Mode (via ConfigureServerSearch): Loads a capped window (e.g., 50 recent rows),
///    runs 250ms debounced SQLite queries on SearchQuery changes, and pins active selections to the top
///    so checked items are never lost across searches.
/// </summary>
public partial class MultiSelectFilterViewModel : ObservableObject, IDisposable
{
    private readonly string _defaultPlaceholder;
    private readonly Action _onSelectionChanged;

    // Authoritative map of checked items (Id -> DisplayName) that persists across server search pages.
    private readonly Dictionary<int, string> _selectedById = new();

    // Optional server-side search delegate and UI-thread marshaler.
    private Func<string, CancellationToken, Task<(IReadOnlyList<(int Id, string DisplayName)> Items, int TotalCount)>>? _serverSearchAsync;
    private Action<Action> _runOnUiThread = action => action();

    private readonly DebounceDispatcher _searchDebounce = new(250);
    private CancellationTokenSource? _activeSearchCts;
    private long _searchVersion;
    private bool _isUpdating;
    private bool _suppressSearchTrigger;
    private bool _isDisposed;

    public RangeObservableCollection<SelectableFilterOption> Options { get; } = new();

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string _summaryText;
    [ObservableProperty] private bool _hasSelection;
    [ObservableProperty] private bool _isSearching;

    /// <summary>Optional hint shown in the flyout footer (e.g., "Showing 50 of 1,420 — type to search").</summary>
    [ObservableProperty] private string _searchHintText = string.Empty;

    public bool IsServerSearchEnabled => _serverSearchAsync != null;

    public MultiSelectFilterViewModel(string defaultPlaceholder, Action onSelectionChanged)
    {
        _defaultPlaceholder = defaultPlaceholder;
        _summaryText = defaultPlaceholder;
        _onSelectionChanged = onSelectionChanged ?? throw new ArgumentNullException(nameof(onSelectionChanged));
    }

    /// <summary>
    /// Opts this filter into debounced server-side search (e.g., for Import Batches, Payees, or Tags).
    /// </summary>
    public void ConfigureServerSearch(
        Func<string, CancellationToken, Task<(IReadOnlyList<(int Id, string DisplayName)> Items, int TotalCount)>> serverSearchAsync,
        Action<Action> runOnUiThread)
    {
        _serverSearchAsync = serverSearchAsync ?? throw new ArgumentNullException(nameof(serverSearchAsync));
        _runOnUiThread = runOnUiThread ?? throw new ArgumentNullException(nameof(runOnUiThread));
        OnPropertyChanged(nameof(IsServerSearchEnabled));
    }

    public IReadOnlyList<int> SelectedIds => _selectedById.Keys.ToList();
    public int SelectedCount => _selectedById.Count;

    partial void OnSearchQueryChanged(string value)
    {
        if (_suppressSearchTrigger || _isDisposed) return;

        var query = value?.Trim() ?? string.Empty;

        // Mode 1: In-memory visibility toggle
        if (_serverSearchAsync == null)
        {
            foreach (var opt in Options)
            {
                opt.IsVisible = string.IsNullOrEmpty(query) ||
                                opt.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase);
            }
            return;
        }

        // Mode 2: Debounced server-side SQLite search with latest-request ownership
        _searchDebounce.DebounceAsync(async _ => await ExecuteServerSearchAsync(query));
    }

    /// <summary>
    /// Populates options for in-memory filters (prunes selections no longer in the dataset)
    /// or seeds the initial top-N window for server-searched filters.
    /// </summary>
    public void SetOptions(IEnumerable<(int Id, string DisplayName)> items, int? totalCount = null)
    {
        var itemList = items.ToList();

        // In in-memory mode, items is the complete authoritative list, so prune deleted IDs.
        if (_serverSearchAsync == null)
        {
            var validIds = itemList.Select(i => i.Id).ToHashSet();
            foreach (var staleId in _selectedById.Keys.Where(id => !validIds.Contains(id)).ToList())
                _selectedById.Remove(staleId);
        }

        ApplyOptionList(itemList, totalCount);

        _suppressSearchTrigger = true;
        try { SearchQuery = string.Empty; }
        finally { _suppressSearchTrigger = false; }

        UpdateSummary();
    }

    private async Task ExecuteServerSearchAsync(string query)
    {
        if (_isDisposed || _serverSearchAsync == null) return;

        long version = Interlocked.Increment(ref _searchVersion);
        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _activeSearchCts, cts);
        try { previous?.Cancel(); } catch (ObjectDisposedException) { }
        var token = cts.Token;

        _runOnUiThread(() => { if (!_isDisposed) IsSearching = true; });
        try
        {
            var (items, totalCount) = await _serverSearchAsync(query, token);
            if (token.IsCancellationRequested || version != Volatile.Read(ref _searchVersion) || _isDisposed)
                return;

            _runOnUiThread(() =>
            {
                if (token.IsCancellationRequested || version != Volatile.Read(ref _searchVersion) || _isDisposed)
                    return;

                ApplyOptionList(items, totalCount);
            });
        }
        catch (OperationCanceledException) { }
        finally
        {
            Interlocked.CompareExchange(ref _activeSearchCts, null, cts);
            cts.Dispose();

            if (version == Volatile.Read(ref _searchVersion))
                _runOnUiThread(() => { if (!_isDisposed) IsSearching = false; });
        }
    }

    /// <summary>
    /// Rebuilds the visible Options list in a single Reset notification,
    /// pinning any currently selected items to the top in server-search mode.
    /// </summary>
    private void ApplyOptionList(IReadOnlyList<(int Id, string DisplayName)> items, int? totalCount)
    {
        foreach (var old in Options)
            old.PropertyChanged -= OnOptionPropertyChanged;

        var nextOptions = new List<SelectableFilterOption>(items.Count + _selectedById.Count);
        var addedIds = new HashSet<int>();

        // Pin active selections at the top when running in server-search mode
        // so checked items remain visible and uncheckable even if outside the current search results.
        if (_serverSearchAsync != null && _selectedById.Count > 0)
        {
            foreach (var kvp in _selectedById)
            {
                var pinned = new SelectableFilterOption
                {
                    Id = kvp.Key,
                    DisplayName = kvp.Value,
                    IsSelected = true
                };
                pinned.PropertyChanged += OnOptionPropertyChanged;
                nextOptions.Add(pinned);
                addedIds.Add(kvp.Key);
            }
        }

        foreach (var (id, name) in items)
        {
            if (!addedIds.Add(id)) continue;

            var option = new SelectableFilterOption
            {
                Id = id,
                DisplayName = name,
                IsSelected = _selectedById.ContainsKey(id)
            };
            option.PropertyChanged += OnOptionPropertyChanged;
            nextOptions.Add(option);
        }

        Options.ReplaceAll(nextOptions);

        SearchHintText = (totalCount.HasValue && totalCount.Value > items.Count)
            ? $"Showing {items.Count:N0} of {totalCount.Value:N0} — type to search"
            : string.Empty;
    }

    [RelayCommand]
    public void ClearSelection()
    {
        if (!HasSelection && string.IsNullOrEmpty(SearchQuery)) return;

        bool hadQuery = !string.IsNullOrEmpty(SearchQuery);

        _isUpdating = true;
        _suppressSearchTrigger = true;
        try
        {
            _selectedById.Clear();
            foreach (var opt in Options)
            {
                opt.IsSelected = false;
                opt.IsVisible = true;
            }

            SearchQuery = string.Empty;
        }
        finally
        {
            _suppressSearchTrigger = false;
            _isUpdating = false;
        }

        UpdateSummary();
        _onSelectionChanged();

        // Reload default top-N list if a server search query was active
        if (hadQuery && _serverSearchAsync != null)
            _ = ExecuteServerSearchAsync(string.Empty);
    }

    /// <summary>
    /// Clears selections silently without firing the change callback (used during Reset All Filters).
    /// </summary>
    public void ClearSilently()
    {
        _isUpdating = true;
        _suppressSearchTrigger = true;
        try
        {
            _selectedById.Clear();
            foreach (var opt in Options)
            {
                opt.IsSelected = false;
                opt.IsVisible = true;
            }

            SearchQuery = string.Empty;
        }
        finally
        {
            _suppressSearchTrigger = false;
            _isUpdating = false;
        }

        UpdateSummary();
    }

    private void OnOptionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isUpdating || e.PropertyName != nameof(SelectableFilterOption.IsSelected))
            return;

        if (sender is SelectableFilterOption opt)
        {
            if (opt.IsSelected)
                _selectedById[opt.Id] = opt.DisplayName;
            else
                _selectedById.Remove(opt.Id);
        }

        UpdateSummary();
        _onSelectionChanged();
    }

    private void UpdateSummary()
    {
        HasSelection = _selectedById.Count > 0;

        SummaryText = _selectedById.Count switch
        {
            0 => _defaultPlaceholder,
            1 => _selectedById.Values.First(),
            _ => $"{_selectedById.Count} selected"
        };
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        _searchDebounce.Dispose();
        var active = Interlocked.Exchange(ref _activeSearchCts, null);
        try { active?.Cancel(); } catch (ObjectDisposedException) { }

        foreach (var opt in Options)
            opt.PropertyChanged -= OnOptionPropertyChanged;

        GC.SuppressFinalize(this);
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