using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ExplorerPlus.App.Views;

public sealed class TabMotion
{
    private readonly ListBox _strip;
    private readonly Dictionary<object, double> _was = [];
    private bool _waiting;

    public TabMotion(ListBox strip) => _strip = strip;

    /// <summary>Call right before a tab moves to another place in the strip.</summary>
    public void BeforeMove()
    {
        if (!Motion.IsOn) return;
        _was.Clear();
        foreach (var tab in _strip.Items)
            if (RowOf(tab) is { } row) _was[tab] = VisualTreeHelper.GetOffset(row).X + ((row.RenderTransform as TranslateTransform)?.X ?? 0);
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
    }

    private ListBoxItem? RowOf(object tab) => _strip.ItemContainerGenerator.ContainerFromItem(tab) as ListBoxItem;
}
