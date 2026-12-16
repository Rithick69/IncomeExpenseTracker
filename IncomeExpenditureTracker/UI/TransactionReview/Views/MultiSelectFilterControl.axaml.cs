using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace IncomeExpenditureTracker.UI.TransactionReview;

public partial class MultiSelectFilterControl : UserControl
{
    public MultiSelectFilterControl()
    {
        InitializeComponent();

        if (this.FindControl<Button>("FilterTriggerButton")?.Flyout is Flyout flyout)
        {
            flyout.Opened += OnFlyoutOpened;
        }
    }

    private static void OnFlyoutOpened(object? sender, EventArgs e)
    {
        if (sender is not Flyout { Content: Control content })
            return;

        // Defer focus one render tick until the Flyout popup finishes mounting in the visual tree.
        Dispatcher.UIThread.Post(() =>
        {
            var searchBox = content.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();
            searchBox?.Focus();
        }, DispatcherPriority.Input);
    }
}