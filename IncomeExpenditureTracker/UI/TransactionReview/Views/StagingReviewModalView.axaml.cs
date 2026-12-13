using Avalonia.Controls;

namespace IncomeExpenditureTracker.UI.TransactionReview;

public partial class StagingReviewModalView : UserControl
{
    public StagingReviewModalView()
    {
        InitializeComponent();
    }

    private void OnGridLoadingRow(object? sender, DataGridRowEventArgs e)
    {
        if (e.Row.DataContext is TransactionCorrectionRowViewModel row)
        {
            e.Row.Classes.Set("SplitChild", row.IsChildPreviewRow);
            e.Row.Classes.Set("LastSplitChild", row.IsLastChildPreviewRow);
        }
    }

    private void OnGridUnloadingRow(object? sender, DataGridRowEventArgs e)
    {
        e.Row.Classes.Set("SplitChild", false);
        e.Row.Classes.Set("LastSplitChild", false);
    }
}