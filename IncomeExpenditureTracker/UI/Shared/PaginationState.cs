using System;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace IncomeExpenditureTracker.UI.Shared;

/// <summary>
/// Encapsulates server-side pagination state (offset, page size, total count, and button enablement)
/// for a single paginated grid tab. Keeps DataTaxonomyViewModel lean and DRY.
/// </summary>
public sealed partial class PaginationState : ObservableObject
{
    public ObservableCollection<int> PageSizeOptions { get; } = new() { 50, 100, 200 };

    private readonly Action _onPageSizeChanged;

    [ObservableProperty] private int _pageSize = 50;
    [ObservableProperty] private int _offset = 0;
    [ObservableProperty] private int _totalCount = 0;
    [ObservableProperty] private string _pageInfo = "Showing 0 records";
    [ObservableProperty] private bool _canGoPrevious = false;
    [ObservableProperty] private bool _canGoNext = false;

    public PaginationState(Action onPageSizeChanged)
    {
        _onPageSizeChanged = onPageSizeChanged ?? throw new ArgumentNullException(nameof(onPageSizeChanged));
    }

    /// <summary>
    /// Clamps invalid page sizes, resets to page 1, and triggers a fresh SQLite query.
    /// </summary>
    partial void OnPageSizeChanged(int value)
    {
        if (!PageSizeOptions.Contains(value))
        {
            PageSize = 50;
            return;
        }

        Offset = 0;
        _onPageSizeChanged();
    }

    /// <summary>Resets pagination to page 1 (called whenever search text or filters change).</summary>
    public void ResetToFirstPage() => Offset = 0;

    /// <summary>Updates UI summary text and Prev/Next button states after a page fetch completes.</summary>
    public void Update(int loadedCount, int totalCount)
    {
        TotalCount = Math.Max(0, totalCount);

        if (TotalCount == 0 || loadedCount == 0)
        {
            PageInfo = "Showing 0 records";
        }
        else
        {
            int start = Offset + 1;
            int end = Math.Min(Offset + loadedCount, TotalCount);
            PageInfo = $"Showing {start:N0}–{end:N0} of {TotalCount:N0}";
        }

        CanGoPrevious = Offset > 0;
        CanGoNext = (Offset + PageSize) < TotalCount;
    }
}