using System.Windows.Controls;
using ExplorerPlus.App.ViewModels;

namespace ExplorerPlus.App.Views;

public static class ScrollHold
{
    // Notes the rows on screen; the action puts the first one still listed back where it was
    public static Action? Take(ListView list)
    {
        if (MainWindow.FindDescendant<ScrollViewer>(list) is not { VerticalOffset: > 0 } sv) return null;
        var row = VirtualizingPanel.GetScrollUnit(list) == ScrollUnit.Item ? 1 : MainWindow.FindDescendant<ListViewItem>(sv)?.ActualHeight ?? 0;
        if (row <= 0) return null;
        var first = (int)(sv.VerticalOffset / row + 0.01);
        var count = (int)Math.Ceiling(sv.ViewportHeight / row);
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = first; i < Math.Min(first + count, list.Items.Count); i++)
            if (list.Items[i] is ItemViewModel item) seen.TryAdd(KeyOf(item), i);
        var offset = sv.VerticalOffset;
        return () =>
        {
            var best = (Was: int.MaxValue, Now: 0);
            for (var i = 0; i < list.Items.Count && best.Was != first; i++)
                if (list.Items[i] is ItemViewModel item && seen.TryGetValue(KeyOf(item), out var was) && was < best.Was) best = (was, i);
            if (best.Was == int.MaxValue) return;
            SmoothScroller.Stop(sv);
            sv.ScrollToVerticalOffset(offset + (best.Now - best.Was) * row);
        };
    }

    private static string KeyOf(ItemViewModel item) => item.Entry.Path ?? item.Name;
}
