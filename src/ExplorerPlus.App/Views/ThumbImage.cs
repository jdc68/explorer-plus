using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using ExplorerPlus.App.ViewModels;

namespace ExplorerPlus.App.Views;

public sealed class ThumbImage : Image
{
    private ImageSource? _before;
    private Size _beforeSize;
    private AnimationClock? _in, _out;

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        if (e.Property == SourceProperty)
        {
            Forget();
            if (e.OldValue is ImageSource old && e.NewValue is not null && DataContext is ItemViewModel { ThumbnailArriving: true }
                && IsVisible && !Motion.IsScrolling && Motion.IsOn)
            {
                _before = old;
                _beforeSize = RenderSize;
                _in = Motion.Ease(0, 1, 120).CreateClock();
                _out = Motion.Ease(1, 0, 120).CreateClock();
                _in.Completed += OnFaded;
            }
        }
        base.OnPropertyChanged(e);
    }

    private void OnFaded(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _in)) return;
        Forget();
        InvalidateVisual();
    }

    private void Forget()
    {
        _in?.Controller?.Remove();
        _out?.Controller?.Remove();
        _before = null;
        _in = _out = null;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_before is null)
        {
            base.OnRender(dc);
            return;
        }
        // the icon stays where it stood: centred, on the same bottom line
        var at = new Rect(new Point((RenderSize.Width - _beforeSize.Width) / 2, RenderSize.Height - _beforeSize.Height), _beforeSize);
        dc.PushOpacity(0, _out);
        dc.DrawImage(_before, at);
        dc.Pop();
        dc.PushOpacity(1, _in);
        base.OnRender(dc);
        dc.Pop();
    }
}
