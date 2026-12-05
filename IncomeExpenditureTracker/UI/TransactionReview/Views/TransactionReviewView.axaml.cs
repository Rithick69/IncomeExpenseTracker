using System;
using System.Linq;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Avalonia.Input;
using IncomeExpenditureTracker.UI.TransactionReview;

namespace IncomeExpenditureTracker.UI.TransactionReview;

/// <summary>
/// Code-behind for TransactionReviewView.
/// Handles UI events and delegates business logic to the ViewModel.
/// </summary>
public partial class TransactionReviewView : UserControl
{
    public TransactionReviewView()
    {
        InitializeComponent();
        Loaded += OnViewLoaded;
    }

    public static readonly AttachedProperty<string?> ColumnKeyProperty =
    AvaloniaProperty.RegisterAttached<TransactionReviewView, DataGridColumn, string?>("ColumnKey");

    public static string? GetColumnKey(DataGridColumn column) => column.GetValue(ColumnKeyProperty);
    public static void SetColumnKey(DataGridColumn column, string? value) => column.SetValue(ColumnKeyProperty, value);

    private bool _isRestoringColumnOrder;

    private void OnViewLoaded(object? sender, RoutedEventArgs e)
    {
        RestoreColumnDisplayOrder();
    }

    private void OnColumnReordered(object? sender, DataGridColumnEventArgs e)
    {
        if (_isRestoringColumnOrder) return;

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

        var columnsByKey = new Dictionary<string, DataGridColumn>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in LedgerDataGrid.Columns)
        {
            var key = GetColumnKey(col);
            if (!string.IsNullOrWhiteSpace(key))
                columnsByKey[key] = col;
        }

        var orderedColumns = new List<DataGridColumn>();
        var placed = new HashSet<DataGridColumn>();

        foreach (var key in savedOrder)
        {
            if (columnsByKey.TryGetValue(key, out var col) && placed.Add(col))
                orderedColumns.Add(col);
        }

        foreach (var col in LedgerDataGrid.Columns)
        {
            if (placed.Add(col))
                orderedColumns.Add(col);
        }

        _isRestoringColumnOrder = true;
        try
        {
            for (int i = 0; i < orderedColumns.Count; i++)
            {
                if (orderedColumns[i].DisplayIndex != i)
                    orderedColumns[i].DisplayIndex = i;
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

    /// <summary>
    /// Handles double-click on a DataGrid row to open the slide-in panel.
    /// Invokes the SelectTransactionCommand on the ViewModel.
    /// </summary>
    private void OnRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        // Extract the DataGrid from the sender
        if (sender is not DataGrid dataGrid) return;

        // Get the selected item (TransactionRowViewModel)
        var selectedTransaction = dataGrid.SelectedItem as TransactionRowViewModel;

        // Get the ViewModel from the DataContext
        if (DataContext is not TransactionReviewViewModel viewModel) return;

        // Execute the command to open the panel
        if (viewModel.SelectTransactionCommand.CanExecute(selectedTransaction))
        {
            viewModel.SelectTransactionCommand.Execute(selectedTransaction);
        }
    }

    // =========================================================================
    // FLOATING SCROLL-TO-TOP TRACKING
    // =========================================================================

    private ScrollBar? _verticalScrollBar;
    private const double ScrollToTopThreshold = 120.0;

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        AttachVerticalScrollBar();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachVerticalScrollBar();
        base.OnDetachedFromVisualTree(e);
    }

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

        // Works for both flat and grouped DataGridCollectionView states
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
