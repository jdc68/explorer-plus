using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.App.Services;

public static class FolderIcon
{
    private static readonly Dictionary<int, ImageSource> Images = [];
    private static (Color Accent, bool Dark, bool On)? _state;
    private static Brush? _backBrush, _frontBrush;
    private static double _dpi = 1;

    // drawn folders changed colour or were turned on or off
    public static event Action? Changed;

    public static void Start()
    {
        _dpi = Interop.User32.GetDpiForSystem() / 96.0;
        _ = Core.Threading.StaWorkerPool.Icons.Run(() => ShellInfoCache.Get("", true));
        Check();
        AppSettings.Current.Changed += Check;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, _) =>
            Application.Current?.Dispatcher.BeginInvoke(Check, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    /// <summary>The plain folder icon, which is drawn in the accent colour instead.</summary>
    public static bool Replaces(int index) =>
        _state is { On: true } && index >= 0 && index == ShellInfoCache.CachedFolderIconIndex;

    public static ImageSource Get(int size)
    {
        var pixels = Math.Max(8, (int)Math.Round(size * _dpi));
        if (Images.TryGetValue(pixels, out var image)) return image;
        image = Render(pixels);
        Images[pixels] = image;
        return image;
    }

    /// <summary>Picks up a new accent or theme; cheap when nothing changed.</summary>
    public static void Check()
    {
        if (Application.Current is null) return;
        var accent = Application.Current.TryFindResource(SystemColors.AccentColorKey) is Color c ? c : SystemColors.AccentColor;
        var dark = Application.Current.TryFindResource("TextFillColorPrimaryBrush") is SolidColorBrush text
                   && text.Color.R + text.Color.G + text.Color.B > 3 * 128;
        var state = (accent, dark, AppSettings.Current.AccentFolderIcons);
        if (_state == state) return;
        var was = _state;
        _state = state;
        Images.Clear();
        _backBrush = _frontBrush = null;
        if (was is not null && (was.Value.On || state.Item3)) Changed?.Invoke();
    }

    private static ImageSource Render(int pixels)
    {
        EnsureBrushes();
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var small = pixels < 28;
            var grid = small ? 16.0 : 256.0;
            dc.PushTransform(new ScaleTransform(pixels / grid, pixels / grid));
            dc.DrawGeometry(_backBrush, null, small ? SmallBack : LargeBack);
            dc.DrawGeometry(_frontBrush, null, small ? SmallFront : LargeFront);
            dc.Pop();
        }
        var bitmap = new RenderTargetBitmap(pixels, pixels, 96 * _dpi, 96 * _dpi, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    // the folder of the app icon: a darker back with its tab, a lighter front
    private static void EnsureBrushes()
    {
        if (_backBrush is not null) return;
        var (accent, dark, _) = _state ?? (SystemColors.AccentColor, false, true);
        AccentColors.ToHsv(accent, out var h, out var s, out var v);
        var lift = dark ? 0.06 : 0;
        v = Math.Max(v, 0.45);
        Color Shade(double sat, double value) => AccentColors.FromHsv(h, s * sat, Math.Min(1, value + lift));
        _backBrush = Gradient(Shade(0.92, v * 0.95), Shade(0.97, v * 0.86));
        _frontBrush = Gradient(Shade(0.86, v + 0.13), Shade(0.80, v + 0.16));
    }

    private static Brush Gradient(Color top, Color bottom)
    {
        var brush = new LinearGradientBrush(top, bottom, 90);
        brush.Freeze();
        return brush;
    }

    private static Geometry Parse(string data)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }

    private static readonly Geometry LargeBack = Parse(
        "M4,44 C4,35 11,28 20,28 L84,28 C92,28 96,31 101,36 L110,45 C114,49 118,50 124,50 L236,50 C245,50 252,57 252,66 L252,200 L4,200 Z");

    private static readonly Geometry LargeFront = Parse(
        "M4,96 C4,87 10,80 19,80 L74,80 C84,80 89,76 95,70 L101,64 C106,59 112,58 120,58 L236,58 C245,58 252,65 252,74 " +
        "L252,214 C252,223 245,230 236,230 L20,230 C11,230 4,223 4,214 Z");

    private static readonly Geometry SmallBack = Parse(
        "M1,3.5 C1,2.7 1.7,2 2.5,2 L5.6,2 C6.1,2 6.4,2.2 6.7,2.5 L7.7,3.5 L13.5,3.5 C14.3,3.5 15,4.2 15,5 L15,11 L1,11 Z");

    private static readonly Geometry SmallFront = Parse(
        "M1,6.5 C1,5.7 1.7,5 2.5,5 L13.5,5 C14.3,5 15,5.7 15,6.5 L15,12.5 C15,13.3 14.3,14 13.5,14 L2.5,14 C1.7,14 1,13.3 1,12.5 Z");
}
