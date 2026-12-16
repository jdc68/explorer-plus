using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace ExplorerPlus.App.Services;

public static class AccentColors
{
    public const string Default = "System";

    public static readonly (string Name, string Hex)[] Presets =
    [
        ("Blue", "#0078D4"), ("Teal", "#00B7C3"), ("Green", "#10893E"), ("Yellow", "#FFB900"),
        ("Orange", "#F7630C"), ("Red", "#E81123"), ("Pink", "#E3008C"), ("Purple", "#8764B8"), ("Gray", "#7A7574"),
    ];

    public static string Normalize(string? value) => TryParse(value, out var color) ? ToHex(color) : Default;

    public static bool TryParse(string? value, out Color color)
    {
        color = default;
        var text = value?.Trim() ?? "";
        if (text.StartsWith('#')) text = text[1..];
        if (text.Length != 6 || !int.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var rgb)) return false;
        color = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        return true;
    }

    public static Brush SwatchBrush(string hex)
    {
        var brush = new SolidColorBrush(TryParse(hex, out var color) ? color : Colors.Transparent);
        brush.Freeze();
        return brush;
    }

    public static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    // the accent, three lighter and three darker, the way Windows spreads its own
    public static IReadOnlyList<(object Key, Color Color)> Shades(Color accent)
    {
        ToHsv(accent, out var h, out var s, out var v);
        return
        [
            (SystemColors.AccentColorKey, accent),
            (SystemColors.AccentColorLight1Key, FromHsv(h, s * 0.90, Math.Min(1, v + 0.20))),
            (SystemColors.AccentColorLight2Key, FromHsv(h, s * 0.70, Math.Min(1, v + 0.35))),
            (SystemColors.AccentColorLight3Key, FromHsv(h, s * 0.40, Math.Min(1, v + 0.40))),
            (SystemColors.AccentColorDark1Key, FromHsv(h, s, v * 0.88)),
            (SystemColors.AccentColorDark2Key, FromHsv(h, s, v * 0.72)),
            (SystemColors.AccentColorDark3Key, FromHsv(h, s, v * 0.52)),
        ];
    }

    // The theme's brushes read their colours once while the theme dictionary loads, so a change only shows after the
    // theme is loaded again (App.ApplyTheme does that)
    public static void Apply(ResourceDictionary resources, string accent)
    {
        foreach (var key in new object[]
                 {
                     SystemColors.AccentColorKey, SystemColors.AccentColorLight1Key, SystemColors.AccentColorLight2Key, SystemColors.AccentColorLight3Key,
                     SystemColors.AccentColorDark1Key, SystemColors.AccentColorDark2Key, SystemColors.AccentColorDark3Key,
                 })
            resources.Remove(key);
        if (!TryParse(accent, out var color)) return;
        foreach (var (key, shade) in Shades(color)) resources[key] = shade;
    }

    internal static void ToHsv(Color c, out double h, out double s, out double v)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var delta = max - Math.Min(r, Math.Min(g, b));
        h = delta == 0 ? 0
            : max == r ? 60 * (((g - b) / delta % 6 + 6) % 6)
            : max == g ? 60 * ((b - r) / delta + 2)
            : 60 * ((r - g) / delta + 4);
        s = max == 0 ? 0 : delta / max;
        v = max;
    }

    internal static Color FromHsv(double h, double s, double v)
    {
        var c = v * s;
        var x = c * (1 - Math.Abs(h / 60 % 2 - 1));
        var m = v - c;
        var (r, g, b) = (int)(h / 60) switch
        {
            0 => (c, x, 0.0),
            1 => (x, c, 0.0),
            2 => (0.0, c, x),
            3 => (0.0, x, c),
            4 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };
        byte B(double d) => (byte)Math.Round(Math.Clamp(d + m, 0, 1) * 255);
        return Color.FromRgb(B(r), B(g), B(b));
    }
}
