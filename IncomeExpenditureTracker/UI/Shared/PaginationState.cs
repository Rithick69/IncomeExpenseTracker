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
    [ObservableProperty] private int _currentPage = 1;
    [ObservableProperty] private int _totalPages = 1;
    [ObservableProperty] private string _pageInfo = "0 records";
    [ObservableProperty] private string _recordCountText = "0 records";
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

    /// <summary>Updates UI page summary text and Prev/Next button states after a page fetch completes.</summary>
    public void Update(int loadedCount, int totalCount)
    {
        TotalCount = Math.Max(0, totalCount);
        string unit = TotalCount == 1 ? "record" : "records";
        RecordCountText = $"{TotalCount:N0} {unit}";

        if (TotalCount == 0 || loadedCount == 0)
        {
            CurrentPage = 1;
            TotalPages = 1;
            PageInfo = "0 records";
        }
        else
        {
            TotalPages = Math.Max(1, (int)Math.Ceiling((double)TotalCount / PageSize));
            CurrentPage = Math.Clamp((Offset / PageSize) + 1, 1, TotalPages);
            PageInfo = $"Page {CurrentPage:N0} of {TotalPages:N0} • {RecordCountText}";
        }

        CanGoPrevious = Offset > 0;
        CanGoNext = (Offset + PageSize) < TotalCount;
    }
}