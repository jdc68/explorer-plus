using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ExplorerPlus.App.Views;

public sealed class TabMotion
{
    private readonly ListBox _strip;
    private readonly Dictionary<object, double> _was = [];
    private (double X, double Width)? _line;
    private bool _waiting;

    public TabMotion(ListBox strip)
    {
        _strip = strip;
        strip.SelectionChanged += OnSelectionChanged;
    }

    /// <summary>Call right before a tab moves to another place in the strip.</summary>
    public void BeforeMove()
    {
        if (!Motion.IsOn) return;
        _was.Clear();
        foreach (var tab in _strip.Items)
            if (RowOf(tab) is { } row) _was[tab] = VisualTreeHelper.GetOffset(row).X + ((row.RenderTransform as TranslateTransform)?.X ?? 0);
        Wait();
    }

    // the line comes from the tab that had it; a tab that was closed has no place any more
    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, _strip) || !Motion.IsOn) return;
        if (e.RemovedItems is not [{ } old] || e.AddedItems is not [{ } tab] || ReferenceEquals(old, tab)) return;
        if (RowOf(old) is not { } row || LineOf(row) is not { ActualWidth: > 0 } line) return;
        var place = line.TransformToAncestor(_strip).TransformBounds(new Rect(line.RenderSize));
        _line = (place.X, place.Width);
        Wait();
    }

    private void Wait()
    {
        if (_waiting) return;
        _waiting = true;
        _strip.LayoutUpdated += OnLaidOut;
    }

    private void OnLaidOut(object? sender, EventArgs e)
    {
        _waiting = false;
        _strip.LayoutUpdated -= OnLaidOut;
        foreach (var (tab, was) in _was)
        {
            if (RowOf(tab) is not { } row) continue;
            var from = was - VisualTreeHelper.GetOffset(row).X;
            if (Math.Abs(from) < 0.5) continue;
            Motion.ShiftOf(row).BeginAnimation(TranslateTransform.XProperty, Motion.Ease(from, 0, 150));
        }
        _was.Clear();

        if (_line is not { } line) return;
        _line = null;
        if (_strip.SelectedItem is not { } selected || RowOf(selected) is not { } active || LineOf(active) is not { ActualWidth: > 0 } mark) return;
        var at = active.TransformToAncestor(_strip).Transform(default).X;
        if (mark.RenderTransform is not TransformGroup { IsFrozen: false } group)
            mark.RenderTransform = group = new TransformGroup { Children = { new ScaleTransform(), new TranslateTransform() } };
        group.Children[0].BeginAnimation(ScaleTransform.ScaleXProperty, Motion.Ease(line.Width / mark.ActualWidth, 1, 160));
        group.Children[1].BeginAnimation(TranslateTransform.XProperty, Motion.Ease(line.X - at, 0, 160));
    }

    private ListBoxItem? RowOf(object tab) => _strip.ItemContainerGenerator.ContainerFromItem(tab) as ListBoxItem;

    private static FrameworkElement? LineOf(ListBoxItem row) => row.Template?.FindName("Line", row) as FrameworkElement;
}
