using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ExplorerPlus.App.Services;
using ExplorerPlus.App.ViewModels;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.Core.Tests;

// the folder watch belongs to one UI thread at a time
[CollectionDefinition(nameof(ReplaceTests), DisableParallelization = true)]
[Collection(nameof(ReplaceTests))]
public class ReplaceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("epp-replace-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private static void Picture(string path, Color color, DateTime date)
    {
        var pixels = Enumerable.Range(0, 300 * 300).SelectMany(_ => new[] { color.B, color.G, color.R, (byte)255 }).ToArray();
        var png = new PngBitmapEncoder { Frames = { BitmapFrame.Create(BitmapSource.Create(300, 300, 96, 96, PixelFormats.Bgra32, null, pixels, 1200)) } };
        using (var file = File.Create(path)) png.Save(file);
        File.SetLastWriteTime(path, date);
    }

    private static string Middle(ImageSource? image)
    {
        if (image is not BitmapSource b) return "none";
        var px = new byte[4];
        new FormatConvertedBitmap(b, PixelFormats.Bgra32, null, 0).CopyPixels(new System.Windows.Int32Rect(b.PixelWidth / 2, b.PixelHeight / 2, 1, 1), px, 4, 0);
        return $"{px[2]},{px[1]},{px[0]}";
    }

    // the shell reports this many replaced files as one "folder changed", so only a refresh shows them
    [Fact]
    public void Many_pictures_replaced_at_once_get_new_thumbnails()
    {
        const int count = 20;
        var src = Directory.CreateDirectory(Path.Combine(_root, "src")).FullName;
        var dst = Directory.CreateDirectory(Path.Combine(_root, "dst")).FullName;
        for (var i = 0; i < count; i++)
        {
            Picture(Path.Combine(src, $"p{i}.png"), Colors.Lime, new DateTime(2024, 5, 5));
            Picture(Path.Combine(dst, $"p{i}.png"), Colors.Red, new DateTime(2024, 5, 8));
        }
        Ui(() =>
        {
            ThumbnailService.Start();
            using var tab = new TabViewModel();
            var load = tab.NavigateAsync(ShellLocation.ResolveAsync(dst).GetAwaiter().GetResult()!);
            Pump(() => load.IsCompleted, 5);

            bool AllShow(string color)
            {
                foreach (var i in tab.Items) i.ImageSize = 96;
                return tab.Items.Select(i => Middle(i.LargeImage)).ToList() is { Count: count } shown && shown.All(c => c == color);
            }

            Pump(() => AllShow("255,0,0"), 10);
            Assert.True(AllShow("255,0,0"));

            var folder = ShellNative.TryParse(dst)!;
            var copy = FileOperations.SyncAsync([], Directory.GetFiles(src).Select(f => (ShellNative.TryParse(f)!, folder)).ToList(), IntPtr.Zero);
            Pump(() => copy.IsCompleted && AllShow("0,255,0"), 10);
            Assert.Equal(FileOpResult.Succeeded, copy.Result);
            Assert.All(Directory.GetFiles(src), f => Assert.Equal(File.ReadAllBytes(f), File.ReadAllBytes(Path.Combine(dst, Path.GetFileName(f)))));
            Assert.True(AllShow("0,255,0"));
        });
    }

    private static void Ui(Action test)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try { test(); }
            catch (Exception ex) { error = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }

    private static void Pump(Func<bool> done, double seconds)
    {
        for (var sw = Stopwatch.StartNew(); !done() && sw.Elapsed < TimeSpan.FromSeconds(seconds);)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (s, _) =>
            {
                ((DispatcherTimer)s!).Stop();
                frame.Continue = false;
            }, Dispatcher.CurrentDispatcher);
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
    }
}
