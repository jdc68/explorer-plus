using System.Diagnostics;
using System.Windows.Threading;
using ExplorerPlus.App.Services;
using ExplorerPlus.App.ViewModels;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.Core.Tests;

public class FolderSizeWatcherTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("epp-sizewatch-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void Changes_below_an_open_folder_report_the_row_they_are_in()
    {
        var sub = Directory.CreateDirectory(Path.Combine(_root, "sub", "deep")).Parent!.FullName;
        var outside = Directory.CreateTempSubdirectory("epp-sizewatch-out-").FullName;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            var seen = new List<string>();
            void OnChanged(IReadOnlyCollection<string> paths) { lock (seen) seen.AddRange(paths); }
            FolderSizeWatcher.Changed += OnChanged;
            try
            {
                FolderSizeWatcher.Start();
                var tracking = FolderSizeWatcher.Track(_root + "\\");

                // the drive watchers start in the background, so keep writing until one is reported
                var n = 0;
                var until = Stopwatch.StartNew();
                while (!seen.Contains(sub, StringComparer.OrdinalIgnoreCase) && until.Elapsed < TimeSpan.FromSeconds(15))
                {
                    File.WriteAllText(Path.Combine(sub, "deep", $"f{n++}.txt"), "x");
                    File.WriteAllText(Path.Combine(outside, $"f{n}.txt"), "x");
                    Pump(TimeSpan.FromMilliseconds(300));
                }
                Assert.Contains(sub, seen, StringComparer.OrdinalIgnoreCase);
                Assert.DoesNotContain(seen, p => p.StartsWith(outside, StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(seen, p => p.StartsWith(Path.Combine(sub, "deep"), StringComparison.OrdinalIgnoreCase));

                File.WriteAllText(Path.Combine(_root, "top.txt"), "x");
                Pump(TimeSpan.FromSeconds(2.5));
                Assert.Contains(Path.Combine(_root, "top.txt"), seen, StringComparer.OrdinalIgnoreCase);

                tracking.Dispose();
                lock (seen) seen.Clear();
                File.WriteAllText(Path.Combine(sub, "deep", "after.txt"), "x");
                Pump(TimeSpan.FromSeconds(2.5));
                Assert.DoesNotContain(seen, p => p.StartsWith(_root, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex) { error = ex; }
            finally
            {
                FolderSizeWatcher.Changed -= OnChanged;
                FolderSizeWatcher.SetActive(false);
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Directory.Delete(outside, true);
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }

    [Fact]
    public void Change_watches_fire_once_for_changes_that_count() => RunSta(() =>
    {
        var skipped = Directory.CreateDirectory(Path.Combine(_root, "skip")).FullName;
        var counted = Directory.CreateDirectory(Path.Combine(_root, "count")).FullName;
        FolderSizeWatcher.Start();
        var fired = 0;
        var watch = FolderSizeWatcher.WatchChanges(_root, p => !p.StartsWith(skipped, StringComparison.OrdinalIgnoreCase), () => fired++);
        try
        {
            // the drive watchers start in the background, so keep writing until one is reported
            var n = 0;
            var until = Stopwatch.StartNew();
            while (fired == 0 && until.Elapsed < TimeSpan.FromSeconds(15))
            {
                File.WriteAllText(Path.Combine(skipped, $"s{n}.txt"), "x");
                File.WriteAllText(Path.Combine(counted, $"c{n++}.txt"), "x");
                Pump(TimeSpan.FromMilliseconds(500));
            }
            Assert.True(fired > 0);

            Pump(TimeSpan.FromSeconds(3.5));
            fired = 0;
            File.WriteAllText(Path.Combine(skipped, "only-skipped.txt"), "x");
            Pump(TimeSpan.FromSeconds(3.5));
            Assert.Equal(0, fired);

            var sw = Stopwatch.StartNew();
            for (var i = 0; i < 10; i++) File.WriteAllText(Path.Combine(counted, $"burst{i}.txt"), "x");
            while (fired == 0 && sw.Elapsed < TimeSpan.FromSeconds(6)) Pump(TimeSpan.FromMilliseconds(50));
            Assert.Equal(1, fired);
            Assert.InRange(sw.Elapsed.TotalSeconds, 1.9, 3.5);

            watch.Dispose();
            fired = 0;
            File.WriteAllText(Path.Combine(counted, "after.txt"), "x");
            Pump(TimeSpan.FromSeconds(3.5));
            Assert.Equal(0, fired);
        }
        finally { watch.Dispose(); }
    });

    [Fact]
    public void Recent_changes_tab_lists_new_files_by_itself()
    {
        var location = RecentChanges.Create(RecentSpan.FifteenMinutes,
            ShellLocation.ResolveAsync(_root).GetAwaiter().GetResult()!, includeAppData: true);
        // only with an index service that answers for the temp folder
        long[]? known = null;
        for (var wait = Stopwatch.StartNew(); wait.Elapsed < TimeSpan.FromSeconds(5) && known is not [>= 0]; Thread.Sleep(250))
        {
            known = IndexSearch.GetFolderSizesAsync([_root]).GetAwaiter().GetResult();
            if (known is null) return;
        }
        if (known is not [>= 0]) return;

        RunSta(() =>
        {
            FolderSizeWatcher.Start();
            using var tab = new TabViewModel();
            var load = tab.NavigateAsync(location);
            PumpUntil(() => load.IsCompleted);

            // the drive watchers start in the background, so keep adding files until the list follows
            var n = 0;
            var until = Stopwatch.StartNew();
            while (until.Elapsed < TimeSpan.FromSeconds(20) && !tab.Items.Any(i => i.Name.StartsWith("new")))
            {
                File.WriteAllText(Path.Combine(_root, $"new{n++}.txt"), "x");
                var step = Stopwatch.StartNew();
                while (step.Elapsed < TimeSpan.FromSeconds(5) && !tab.Items.Any(i => i.Name.StartsWith("new"))) Pump(TimeSpan.FromMilliseconds(50));
            }
            Assert.Contains(tab.Items, i => i.Name.StartsWith("new"));
        });
    }

    private static void RunSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try { action(); }
            catch (Exception ex) { error = ex; }
            finally
            {
                FolderSizeWatcher.SetActive(false);
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }

    [Fact]
    public void Index_sizes_in_an_open_folder_follow_changes()
    {
        var deep = Directory.CreateDirectory(Path.Combine(_root, "sub", "deep")).FullName;
        var sub = Path.GetDirectoryName(deep)!;
        File.WriteAllBytes(Path.Combine(sub, "a.bin"), new byte[1000]);
        // only with the index service running and covering the temp folder
        var until = Stopwatch.StartNew();
        long[]? indexed = null;
        while (until.Elapsed < TimeSpan.FromSeconds(5) && indexed is not [1000])
        {
            indexed = IndexSearch.GetFolderSizesAsync([sub]).GetAwaiter().GetResult();
            if (indexed is null) return;
            Thread.Sleep(250);
        }
        if (indexed is not [1000]) return;
        var location = ShellLocation.ResolveAsync(_root).GetAwaiter().GetResult()!;

        Exception? error = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try
            {
                FolderSizeWatcher.Start();
                using var tab = new TabViewModel();
                var load = tab.NavigateAsync(location);
                PumpUntil(() => load.IsCompleted && tab.Items.FirstOrDefault(i => i.Name == "sub")?.FolderSize == 1000);

                // two levels down, where the tab's own shell watch sees nothing; the drive watchers start in the
                // background, so keep writing until the row follows
                var row = tab.Items.First(i => i.Name == "sub");
                var written = 1000L;
                var waited = Stopwatch.StartNew();
                do
                {
                    File.WriteAllBytes(Path.Combine(deep, $"b{written}.bin"), new byte[100_000]);
                    written += 100_000;
                    var step = Stopwatch.StartNew();
                    while (row.FolderSize != written && step.Elapsed < TimeSpan.FromSeconds(3)) Pump(TimeSpan.FromMilliseconds(50));
                }
                while (row.FolderSize != written && waited.Elapsed < TimeSpan.FromSeconds(20));
                Assert.Equal(written, row.FolderSize);
            }
            catch (Exception ex) { error = ex; }
            finally
            {
                FolderSizeWatcher.SetActive(false);
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }

    private static void PumpUntil(Func<bool> done)
    {
        var until = Stopwatch.StartNew();
        while (!done())
        {
            if (until.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException();
            Pump(TimeSpan.FromMilliseconds(50));
        }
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
