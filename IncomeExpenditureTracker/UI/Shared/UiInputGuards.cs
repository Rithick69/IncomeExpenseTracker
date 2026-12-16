using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace IncomeExpenditureTracker.UI.Shared;

/// <summary>
/// Reusable UI/UX input guards for Avalonia views.
/// Prevents common desktop interaction bugs such as accidental mouse-wheel changes
/// on unfocused ComboBoxes and double-tap bubbling from row action buttons.
/// </summary>
public static class UiInputGuards
{
    /// <summary>
    /// Attaches a tunneling PointerWheelChanged handler to a container so scrolling
    /// over any closed ComboBox scrolls the outer page instead of changing the selected item.
    /// </summary>
    public static void PreventUnfocusedComboBoxWheel(InputElement container)
    {
        container.AddHandler(
            InputElement.PointerWheelChangedEvent,
            OnPreviewPointerWheelChanged,
            RoutingStrategies.Tunnel);
    }

    public static void DetachUnfocusedComboBoxWheel(InputElement container)
    {
        container.RemoveHandler(
            InputElement.PointerWheelChangedEvent,
            OnPreviewPointerWheelChanged);
    }

    private static void OnPreviewPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (e.Source is not Visual visual)
            return;

        // Walk up from the hovered element to see if the pointer is over a ComboBox.
        var comboBox = visual as ComboBox ?? visual.FindAncestorOfType<ComboBox>();
        if (comboBox != null && !comboBox.IsDropDownOpen)
        {
            // Mark handled so ComboBox ignores the wheel; outer ScrollViewer still scrolls normally
            // when the pointer is not over a closed ComboBox.
            e.Handled = true;
        }
    }

    /// <summary>
    /// Returns true if the pointer event originated inside an interactive control
    /// (Button, CheckBox, TextBox, ComboBox, DatePicker) so parent row double-taps don't misfire.
    /// </summary>
    public static bool IsInteractiveChildSource(object? eventSource)
    {
        if (eventSource is not Visual visual)
            return false;

        return visual is Button or CheckBox or TextBox or ComboBox or DatePicker ||
               visual.FindAncestorOfType<Button>() != null ||
               visual.FindAncestorOfType<CheckBox>() != null ||
               visual.FindAncestorOfType<TextBox>() != null ||
               visual.FindAncestorOfType<ComboBox>() != null ||
               visual.FindAncestorOfType<DatePicker>() != null;
    }
}