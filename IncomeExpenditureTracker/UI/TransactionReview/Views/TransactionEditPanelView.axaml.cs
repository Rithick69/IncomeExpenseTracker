using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using IncomeExpenditureTracker.UI.Shared;

namespace IncomeExpenditureTracker.UI.TransactionReview;

public partial class TransactionEditPanelView : UserControl
{
    public TransactionEditPanelView()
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

        // If an AutoCompleteBox dropdown is currently open, let it close first before closing the panel.
        if (e.Source is Visual visual)
        {
            var autoComplete = visual as AutoCompleteBox ?? visual.FindAncestorOfType<AutoCompleteBox>();
            if (autoComplete is { IsDropDownOpen: true })
                return;
        }

        if (DataContext is TransactionEditPanelViewModel vm && vm.CancelEditCommand.CanExecute(null))
        {
            vm.CancelEditCommand.Execute(null);
            e.Handled = true;
        }
    }
}