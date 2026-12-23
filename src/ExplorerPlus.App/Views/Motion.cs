using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using ExplorerPlus.App.Services;

namespace ExplorerPlus.App.Views;

public static class Motion
{
    // tier 2 is a real GPU: no motion over remote desktop
    public static bool IsOn => AppSettings.Current.Animations && SystemParameters.ClientAreaAnimation && RenderCapability.Tier >> 16 >= 2;

    private static long _scrolledAt;

    public static void NoteScroll() => _scrolledAt = Environment.TickCount64;

    public static bool IsScrolling => Environment.TickCount64 - _scrolledAt < 200;

    // ends at the real value and lets go of it
    public static DoubleAnimation Ease(double from, double to, int ms) => new(from, to, TimeSpan.FromMilliseconds(ms), FillBehavior.Stop)
    {
        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
    };

    /// <summary>Fades an element in, from a few pixels away.</summary>
    public static void Appear(UIElement element, double x = 0, double y = 0, int ms = 140)
    {
        if (!IsOn) return;
        element.BeginAnimation(UIElement.OpacityProperty, Ease(0, 1, ms));
        if (x == 0 && y == 0) return;
        var shift = ShiftOf(element);
        shift.BeginAnimation(TranslateTransform.XProperty, Ease(x, 0, ms));
        shift.BeginAnimation(TranslateTransform.YProperty, Ease(y, 0, ms));
    }

    // stays on the element: a new transform costs an arrange, moving this one doesn't
    public static TranslateTransform ShiftOf(UIElement element)
    {
        if (element.RenderTransform is TranslateTransform { IsFrozen: false } shift) return shift;
        element.RenderTransform = shift = new TranslateTransform();
        return shift;
    }
}
