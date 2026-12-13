using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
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
    private const double ScrollToTopThreshold = 120.0;

    public TransactionReviewView()
    {
        InitializeComponent();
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
        RestoreColumnDisplayOrder();
        AttachVerticalScrollBar();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        RemoveHandler(PointerPressedEvent, OnRootPointerPressed);
        UiInputGuards.DetachUnfocusedComboBoxWheel(this);
        DetachVerticalScrollBar();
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
}