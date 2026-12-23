using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ExplorerPlus.App.Views;
using ExplorerPlus.Core.Viewing;

namespace ExplorerPlus.Core.Tests;

public class TextViewTests
{
    private static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void With(string name, string text, Action<TextView, ScrollViewer, TextFile> check)
    {
        Exception? error = null;
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + name);
        File.WriteAllText(path, text);
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var view = new TextView { ShowNumbers = true };
            var scroller = new ScrollViewer { Content = view, CanContentScroll = true, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
            var window = new Window { Content = scroller, Width = 600, Height = 400, Left = -20000, Top = -20000, ShowInTaskbar = false, ShowActivated = false };
            window.Resources["TextFillColorPrimaryBrush"] = Brushes.Black;
            try
            {
                window.Show();
                using var file = TextFile.Open(path)!;
                view.File = file;
                for (var i = 0; i < 100 && !file.IsComplete; i++) Pump(50);
                Pump(300);
                check(view, scroller, file);
            }
            catch (Exception ex) { error = ex; }
            finally
            {
                window.Close();
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        File.Delete(path);
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }

    private static string Shown(TextView view) =>
        ((System.Windows.Automation.Provider.IValueProvider)System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(view)
            .GetPattern(System.Windows.Automation.Peers.PatternInterface.Value)).Value;

    private static int Ink(FrameworkElement view)
    {
        var bitmap = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var pixels = new int[bitmap.PixelWidth * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        return pixels.Count(p => p != 0);
    }

    [Fact]
    public void Only_the_rows_on_screen_are_shown_and_scrolling_reaches_the_end() =>
        With(".cs", string.Concat(Enumerable.Range(1, 200_000).Select(i => $"int row{i} = {i}; // {(i % 50 == 0 ? new string('w', 300) : "")}\n")), (view, scroller, file) =>
        {
            Assert.Equal(200_000, scroller.ExtentHeight);
            Assert.StartsWith("int row1 =", Shown(view));
            Assert.True(Shown(view).Split('\n').Length < 60);
            Assert.True(Ink(view) > 2000);

            scroller.ScrollToBottom();
            Pump(400);
            Assert.EndsWith("int row200000 = 200000; // " + new string('w', 300) + "\n", Shown(view));
            Assert.True(Ink(view) > 2000);
            Assert.True(scroller.ExtentWidth > scroller.ViewportWidth);

            view.Show(new TextMatch(100_049, 320, 4));
            Pump(400);
            Assert.Contains("row100050 ", Shown(view));
            Assert.True(scroller.HorizontalOffset > 0);
            Assert.Equal((new TextPoint(100_049, 320), new TextPoint(100_049, 324)), view.Selection);
        });

    [Fact]
    public void Odd_characters_and_long_lines_draw() =>
        With(".json", "a\u0001b\u2028c\td\u001b[0m 😀 שלום\r\n" + new string('{', 100_000) + "\n\n\"" + new string('x', 5000), (view, scroller, file) =>
        {
            view.SelectAll();
            Pump(100);
            Assert.True(Ink(view) > 2000);
            scroller.ScrollToBottom();
            Pump(200);
            Assert.EndsWith("xxx\n", Shown(view));
        });
}
