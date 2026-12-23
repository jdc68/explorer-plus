using System.Collections.Specialized;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ExplorerPlus.App.ViewModels;

namespace ExplorerPlus.App.Views;

public sealed class ListMotion(ListView list)
{
    private static readonly double Duration = Stopwatch.Frequency * 0.16;
    private static readonly long LongestStep = Stopwatch.Frequency / 40;

    private readonly Dictionary<string, (Point At, double Opacity)> _was = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _came = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _went = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Move> _moves = [];
    private INotifyCollectionChanged? _items;
    private bool _waiting, _reset, _resized, _hooked;
    private long _burstStart, _lastStart, _tick;
    private double _elapsed;

    private sealed record Move(ListViewItem Row, object Item, TranslateTransform Shift, Vector From, double Opacity);

    public bool IsRunning => _moves.Count > 0;

    /// <summary>Call right before the items or their places change; once they are laid out, they move from where they are now.</summary>
    public void BeforeChange(bool resized = false)
    {
        // changes made before the next frame are one move
        if (_waiting) return;
        if (list.IsGrouping || MainWindow.FindDescendant<VirtualizingPanel>(list) is not { } panel)
        {
            Stop();
            return;
        }
        _was.Clear();
        foreach (var (row, item) in Rows(panel))
            _was.TryAdd(KeyOf(item), (ShownAt(row), row.Opacity));
        _came.Clear();
        _went.Clear();
        _reset = false;
        _resized = resized;
        _waiting = true;
        _items = list.ItemsSource as INotifyCollectionChanged;
        if (_items is not null) _items.CollectionChanged += OnItemsChanged;
        list.LayoutUpdated += OnLaidOut;
    }

    public void Stop()
    {
        EndWait();
        Settle();
    }

    private void EndWait()
    {
        if (!_waiting) return;
        _waiting = false;
        list.LayoutUpdated -= OnLaidOut;
        if (_items is not null) _items.CollectionChanged -= OnItemsChanged;
        _items = null;
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset) _reset = true;
        foreach (var item in e.NewItems?.OfType<ItemViewModel>() ?? []) _came.Add(KeyOf(item));
        foreach (var item in e.OldItems?.OfType<ItemViewModel>() ?? []) _went.Add(KeyOf(item));
    }

    private void OnLaidOut(object? sender, EventArgs e)
    {
        EndWait();
        Settle();
        if (list.IsGrouping || MainWindow.FindDescendant<VirtualizingPanel>(list) is not { } panel) return;

        var view = new Rect(panel.RenderSize);
        var rows = Rows(panel).Select(r => (r.Row, r.Item, At: At(r.Row), Key: KeyOf(r.Item))).ToList();
        bool Visible(ListViewItem row, Point at) => new Rect(at, row.RenderSize).IntersectsWith(view);

        // rows that come in at an edge move with the outermost row that was there
        Vector? above = null, below = null;
        double top = 0, bottom = 0;
        if (panel is VirtualizingStackPanel && !_reset)
        {
            var stayed = rows.Where(r => _was.ContainsKey(r.Key)).OrderBy(r => r.At.Y).ToList();
            if (stayed.Count > 0)
            {
                (above, top) = (_was[stayed[0].Key].At - stayed[0].At, stayed[0].At.Y);
                (below, bottom) = (_was[stayed[^1].Key].At - stayed[^1].At, stayed[^1].At.Y);
            }
        }

        foreach (var (row, item, at, key) in rows)
        {
            var from = default(Vector);
            var opacity = 1.0;
            if (_was.TryGetValue(key, out var was))
            {
                if (Visible(row, was.At) || Visible(row, at)) from = was.At - at;
                opacity = was.Opacity;
            }
            else if (!Visible(row, at)) continue;
            else if (_came.Contains(key) && !_went.Contains(key)) opacity = 0;
            else if (above is { } up && at.Y < top) from = up;
            else if (below is { } down && at.Y > bottom) from = down;
            if (from.Length < 0.5 && opacity >= 1) continue;
            _moves.Add(new Move(row, item, ShiftOf(row), from, opacity));
        }
        if (_moves.Count == 0) return;

        // files that keep coming would keep the list moving
        var now = Environment.TickCount64;
        if (now - _lastStart > 300) _burstStart = now;
        _lastStart = now;
        if (!_resized && now - _burstStart > 500)
        {
            Settle();
            return;
        }
        _elapsed = 0;
        _tick = 0;
        Show(0);
        if (_hooked) return;
        _hooked = true;
        CompositionTarget.Rendering += OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var now = Stopwatch.GetTimestamp();
        if (_tick != 0) _elapsed += Math.Min(now - _tick, LongestStep);
        _tick = now;
        var t = Math.Min(1, _elapsed / Duration);
        // a scroll can hand a row to another item
        for (var i = _moves.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(list.ItemContainerGenerator.ItemFromContainer(_moves[i].Row), _moves[i].Item)) continue;
            Settle(_moves[i]);
            _moves.RemoveAt(i);
        }
        if (t >= 1 || _moves.Count == 0) Settle();
        else Show(1 - Math.Pow(1 - t, 3));
    }

    private void Show(double done)
    {
        foreach (var m in _moves)
        {
            m.Shift.X = m.From.X * (1 - done);
            m.Shift.Y = m.From.Y * (1 - done);
            // late, so new rows don't show through the ones still leaving their place
            if (m.Opacity < 1) m.Row.Opacity = m.Opacity + (1 - m.Opacity) * done * done * done;
        }
    }

    private void Settle()
    {
        foreach (var m in _moves) Settle(m);
        _moves.Clear();
        if (!_hooked) return;
        _hooked = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    private static void Settle(Move m)
    {
        m.Shift.X = m.Shift.Y = 0;
        if (m.Opacity < 1) m.Row.ClearValue(UIElement.OpacityProperty);
    }

    private IEnumerable<(ListViewItem Row, ItemViewModel Item)> Rows(Panel panel)
    {
        foreach (var child in panel.Children)
            if (child is ListViewItem { ActualHeight: > 0 } row && list.ItemContainerGenerator.ItemFromContainer(row) is ItemViewModel item)
                yield return (row, item);
    }

    // both panels take the scroll offset off when they arrange, so this is the place in the view
    private static Point At(ListViewItem row) => (Point)VisualTreeHelper.GetOffset(row);

    private static Point ShownAt(ListViewItem row) =>
        row.RenderTransform is TranslateTransform { IsFrozen: false } shift ? At(row) + new Vector(shift.X, shift.Y) : At(row);

    // stays on the row: a new transform costs an arrange, moving this one doesn't
    private static TranslateTransform ShiftOf(ListViewItem row)
    {
        if (row.RenderTransform is TranslateTransform { IsFrozen: false } shift) return shift;
        row.RenderTransform = shift = new TranslateTransform();
        return shift;
    }

    private static string KeyOf(ItemViewModel item) => item.Entry.Path ?? item.Name;
}
