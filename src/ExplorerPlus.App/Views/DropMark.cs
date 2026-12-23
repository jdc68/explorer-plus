using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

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
        if (d is Border own)
        {
            Fade(own, e.NewValue is true);
            return;
        }
        if (d is not TreeViewItem item || item.Template?.FindName("Border", item) is not Border { Child: Grid row } border) return;
        if (row.Children.OfType<Mark>().FirstOrDefault() is { } old) row.Children.Remove(old);
        if (e.NewValue is not true) return;
        var mark = new Mark { BorderThickness = new Thickness(1), CornerRadius = border.CornerRadius, IsHitTestVisible = false };
        mark.SetResourceReference(Border.BorderBrushProperty, "AccentFillColorDefaultBrush");
        mark.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorTertiaryBrush");
        Grid.SetColumnSpan(mark, Math.Max(1, row.ColumnDefinitions.Count));
        row.Children.Add(mark);
        Motion.Appear(mark, ms: 100);
    }

    // only the mark's own colours: what the border holds stays as it is
    private static void Fade(Border border, bool on)
    {
        if (!on)
        {
            border.ClearValue(Border.BackgroundProperty);
            border.ClearValue(Border.BorderBrushProperty);
            return;
        }
        // a selected row or the active tab has a mark already, and it would blink
        if (!Motion.IsOn || border.TemplatedParent is ListBoxItem { IsSelected: true }) return;
        FadeBrush(border, Border.BackgroundProperty, "SubtleFillColorTertiaryBrush");
        FadeBrush(border, Border.BorderBrushProperty, "AccentFillColorDefaultBrush");
    }

    private static void FadeBrush(Border border, DependencyProperty property, string key)
    {
        if (border.TryFindResource(key) is not Brush source) return;
        var brush = source.Clone();
        brush.BeginAnimation(Brush.OpacityProperty, Motion.Ease(0, source.Opacity, 100));
        border.SetValue(property, brush);
    }

    private sealed class Mark : Border;
}
