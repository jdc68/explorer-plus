using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ExplorerPlus.App.Views;

internal static class EditBoxMenu
{
    // focus only went into the box's own text menu (I73)
    public static bool KeepsEdit(TextBox box, KeyboardFocusChangedEventArgs e, Action end)
    {
        if (FindMenu(e.NewFocus as DependencyObject) is not { } menu || menu.PlacementTarget != box) return false;
        menu.Closed += OnClosed;
        if (_pressed is { } p && p.Box == box && p.Text == box.Text && (box.SelectionStart, box.SelectionLength) != (p.Start, p.Length))
        {
            box.Select(p.Start, p.Length);
            CommandManager.InvalidateRequerySuggested();
        }
        _pressed = null;
        return true;

        void OnClosed(object sender, RoutedEventArgs args)
        {
            menu.Closed -= OnClosed;
            if (PressedOutside(box)) { end(); return; }
            box.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (box.IsKeyboardFocusWithin) return;
                if (box.IsVisible && Window.GetWindow(box)?.IsActive == true) box.Focus();
                else end();
            });
        }
    }

    // like Explorer: right-click leaves the selection as it is, so Paste replaces it
    public static void OnPreviewRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TextBox { IsKeyboardFocusWithin: true } box) return;
        e.Handled = true;
        _pressed = new Pressed(box, box.Text, box.SelectionStart, box.SelectionLength);
    }

    private sealed record Pressed(TextBox Box, string Text, int Start, int Length);

    private static Pressed? _pressed;

    // a click outside the box is what closed the menu
    private static bool PressedOutside(TextBox box)
    {
        if (Mouse.LeftButton != MouseButtonState.Pressed && Mouse.RightButton != MouseButtonState.Pressed &&
            Mouse.MiddleButton != MouseButtonState.Pressed) return false;
        return !box.IsVisible || !new Rect(box.RenderSize).Contains(Mouse.GetPosition(box));
    }

    private static ContextMenu? FindMenu(DependencyObject? d)
    {
        while (d is not null and not ContextMenu)
            d = d is Visual ? VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as ContextMenu;
    }
}
