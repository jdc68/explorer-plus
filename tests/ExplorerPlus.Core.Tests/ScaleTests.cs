using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ExplorerPlus.App.Services;
using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Tests;

public class ScaleTests
{
    [Fact]
    public void Old_settings_files_keep_the_defaults_and_odd_values_are_corrected()
    {
        var old = JsonSerializer.Deserialize<AppSettings>("""{"Theme":"Dark"}""")!;
        Assert.Equal(100, old.InterfaceScale);
        Assert.Equal("System", old.Accent);

        var odd = JsonSerializer.Deserialize<AppSettings>("""{"InterfaceScale":500,"Accent":"red"}""")!;
        Assert.Equal(150, odd.InterfaceScale);
        Assert.Equal("System", odd.Accent);

        var low = JsonSerializer.Deserialize<AppSettings>("""{"InterfaceScale":10,"Accent":" 12ab34 "}""")!;
        Assert.Equal(80, low.InterfaceScale);
        Assert.Equal("#12AB34", low.Accent);
    }

    [Fact]
    public void Scale_and_accent_survive_a_save_and_load()
    {
        var settings = new AppSettings { InterfaceScale = 125, Accent = "#e81123" };
        var options = new JsonSerializerOptions { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };
        var back = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings, options), options)!;
        Assert.Equal(125, back.InterfaceScale);
        Assert.Equal("#E81123", back.Accent);
    }

    [Theory]
    [InlineData("System", false)]
    [InlineData("#0078D4", true)]
    [InlineData("0078d4", true)]
    [InlineData("#0078D", false)]
    [InlineData("#GGGGGG", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Accent_text_is_parsed_strictly(string? text, bool valid) => Assert.Equal(valid, AccentColors.TryParse(text, out _));

    [Fact]
    public void Accent_shades_run_from_dark_to_light_for_every_preset()
    {
        static double Luma(Color c) => 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;
        foreach (var (name, hex) in AccentColors.Presets)
        {
            Assert.True(AccentColors.TryParse(hex, out var accent));
            var shades = AccentColors.Shades(accent).Select(s => s.Color).ToList();
            Assert.Equal(7, shades.Count);
            Assert.Equal(accent, shades[0]);
            double[] chain = [Luma(shades[6]), Luma(shades[5]), Luma(shades[4]), Luma(shades[0]), Luma(shades[1]), Luma(shades[2]), Luma(shades[3])];
            for (var i = 1; i < chain.Length; i++)
                Assert.True(chain[i] >= chain[i - 1], $"{name}: shade {i} is darker than shade {i - 1}");
            Assert.True(chain[^1] > chain[0] + 30, $"{name}: no spread");
        }
    }

    [Fact]
    public void Accent_text_stays_readable_for_any_colour()
    {
        string[] odd = ["#000000", "#FFFFFF", "#FFFF00", "#00FF00", "#0000FF", "#000040", "#FF00FF", "#808080", "#101010", "#F0F0F0"];
        foreach (var hex in AccentColors.Presets.Select(p => p.Hex).Concat(odd))
        {
            Assert.True(AccentColors.TryParse(hex, out var accent));
            var shades = AccentColors.Shades(accent).ToDictionary(s => s.Key, s => s.Color);
            Assert.True(AccentColors.Contrast(shades[SystemColors.AccentColorLight3Key], AccentColors.DarkRow) >= 4.5, $"{hex} on dark");
            Assert.True(AccentColors.Contrast(shades[SystemColors.AccentColorDark2Key], AccentColors.LightRow) >= 4.5, $"{hex} on light");
            Assert.True(AccentColors.Contrast(shades[SystemColors.AccentColorDark3Key], AccentColors.LightRow) >= 4.5, $"{hex} on light");
        }
    }

    [Fact]
    public void Accent_resources_are_set_for_a_colour_and_removed_for_system()
    {
        var resources = new ResourceDictionary();
        AccentColors.Apply(resources, "#E81123");
        Assert.Equal(Color.FromRgb(0xE8, 0x11, 0x23), resources[SystemColors.AccentColorKey]);
        Assert.Equal(7, resources.Count);
        AccentColors.Apply(resources, "System");
        Assert.Empty(resources);
        AccentColors.Apply(resources, "#E81123");
        AccentColors.Apply(resources, "not a colour");
        Assert.Empty(resources);
    }

    [Fact]
    public void A_scaled_window_draws_its_content_bigger_and_grows_with_it() => RunSta(() =>
    {
        var box = new Border { Width = 200, Height = 100 };
        var window = new Window
        {
            Content = new Grid { Children = { box } }, Width = 600, Height = 400, MinWidth = 200, MinHeight = 100,
            Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false,
        };
        window.Show();
        try
        {
            Pump();
            double OnScreen() => box.TransformToAncestor(window).TransformBounds(new Rect(0, 0, 200, 100)).Width;
            Assert.Equal(200, OnScreen(), 1);

            UiScale.Rescale(window, 1, 1.25, resize: true);
            Pump();
            Assert.Equal(250, OnScreen(), 1);
            Assert.Equal(200, box.ActualWidth, 1);
            Assert.Equal(750, window.Width, 1);
            Assert.Equal(500, window.Height, 1);
            Assert.Equal(250, window.MinWidth, 1);
            Assert.Equal(TextFormattingMode.Ideal, TextOptions.GetTextFormattingMode(window));

            UiScale.Rescale(window, 1.25, 1, resize: true);
            Pump();
            Assert.Equal(200, OnScreen(), 1);
            Assert.Equal(600, window.Width, 1);
            Assert.Equal(200, window.MinWidth, 1);
            Assert.Equal(TextFormattingMode.Display, TextOptions.GetTextFormattingMode(window));
        }
        finally { window.Close(); }
    });

    [Fact]
    public void A_window_that_keeps_its_size_still_scales_its_content() => RunSta(() =>
    {
        var window = new Window { Content = new Grid(), Width = 600, Height = 400, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            UiScale.Rescale(window, 1, 1.5, resize: false);
            Assert.Equal(600, window.Width, 1);
            Assert.Equal(1.5, ((ScaleTransform)((FrameworkElement)window.Content).LayoutTransform).ScaleX, 3);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Attach_follows_the_setting_and_pictures_get_more_pixels() => RunSta(() =>
    {
        var settings = AppSettings.Current;
        var before = settings.InterfaceScale;
        var window = new Window { Content = new Grid(), Width = 400, Height = 300, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            settings.InterfaceScale = 125;
            UiScale.Attach(window);
            Assert.Equal(1.25, ((ScaleTransform)((FrameworkElement)window.Content).LayoutTransform).ScaleX, 3);
            Assert.Equal(500, window.Width, 1);
            Assert.Equal(60, UiScale.Pixels(48));

            settings.InterfaceScale = 100;
            settings.NotifyChanged();
            Assert.Equal(1, ((Transform)((FrameworkElement)window.Content).LayoutTransform).Value.M11, 3);
            Assert.Equal(400, window.Width, 1);
            Assert.Equal(48, UiScale.Pixels(48));

            settings.InterfaceScale = 80;
            Assert.Equal(48, UiScale.Pixels(48));
        }
        finally
        {
            settings.InterfaceScale = before;
            window.Close();
        }
    });

    [Fact]
    public void A_popup_takes_the_scale_it_is_given() => RunSta(() =>
    {
        var target = new Border { Width = 300, Height = 100 };
        var child = new Border { Width = 100, Height = 50, Background = Brushes.Red };
        var popup = new Popup { PlacementTarget = target, Placement = PlacementMode.Bottom, Child = child, AllowsTransparency = true };
        popup.Resources[UiScale.TransformKey] = new ScaleTransform(1.5, 1.5);
        popup.Resources[UiScale.TextModeKey] = TextFormattingMode.Ideal;
        var window = new Window { Content = target, Width = 600, Height = 400, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            UiScale.ScalePopup(popup);
            popup.IsOpen = true;
            Pump();
            var source = (HwndSource)PresentationSource.FromVisual(child)!;
            User32.GetWindowRect(source.Handle, out var rect);
            var dpi = VisualTreeHelper.GetDpi(child).DpiScaleX;
            Assert.Equal(150 * dpi, rect.Right - rect.Left, 2);
            Assert.Equal(75 * dpi, rect.Bottom - rect.Top, 2);
            Assert.Equal(TextFormattingMode.Ideal, TextOptions.GetTextFormattingMode(child));
        }
        finally
        {
            popup.IsOpen = false;
            window.Close();
        }
    });

    // the theme reads its accent while its dictionary loads, so the override has to be there first (no Application here:
    // WPF allows one per process, and it changes how every other test's controls look)
    [Fact]
    public void The_fluent_theme_takes_an_accent_override_when_it_loads() => RunSta(() =>
    {
        const string dark = "pack://application:,,,/PresentationFramework.Fluent;component/Themes/Fluent.Dark.xaml";
        Color Accent(ResourceDictionary host)
        {
            host.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(dark) });
            var window = new Window { Resources = host };
            return ((SolidColorBrush)window.FindResource("AccentFillColorDefaultBrush")).Color;
        }

        var system = Accent(new ResourceDictionary());
        Assert.True(AccentColors.TryParse("#E81123", out var red));
        var light2 = AccentColors.Shades(red).Single(s => s.Key == SystemColors.AccentColorLight2Key).Color;
        var overridden = new ResourceDictionary();
        AccentColors.Apply(overridden, "#E81123");
        Assert.Equal(light2, Accent(overridden));
        Assert.NotEqual(system, light2);
    });

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void RunSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }
}
