using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace IncomeExpenditureTracker.UI.TransactionReview;

/// <summary>
/// Reusable searchable multi-select checkbox flyout ViewModel used for Accounts, Tags, Payees, and Batches.
/// </summary>
public partial class MultiSelectFilterViewModel : ObservableObject, IDisposable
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

    public void Dispose()
    {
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