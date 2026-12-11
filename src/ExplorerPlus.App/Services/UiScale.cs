using System.Windows;
using System.Windows.Media;

namespace ExplorerPlus.App.Services;

public static class UiScale
{
    public const int Min = 80, Max = 150;

    public static int Clamp(int percent) => Math.Clamp(percent, Min, Max);

    public static double Factor => AppSettings.Current.InterfaceScale / 100.0;

    public const string TransformKey = "UiScaleTransform";
    public const string TextModeKey = "UiTextFormattingMode";

    // a picture drawn at <size> DIPs needs more pixels when the interface is scaled up
    public static int Pixels(int size) => Factor > 1 ? (int)Math.Ceiling(size * Factor) : size;

    public static void Publish()
    {
        var factor = Factor;
        var resources = Application.Current.Resources;
        resources[TransformKey] = TransformFor(factor);
        resources[TextModeKey] = TextModeFor(factor);
    }

    // Popups are windows of their own and don't take their parent's transform, so each one asks for it by key
    public static void ScalePopup(System.Windows.Controls.Primitives.Popup popup)
    {
        if (popup.Child is not FrameworkElement child) return;
        child.SetResourceReference(FrameworkElement.LayoutTransformProperty, TransformKey);
        child.SetResourceReference(TextOptions.TextFormattingModeProperty, TextModeKey);
    }

    private static Transform TransformFor(double factor) => factor == 1 ? Transform.Identity : new ScaleTransform(factor, factor);

    // hinted text goes soft when it is scaled, so a scaled window lays it out at its ideal size
    private static TextFormattingMode TextModeFor(double factor) => factor == 1 ? TextFormattingMode.Display : TextFormattingMode.Ideal;

    public static void Attach(Window window, bool resize = true, Action<double>? applied = null)
    {
        var current = 1.0;
        void Apply()
        {
            var factor = Factor;
            if (factor == current) return;
            Rescale(window, current, factor, resize);
            current = factor;
            applied?.Invoke(factor);
        }
        Apply();
        var settings = AppSettings.Current;
        settings.Changed += Apply;
        window.Closed += (_, _) => settings.Changed -= Apply;
    }

    public static void Rescale(Window window, double from, double to, bool resize)
    {
        if (window.Content is FrameworkElement root) root.LayoutTransform = TransformFor(to);
        TextOptions.SetTextFormattingMode(window, TextModeFor(to));

        var ratio = to / from;
        window.MinWidth *= ratio;
        window.MinHeight *= ratio;
        if (!resize || window.WindowState != WindowState.Normal) return;
        var work = SystemParameters.WorkArea;
        var size = window.SizeToContent;
        if (size is SizeToContent.Manual or SizeToContent.Height && !double.IsNaN(window.Width))
            window.Width = Math.Min(window.Width * ratio, work.Width);
        if (size is SizeToContent.Manual or SizeToContent.Width && !double.IsNaN(window.Height))
            window.Height = Math.Min(window.Height * ratio, work.Height);
    }
}
