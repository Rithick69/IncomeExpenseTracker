using System.Linq;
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
