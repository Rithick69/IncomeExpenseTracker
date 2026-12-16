using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using IncomeExpenditureTracker.UI.Shared;

namespace IncomeExpenditureTracker.UI.TransactionReview;

/// <summary>
/// Code-behind for TransactionReviewView.
/// Handles column layout persistence, Scroll-to-Top tracking, and UI input guards.
/// </summary>
public partial class TransactionReviewView : UserControl
{
    private ScrollBar? _verticalScrollBar;
    private bool _isRestoringColumnOrder;
    private double? _lastAutoMemoWidth;
    private readonly Dictionary<string, DataGridLength> _initialColumnWidths = new(StringComparer.OrdinalIgnoreCase);

    private const double ScrollToTopThreshold = 120.0;
    private const double DefaultMemoMinWidth = 160.0;
    private const double FallbackBorderAllowance = 2.0;

    private bool _isMemoAdjustPending;

    public TransactionReviewView()
    {
        InitializeComponent();
        CaptureInitialColumnWidths();
    }

    public static readonly AttachedProperty<string?> ColumnKeyProperty =
        AvaloniaProperty.RegisterAttached<TransactionReviewView, DataGridColumn, string?>("ColumnKey");

    public static string? GetColumnKey(DataGridColumn column) => column.GetValue(ColumnKeyProperty);
    public static void SetColumnKey(DataGridColumn column, string? value) => column.SetValue(ColumnKeyProperty, value);

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        UiInputGuards.PreventUnfocusedComboBoxWheel(this);
        AddHandler(PointerPressedEvent, OnRootPointerPressed, RoutingStrategies.Tunnel);
        LedgerDataGrid.AddHandler(PointerReleasedEvent, OnLedgerDataGridPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        RestoreColumnDisplayOrder();
        AttachVerticalScrollBar();
        AttachColumnVisibilityTracking();
        ScheduleMemoAutoFill();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        RemoveHandler(PointerPressedEvent, OnRootPointerPressed);
        LedgerDataGrid.RemoveHandler(PointerReleasedEvent, OnLedgerDataGridPointerReleased);
        UiInputGuards.DetachUnfocusedComboBoxWheel(this);
        DetachVerticalScrollBar();
        DetachColumnVisibilityTracking();
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// Clears the DataGrid row highlight whenever the user clicks outside the grid
    /// (e.g., filter bar, edit panel, or pagination footer).
    /// </summary>
    private void OnRootPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (LedgerDataGrid == null || LedgerDataGrid.SelectedItem == null)
            return;

        if (e.Source is Visual visual &&
            (ReferenceEquals(visual, LedgerDataGrid) || visual.FindAncestorOfType<DataGrid>() == LedgerDataGrid))
        {
            return;
        }

        LedgerDataGrid.SelectedItem = null;
    }

    /// <summary>
    /// Tags recycled DataGridRows with CSS classes so split children get a subtle surface tint
    /// and the last child closes the Indigo L-border across the full width of the grid.
    /// </summary>
    private void OnGridLoadingRow(object? sender, DataGridRowEventArgs e)
    {
        if (e.Row.DataContext is TransactionRowViewModel row)
        {
            e.Row.Classes.Set("SplitChild", row.IsChildRow);
            e.Row.Classes.Set("LastSplitChild", row.IsLastChildRow);
        }
    }

    private void OnGridUnloadingRow(object? sender, DataGridRowEventArgs e)
    {
        e.Row.Classes.Set("SplitChild", false);
        e.Row.Classes.Set("LastSplitChild", false);
    }

    // =========================================================================
    // COLUMN DISPLAY ORDER PERSISTENCE (WITH FIXED LEADING ACTION COLUMNS)
    // =========================================================================

    private void OnColumnReordered(object? sender, DataGridColumnEventArgs e)
    {
        if (_isRestoringColumnOrder) return;

        // Keep fixed leading action columns (Select, Edit, Split Expander) pinned on the left.
        int fixedPrefixCount = LedgerDataGrid.Columns.Count(c => string.IsNullOrWhiteSpace(GetColumnKey(c)));
        if (e.Column != null && !string.IsNullOrWhiteSpace(GetColumnKey(e.Column)) && e.Column.DisplayIndex < fixedPrefixCount)
        {
            _isRestoringColumnOrder = true;
            try
            {
                e.Column.DisplayIndex = fixedPrefixCount;
            }
            finally
            {
                _isRestoringColumnOrder = false;
            }
        }

        var orderedKeys = LedgerDataGrid.Columns
            .OrderBy(c => c.DisplayIndex)
            .Select(GetColumnKey)
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Cast<string>()
            .ToList();

        if (orderedKeys.Count > 0)
        {
            LedgerColumnPreferencesStore.SaveDisplayOrder(orderedKeys);
        }
    }

    private void OnResetColumnLayoutClicked(object? sender, RoutedEventArgs e)
    {
        LedgerColumnPreferencesStore.Reset();

        if (DataContext is TransactionReviewViewModel vm)
        {
            vm.ColumnVisibility.ResetToDefaults();
        }

        ResetColumnDisplayOrder();
        ResetColumnWidths();
        Dispatcher.UIThread.Post(ScheduleMemoAutoFill, DispatcherPriority.Loaded);
    }

    private void RestoreColumnDisplayOrder()
    {
        var savedOrder = LedgerColumnPreferencesStore.Load().DisplayOrder;
        if (savedOrder.Count == 0 || LedgerDataGrid.Columns.Count == 0)
            return;

        // Unkeyed leading action columns (Select, Edit, Split Expander) stay pinned at 0..fixedColumns.Count-1.
        var fixedColumns = new List<DataGridColumn>();
        var columnsByKey = new Dictionary<string, DataGridColumn>(StringComparer.OrdinalIgnoreCase);

        foreach (var col in LedgerDataGrid.Columns)
        {
            var key = GetColumnKey(col);
            if (string.IsNullOrWhiteSpace(key))
                fixedColumns.Add(col);
            else
                columnsByKey[key] = col;
        }

        var orderedDataColumns = new List<DataGridColumn>();
        var placed = new HashSet<DataGridColumn>();

        foreach (var key in savedOrder)
        {
            if (columnsByKey.TryGetValue(key, out var col) && placed.Add(col))
                orderedDataColumns.Add(col);
        }

        foreach (var col in LedgerDataGrid.Columns)
        {
            if (!string.IsNullOrWhiteSpace(GetColumnKey(col)) && placed.Add(col))
                orderedDataColumns.Add(col);
        }

        _isRestoringColumnOrder = true;
        try
        {
            for (int i = 0; i < fixedColumns.Count; i++)
            {
                if (fixedColumns[i].DisplayIndex != i)
                    fixedColumns[i].DisplayIndex = i;
            }

            int offset = fixedColumns.Count;
            for (int i = 0; i < orderedDataColumns.Count; i++)
            {
                int targetIndex = offset + i;
                if (orderedDataColumns[i].DisplayIndex != targetIndex)
                    orderedDataColumns[i].DisplayIndex = targetIndex;
            }
        }
        finally
        {
            _isRestoringColumnOrder = false;
        }
    }

    private void ResetColumnDisplayOrder()
    {
        _isRestoringColumnOrder = true;
        try
        {
            for (int i = 0; i < LedgerDataGrid.Columns.Count; i++)
            {
                if (LedgerDataGrid.Columns[i].DisplayIndex != i)
                    LedgerDataGrid.Columns[i].DisplayIndex = i;
            }
        }
        finally
        {
            _isRestoringColumnOrder = false;
        }
    }

    // =========================================================================
    // COLUMN WIDTH SNAPSHOT, RESET & VIEWPORT AUTO-FILL
    // =========================================================================

    private void CaptureInitialColumnWidths()
    {
        if (_initialColumnWidths.Count > 0 || LedgerDataGrid == null)
            return;

        foreach (var column in LedgerDataGrid.Columns)
        {
            var key = GetColumnKey(column);
            if (!string.IsNullOrWhiteSpace(key))
            {
                _initialColumnWidths[key] = column.Width;
            }
        }
    }

    private void ResetColumnWidths()
    {
        if (LedgerDataGrid == null)
            return;

        _lastAutoMemoWidth = null;

        foreach (var column in LedgerDataGrid.Columns)
        {
            var key = GetColumnKey(column);
            if (!string.IsNullOrWhiteSpace(key) && _initialColumnWidths.TryGetValue(key, out var initialWidth))
            {
                column.Width = initialWidth;
            }
        }
    }

    private void OnLedgerDataGridSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) < 1.0)
            return;

        Dispatcher.UIThread.Post(ScheduleMemoAutoFill, DispatcherPriority.Loaded);
    }

    private void OnLedgerDataGridPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Source is Visual visual && visual.FindAncestorOfType<DataGridColumnHeader>() != null)
        {
            Dispatcher.UIThread.Post(ScheduleMemoAutoFill, DispatcherPriority.Loaded);
        }
    }

    private void AdjustMemoColumnToFillViewport()
    {
        if (LedgerDataGrid == null)
            return;

        var memoColumn = LedgerDataGrid.Columns
            .FirstOrDefault(c => string.Equals(GetColumnKey(c), "Memo", StringComparison.OrdinalIgnoreCase));

        if (memoColumn is null || !memoColumn.IsVisible)
            return;

        var rowsPresenter = LedgerDataGrid
            .GetVisualDescendants()
            .OfType<DataGridRowsPresenter>()
            .FirstOrDefault();

        double viewportWidth;
        if (rowsPresenter is { Bounds.Width: > 0 })
        {
            viewportWidth = rowsPresenter.Bounds.Width;
        }
        else
        {
            double scrollbarWidth = (_verticalScrollBar is { IsVisible: true } && _verticalScrollBar.Maximum > 0)
                ? Math.Max(_verticalScrollBar.Bounds.Width, 16.0)
                : 0.0;
            viewportWidth = LedgerDataGrid.Bounds.Width - scrollbarWidth - FallbackBorderAllowance;
        }

        if (viewportWidth <= 0)
            return;

        double otherVisibleWidth = LedgerDataGrid.Columns
            .Where(c => !ReferenceEquals(c, memoColumn) && c.IsVisible)
            .Sum(c => c.ActualWidth > 0 ? c.ActualWidth : (c.Width.IsAbsolute ? c.Width.Value : c.MinWidth));

        double availableForMemo = Math.Floor(viewportWidth - otherVisibleWidth);
        double targetWidth = Math.Max(DefaultMemoMinWidth, availableForMemo);

        // Prevent dragging Memo's right edge left to expose Avalonia's empty filler column.
        memoColumn.MinWidth = targetWidth;

        double currentMemoWidth = memoColumn.ActualWidth > 0 ? memoColumn.ActualWidth : memoColumn.Width.Value;
        bool isUserWidened = _lastAutoMemoWidth.HasValue && currentMemoWidth > _lastAutoMemoWidth.Value + 1.0;

        // Fit cleanly to the viewport unless the user explicitly dragged Memo wider.
        if (!isUserWidened && Math.Abs(targetWidth - currentMemoWidth) >= 1.0)
        {
            memoColumn.Width = new DataGridLength(targetWidth, DataGridLengthUnitType.Pixel);
            _lastAutoMemoWidth = targetWidth;
        }
        else if (targetWidth > currentMemoWidth + 1.0)
        {
            memoColumn.Width = new DataGridLength(targetWidth, DataGridLengthUnitType.Pixel);
            _lastAutoMemoWidth = targetWidth;
        }
    }

    // =========================================================================
    // ROW DOUBLE-TAP (GUARDS AGAINST INTERACTIVE CELL CONTROLS)
    // =========================================================================

    private void OnRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        // Ignore double-taps originating on row checkboxes or the dedicated Split Expander button.
        if (UiInputGuards.IsInteractiveChildSource(e.Source))
            return;

        if (sender is not DataGrid dataGrid)
            return;

        var selectedTransaction = dataGrid.SelectedItem as TransactionRowViewModel;

        if (selectedTransaction == null)
            return;

        // Double-tapping a synthetic Transfer Header expands/collapses its legs instead of opening the Edit Panel.
        if (selectedTransaction.IsVirtualGroupHeader)
        {
            selectedTransaction.ToggleExpandedCommand.Execute(null);
            return;
        }

        if (DataContext is not TransactionReviewViewModel viewModel)
            return;

        if (viewModel.SelectTransactionCommand.CanExecute(selectedTransaction))
        {
            viewModel.SelectTransactionCommand.Execute(selectedTransaction);
        }
    }

    // =========================================================================
    // FLOATING SCROLL-TO-TOP TRACKING
    // =========================================================================

    private void AttachVerticalScrollBar()
    {
        DetachVerticalScrollBar();

        _verticalScrollBar = LedgerDataGrid
            .GetVisualDescendants()
            .OfType<ScrollBar>()
            .FirstOrDefault(sb => sb.Name == "PART_VerticalScrollbar");

        if (_verticalScrollBar != null)
        {
            _verticalScrollBar.PropertyChanged += OnVerticalScrollBarPropertyChanged;
            UpdateScrollToTopVisibility();
        }
    }

    private void DetachVerticalScrollBar()
    {
        if (_verticalScrollBar != null)
        {
            _verticalScrollBar.PropertyChanged -= OnVerticalScrollBarPropertyChanged;
            _verticalScrollBar = null;
        }
    }

    private void OnVerticalScrollBarPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == RangeBase.ValueProperty || e.Property == RangeBase.MaximumProperty)
        {
            UpdateScrollToTopVisibility();
        }

        if (e.Property == RangeBase.MaximumProperty || e.Property == Visual.IsVisibleProperty)
        {
            Dispatcher.UIThread.Post(ScheduleMemoAutoFill, DispatcherPriority.Loaded);
        }
    }

    private void UpdateScrollToTopVisibility()
    {
        if (ScrollToTopButton == null || _verticalScrollBar == null) return;

        ScrollToTopButton.IsVisible = _verticalScrollBar.Value > ScrollToTopThreshold;
    }

    private void OnScrollToTopClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TransactionReviewViewModel vm) return;

        var firstItem = vm.TransactionsView.OfType<object>().FirstOrDefault();
        if (firstItem != null)
        {
            LedgerDataGrid.ScrollIntoView(firstItem, null);
        }

        if (_verticalScrollBar != null)
        {
            _verticalScrollBar.Value = 0;
        }

        UpdateScrollToTopVisibility();
    }

    private void AttachColumnVisibilityTracking()
    {
        DetachColumnVisibilityTracking();

        if (LedgerDataGrid == null)
            return;

        foreach (var column in LedgerDataGrid.Columns)
        {
            column.PropertyChanged += OnColumnPropertyChanged;
        }
    }

    private void DetachColumnVisibilityTracking()
    {
        if (LedgerDataGrid == null)
            return;

        foreach (var column in LedgerDataGrid.Columns)
        {
            column.PropertyChanged -= OnColumnPropertyChanged;
        }
    }

    private void OnColumnPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == DataGridColumn.IsVisibleProperty)
        {
            ScheduleMemoAutoFill();
        }
    }

    private void ScheduleMemoAutoFill()
    {
        if (_isMemoAdjustPending)
            return;

        _isMemoAdjustPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _isMemoAdjustPending = false;
            AdjustMemoColumnToFillViewport();
        }, DispatcherPriority.Loaded);
    }
}