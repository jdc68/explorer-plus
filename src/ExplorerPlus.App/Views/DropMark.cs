using System.Windows;
using System.Windows.Controls;

namespace ExplorerPlus.App.Views;

public static class DropMark
{
    public static readonly DependencyProperty IsOnProperty = DependencyProperty.RegisterAttached("IsOn", typeof(bool), typeof(DropMark),
        new PropertyMetadata(false, OnIsOnChanged));

    public static bool GetIsOn(DependencyObject o) => (bool)o.GetValue(IsOnProperty);

    public static void SetIsOn(DependencyObject o, bool value) => o.SetValue(IsOnProperty, value);

    // the Fluent TreeViewItem has no border of its own to colour
    private static void OnIsOnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TreeViewItem item || item.Template?.FindName("Border", item) is not Border { Child: Grid row } border) return;
        if (row.Children.OfType<Mark>().FirstOrDefault() is { } old) row.Children.Remove(old);
        if (e.NewValue is not true) return;
        var mark = new Mark { BorderThickness = new Thickness(1), CornerRadius = border.CornerRadius, IsHitTestVisible = false };
        mark.SetResourceReference(Border.BorderBrushProperty, "AccentFillColorDefaultBrush");
        mark.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorTertiaryBrush");
        Grid.SetColumnSpan(mark, Math.Max(1, row.ColumnDefinitions.Count));
        row.Children.Add(mark);
    }

    private sealed class Mark : Border;
}
