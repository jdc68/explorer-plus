using System.Diagnostics;
using System.Windows.Threading;
using ExplorerPlus.App.Services;
using ExplorerPlus.Core.Shell;
using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Tests;

public class ShellNotifyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("epp-notify-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void Each_helper_call_reaches_a_watcher_on_the_folder()
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var watcher = (ShellChangeWatcher)Activator.CreateInstance(typeof(ShellChangeWatcher), nonPublic: true)!;
                var seen = new List<ShellChange>();
                using var watch = watcher.Watch(ShellNative.Parse(_root), false, SHCNE.ALLEVENTS, c => { lock (seen) seen.Add(c); });

                var file = Path.Combine(_root, "a.txt");
                var renamed = Path.Combine(_root, "b.txt");
                var dir = Path.Combine(_root, "d");
                var dirRenamed = Path.Combine(_root, "e");
                File.WriteAllText(file, "x");
                Directory.CreateDirectory(dir);

                bool Has(SHCNE kind, string? one, string? two = null)
                {
                    lock (seen)
                        return seen.Any(c => c.Event == kind && string.Equals(c.Path1, one, StringComparison.OrdinalIgnoreCase) &&
                                             (two is null || string.Equals(c.Path2, two, StringComparison.OrdinalIgnoreCase)));
                }

                void Expect(SHCNE kind, string one, string? two = null)
                {
                    for (var wait = Stopwatch.StartNew(); !Has(kind, one, two) && wait.Elapsed < TimeSpan.FromSeconds(10);) Pump(TimeSpan.FromMilliseconds(50));
                    lock (seen)
                        Assert.True(Has(kind, one, two), $"{kind} {one} {two}; seen: " + string.Join("; ", seen.Select(c => $"{c.Event} {c.Path1} {c.Path2}")));
                }

                ShellNotify.Created(file, false);
                Expect(SHCNE.CREATE, file);
                ShellNotify.Created(dir, true);
                Expect(SHCNE.MKDIR, dir);

                File.Move(file, renamed);
                ShellNotify.Renamed(file, renamed, false);
                Expect(SHCNE.RENAMEITEM, file, renamed);
                Directory.Move(dir, dirRenamed);
                ShellNotify.Renamed(dir, dirRenamed, true);
                Expect(SHCNE.RENAMEFOLDER, dir, dirRenamed);

                File.Delete(renamed);
                ShellNotify.Deleted(renamed, false);
                Expect(SHCNE.DELETE, renamed);
                Directory.Delete(dirRenamed);
                ShellNotify.Deleted(dirRenamed, true);
                Expect(SHCNE.RMDIR, dirRenamed);

                ShellNotify.UpdateDir(_root);
                Expect(SHCNE.UPDATEDIR, _root);
            }
            catch (Exception ex) { error = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }

    private static void Pump(TimeSpan time)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(time, DispatcherPriority.Background, (s, _) =>
        {
            ((DispatcherTimer)s!).Stop();
            frame.Continue = false;
        }, Dispatcher.CurrentDispatcher);
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
}
