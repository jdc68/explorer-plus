using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using ExplorerPlus.App.ViewModels;

namespace ExplorerPlus.App.Views;

public sealed class ChevronBlock : TextBlock
{
    private readonly RotateTransform _turn = new();
    private ItemViewModel? _item;

    public ChevronBlock()
    {
        Text = "\uE76C";
        RenderTransformOrigin = new Point(0.5, 0.5);
        RenderTransform = _turn;
        DataContextChanged += (_, _) => Follow(DataContext as ItemViewModel);
    }

    // a reused row gets another folder: its chevron is set, not turned
    private void Follow(ItemViewModel? item)
    {
        if (ReferenceEquals(item, _item)) return;
        if (_item is not null) PropertyChangedEventManager.RemoveHandler(_item, OnExpanded, nameof(ItemViewModel.IsExpanded));
        _item = item;
        if (item is not null) PropertyChangedEventManager.AddHandler(item, OnExpanded, nameof(ItemViewModel.IsExpanded));
        Turn(animate: false);
    }

    private void OnExpanded(object? sender, PropertyChangedEventArgs e) => Turn(animate: Motion.IsOn && IsVisible);

    private void Turn(bool animate)
    {
        var angle = _item?.IsExpanded == true ? 90.0 : 0;
        if (!animate)
        {
            _turn.BeginAnimation(RotateTransform.AngleProperty, null);
            _turn.Angle = angle;
            return;
        }
        _turn.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(angle, TimeSpan.FromMilliseconds(140)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }
}
