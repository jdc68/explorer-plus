using System.Windows;
using System.Windows.Controls;

namespace ExplorerPlus.App.Views;

public sealed class CrumbScroller : ScrollViewer
{
    private bool _scrolledAway;

    public CrumbScroller()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden;
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        Focusable = false;
        SizeChanged += (_, _) => KeepEnd();
    }

    private ItemsControl? Path => Content as ItemsControl;

    // the end of the path, or the start of a folder name wider than the bar
    private double End
    {
        get
        {
            if (Path is not { Items.Count: > 0 } path) return 0;
            var last = path.ItemContainerGenerator.ContainerFromIndex(path.Items.Count - 1) as FrameworkElement;
            return Math.Max(0, path.ActualWidth - Math.Max(ActualWidth, last?.ActualWidth ?? 0));
        }
    }

    protected override void OnContentChanged(object oldContent, object newContent)
    {
        base.OnContentChanged(oldContent, newContent);
        if (oldContent is FrameworkElement before) before.SizeChanged -= OnPathSizeChanged;
        if (newContent is FrameworkElement now) now.SizeChanged += OnPathSizeChanged;
    }

    private void OnPathSizeChanged(object sender, SizeChangedEventArgs e) => KeepEnd();

    protected override void OnScrollChanged(ScrollChangedEventArgs e)
    {
        base.OnScrollChanged(e);
        if (e.HorizontalChange != 0) _scrolledAway = HorizontalOffset < End - 1;
    }

    /// <summary>For a new path: its segments aren't laid out yet, so the scroll waits for them.</summary>
    public void ShowEnd()
    {
        SmoothScroller.Stop(this);
        _scrolledAway = false;
        LayoutUpdated -= OnNewPathLaidOut;
        LayoutUpdated += OnNewPathLaidOut;
        InvalidateArrange();
    }

    private void OnNewPathLaidOut(object? sender, EventArgs e)
    {
        LayoutUpdated -= OnNewPathLaidOut;
        ScrollToHorizontalOffset(End);
    }

    private void KeepEnd()
    {
        if (End == 0) _scrolledAway = false;
        if (_scrolledAway) return;
        SmoothScroller.Stop(this);
        ScrollToHorizontalOffset(End);
    }

    public void Wheel(int delta, bool animate)
    {
        if (ScrollableWidth <= 0 || delta == 0) return;
        var lines = SystemParameters.WheelScrollLines;
        var step = lines < 0 ? ViewportWidth : lines * 32;
        // a touchpad's small deltas follow the fingers
        SmoothScroller.For(this).ScrollBy(-delta / 120.0 * step, horizontal: true, animate && delta % 120 == 0);
    }
}
