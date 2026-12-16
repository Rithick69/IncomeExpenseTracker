using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using IncomeExpenditureTracker.UI.Shared;

namespace IncomeExpenditureTracker.UI.TransactionReview;

public partial class BulkActionsModalView : UserControl
{
    public BulkActionsModalView()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UiInputGuards.PreventUnfocusedComboBoxWheel(this);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        UiInputGuards.DetachUnfocusedComboBoxWheel(this);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (e.Key != Key.Escape || e.Handled)
            return;

        if (e.Source is Visual visual)
        {
            var autoComplete = visual as AutoCompleteBox ?? visual.FindAncestorOfType<AutoCompleteBox>();
            if (autoComplete is { IsDropDownOpen: true })
                return;
        }

        if (DataContext is BulkActionsViewModel vm && vm.CloseBulkActionsModalCommand.CanExecute(null))
        {
            vm.CloseBulkActionsModalCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>
    /// Closes the modal when the user clicks the dark scrim outside the dialog card.
    /// </summary>
    private void OnBackdropPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ReferenceEquals(e.Source, sender) &&
            DataContext is BulkActionsViewModel vm &&
            vm.CloseBulkActionsModalCommand.CanExecute(null))
        {
            vm.CloseBulkActionsModalCommand.Execute(null);
            e.Handled = true;
        }
    }
}