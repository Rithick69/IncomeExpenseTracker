using Avalonia;
using Avalonia.Controls;
using IncomeExpenditureTracker.UI.Shared;

namespace IncomeExpenditureTracker.UI.TransactionReview;

public partial class LedgerFilterBarView : UserControl
{
    public LedgerFilterBarView()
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
}