using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using ExplorerPlus.App.ViewModels;
using ExplorerPlus.App.Views;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.App.Services;

public static class PerfProbe
{
    private static readonly string? Root = Environment.GetEnvironmentVariable("EXPLORERPLUS_PERF");
    private static readonly string Mode = Environment.GetEnvironmentVariable("EXPLORERPLUS_PERF_MODE") ?? "full";
    private static bool _attached;

    public static bool IsOn => Root is not null;

    public static void OnWindowLoaded(MainWindow window)
    {
        if (!IsOn || _attached) return;
        _attached = true;
        var rendered = new TaskCompletionSource<DateTime>();
        window.ContentRendered += (_, _) => rendered.TrySetResult(DateTime.Now);
        _ = RunAsync(window, rendered.Task);
    }

    private static async Task RunAsync(MainWindow window, Task<DateTime> rendered)
    {
        var result = new Dictionary<string, object?> { ["mode"] = Mode, ["machine"] = Environment.MachineName, ["cpus"] = Environment.ProcessorCount };
        try
        {
            await MeasureStartAsync(window, rendered, result);
            if (Mode == "full") await MeasureAllAsync(window, result);
            if (Mode == "filter") await MeasureFilterOnlyAsync(window, result);
            if (Mode == "menu") await MeasureMenusAsync(window, result, 15);
            if (Mode == "load") await MeasureLoadsAsync(window, result, 5);
            if (Mode == "tree") await MeasureTreeAsync(window, result);
            if (Mode == "motion") await MeasureMotionAsync(window, result);
            if (Mode == "thumbs") await MeasureThumbnailsAsync(window, result);
            if (Mode == "changes") await MeasureChangesAsync(window, result);
            if (Mode == "list") await MeasureListAsync(window, result);
        }
        catch (Exception ex) { result["error"] = ex.ToString(); }

        Directory.CreateDirectory(Root!);
        File.WriteAllText(Path.Combine(Root!, $"result-{Mode}.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        App.ExitAll();
    }

    private static async Task MeasureStartAsync(MainWindow window, Task<DateTime> rendered, Dictionary<string, object?> result)
    {
        var started = Process.GetCurrentProcess().StartTime;
        var tab = window.PerfTab ?? await WithTimeout(FirstTab(window), 20);
        if (tab.Items.Count == 0) await WithTimeout(FirstRows(tab), 20);
        await Rendered();
        var rows = DateTime.Now;
        result["firstRowsUtc"] = rows.ToUniversalTime().ToString("O");
        result["startToFirstRowsMs"] = (rows - started).TotalMilliseconds;
        result["startToWindowMs"] = ((await WithTimeout(rendered, 20)) - started).TotalMilliseconds;
        await WithTimeout(Loaded(tab), 20);
        result["startToFullListMs"] = (DateTime.Now - started).TotalMilliseconds;
    }

    private static async Task MeasureAllAsync(MainWindow window, Dictionary<string, object?> result)
    {
        var vm = window.ViewModel;
        var tab = window.PerfTab!;
        var mid = await Resolve(Path.Combine(Root!, "10k"));

        // Memory first, before the big folders have been through the heap
        await Task.Delay(TimeSpan.FromSeconds(30));
        result["memory1Tab"] = Memory();
        await vm.OpenTabAsync(@"C:\Windows");
        await vm.OpenTabAsync(Environment.SystemDirectory);
        await Task.Delay(TimeSpan.FromSeconds(30));
        result["memory3Tabs"] = Memory();
        while (vm.Tabs.Count > 1) vm.CloseTab(vm.Tabs[^1]);
        tab = window.PerfTab!;

        await Navigate(tab, mid);
        await Task.Delay(2000);
        result["filter10k"] = await MeasureFilterAsync(window, tab);
        result["scroll10k"] = await window.MeasureScrollAsync();

        await MeasureMenusAsync(window, result, 6);

        await MeasureLoadsAsync(window, result, 3);
        await MeasureTreeAsync(window, result);
    }

    // 10,000 rows expanded in a small folder, and 100 in the 100,000-file one
    private static async Task MeasureTreeAsync(MainWindow window, Dictionary<string, object?> result)
    {
        var tab = window.PerfTab!;
        var small = Path.Combine(Root!, "100k", "inside");
        Directory.CreateDirectory(small);
        for (var i = 0; i < 100; i++) File.WriteAllText(Path.Combine(small, $"in{i}.txt"), "");
        AppSettings.Current.ExpandFolders = true;
        try
        {
            await Navigate(tab, await Resolve(Root!));
            result["tree10k"] = await Toggle(tab, "10k");
            result["treeScroll10k"] = await window.MeasureScrollAsync();
            await Toggle(tab, "10k");
            await Navigate(tab, await Resolve(Path.Combine(Root!, "100k")));
            await Task.Delay(1500);
            var runs = new List<object>();
            for (var i = 0; i < 6; i++) runs.Add(await Toggle(tab, "inside"));
            result["treeIn100k"] = runs;
        }
        finally
        {
            AppSettings.Current.ExpandFolders = false;
            Directory.Delete(small, true);
        }
    }

    private static async Task<object> Toggle(TabViewModel tab, string name)
    {
        using var lag = new UiLagMonitor(Dispatcher.CurrentDispatcher);
        var row = tab.Items.First(i => i.Name == name);
        var watch = Stopwatch.StartNew();
        await tab.ToggleExpandedAsync(row);
        await Rendered();
        var ms = watch.Elapsed.TotalMilliseconds;
        await Task.Delay(500);
        return new { ms, shown = tab.Items.Count, maxUiLagMs = lag.MaxMs };
    }

    private static async Task MeasureLoadsAsync(MainWindow window, Dictionary<string, object?> result, int count)
    {
        var tab = window.PerfTab!;
        var big = await Resolve(Path.Combine(Root!, "100k"));
        var mid = await Resolve(Path.Combine(Root!, "10k"));
        var bigRuns = new List<object>();
        var midRuns = new List<object>();
        for (var i = 0; i < count; i++)
        {
            bigRuns.Add(await Navigate(tab, big));
            await Task.Delay(1500);
            midRuns.Add(await Navigate(tab, mid));
            await Task.Delay(1500);
        }
        result["open100k"] = bigRuns;
        result["open10k"] = midRuns;
    }

    // the same folders with animations on and off in turn, and the frames while a folder slides in
    private static async Task MeasureMotionAsync(MainWindow window, Dictionary<string, object?> result)
    {
        var tab = window.PerfTab!;
        var parent = await Resolve(Root!);
        // opens as large icons, so the list changes its template on the way
        var pictures = Path.Combine(Root!, "pictures");
        Directory.CreateDirectory(pictures);
        for (var i = 0; i < 40; i++) File.WriteAllText(Path.Combine(pictures, $"p{i}.jpg"), "");
        var folders = new[] { await Resolve(Path.Combine(Root!, "10k")), parent, await Resolve(Path.Combine(Root!, "100k")), parent, await Resolve(pictures), parent };
        await Navigate(tab, folders[0]);
        await Task.Delay(1500);
        var before = AppSettings.Current.Animations;
        var runs = new List<object>();
        try
        {
            for (var i = 0; i < 12; i++)
            {
                var on = AppSettings.Current.Animations = i % 4 is 0 or 3;
                foreach (var folder in folders.Skip(1).Append(folders[0]))
                {
                    var frames = new List<double>();
                    var watch = Stopwatch.StartNew();
                    var started = Stopwatch.GetTimestamp();
                    EventHandler tick = (_, _) => { if (frames.Count == 0 || watch.Elapsed.TotalMilliseconds > frames[^1]) frames.Add(watch.Elapsed.TotalMilliseconds); };
                    var first = FirstRows(tab);
                    var load = tab.NavigateAsync(folder);
                    await WithTimeout(first, 30);
                    // a running slide draws again before Rendered() gets its turn, so the first layout is what compares
                    var laidOut = await WithTimeout(window.PerfLaidOutAsync(), 5);
                    var firstMs = Stopwatch.GetElapsedTime(started, laidOut).TotalMilliseconds;
                    var view = window.PerfView();
                    System.Windows.Media.CompositionTarget.Rendering += tick;
                    await Task.Delay(250);
                    System.Windows.Media.CompositionTarget.Rendering -= tick;
                    await WithTimeout(load, 60);
                    var gaps = frames.Zip(frames.Skip(1), (a, b) => b - a).Order().ToList();
                    runs.Add(new
                    {
                        on, view, after = window.PerfView(), folder = Path.GetFileName(folder.FileSystemPath), firstRowsMs = firstMs, frames = gaps.Count,
                        medianFrameMs = gaps.Count == 0 ? 0 : gaps[gaps.Count / 2], worstFrameMs = gaps.Count == 0 ? 0 : gaps[^1], over20ms = gaps.Count(g => g > 20),
                    });
                    await Task.Delay(450);
                }
            }
        }
        finally { AppSettings.Current.Animations = before; }
        result["motion"] = runs;
    }

    // rows and icons moving to new places, with animations on and off in turn
    private static async Task MeasureChangesAsync(MainWindow window, Dictionary<string, object?> result)
    {
        var tab = window.PerfTab!;
        var (animations, expand) = (AppSettings.Current.Animations, AppSettings.Current.ExpandFolders);
        AppSettings.Current.ExpandFolders = true;
        var folder = Path.Combine(Root!, "changes");
        Directory.CreateDirectory(Path.Combine(folder, "a"));
        for (var i = 0; i < 12; i++) File.WriteAllText(Path.Combine(folder, "a", $"in{i}.txt"), "");
        for (var i = 0; i < 200; i++) File.WriteAllText(Path.Combine(folder, $"f{i:000}.txt"), new string('x', i * 7919 % 200));
        var width = window.Width;
        var runs = new List<object>();
        try
        {
            async Task Run(string what, Func<Task> change)
            {
                for (var i = 0; i < 12; i++)
                {
                    AppSettings.Current.Animations = i % 4 is 0 or 3;
                    var frames = new List<double>();
                    var watch = Stopwatch.StartNew();
                    EventHandler tick = (_, _) => { if (frames.Count == 0 || watch.Elapsed.TotalMilliseconds > frames[^1]) frames.Add(watch.Elapsed.TotalMilliseconds); };
                    var started = Stopwatch.GetTimestamp();
                    await change();
                    var ms = Stopwatch.GetElapsedTime(started, await WithTimeout(window.PerfLaidOutAsync(), 5)).TotalMilliseconds;
                    var moving = window.PerfMoving;
                    System.Windows.Media.CompositionTarget.Rendering += tick;
                    await Task.Delay(250);
                    System.Windows.Media.CompositionTarget.Rendering -= tick;
                    var gaps = frames.Zip(frames.Skip(1), (a, b) => b - a).Order().ToList();
                    runs.Add(new { what, on = AppSettings.Current.Animations, moving, ms, medianFrameMs = gaps.Count == 0 ? 0 : gaps[gaps.Count / 2], worstFrameMs = gaps.Count == 0 ? 0 : gaps[^1] });
                    await Task.Delay(400);
                }
            }
            await Navigate(tab, await Resolve(folder));
            tab.SetViewMode(ViewMode.Details);
            await Task.Delay(1000);
            await Run("expand", () => tab.ToggleExpandedAsync(tab.Items.First(i => i.Name == "a")));
            tab.SetViewMode(ViewMode.SmallIcons);
            await Task.Delay(1000);
            await Run("sort", () => { tab.SortBy(tab.SortKey == "Name" ? "Size" : "Name"); return Task.CompletedTask; });
            await Run("resize", () => { window.Width = window.Width == width ? width - 260 : width; return Task.CompletedTask; });
        }
        finally
        {
            window.Width = width;
            (AppSettings.Current.Animations, AppSettings.Current.ExpandFolders) = (animations, expand);
            Directory.Delete(folder, true);
        }
        result["changes"] = runs;
    }

    // a folder of pictures whose thumbnails have to be read again, with animations on and off in turn
    private static async Task MeasureThumbnailsAsync(MainWindow window, Dictionary<string, object?> result)
    {
        var tab = window.PerfTab!;
        var folder = Path.Combine(Root!, "thumbs");
        Directory.CreateDirectory(folder);
        var random = new Random(1);
        for (var i = 0; i < 150; i++)
        {
            var pixels = new byte[640 * 480 * 3];
            var (r, g, b) = (random.Next(256), random.Next(256), random.Next(256));
            for (var p = 0; p < pixels.Length; p += 3) (pixels[p], pixels[p + 1], pixels[p + 2]) = ((byte)(b + p / 9000), (byte)g, (byte)(r + p / 5000));
            var encoder = new System.Windows.Media.Imaging.JpegBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(
                System.Windows.Media.Imaging.BitmapSource.Create(640, 480, 96, 96, System.Windows.Media.PixelFormats.Bgr24, null, pixels, 640 * 3)));
            using var file = File.Create(Path.Combine(folder, $"p{i:000}.jpg"));
            encoder.Save(file);
        }
        var before = AppSettings.Current.Animations;
        var (parent, pictures) = (await Resolve(Root!), await Resolve(folder));
        var runs = new List<object>();
        try
        {
            for (var i = 0; i < 17; i++)
            {
                AppSettings.Current.Animations = i % 4 is 0 or 3;
                await Navigate(tab, parent);
                await Task.Delay(500);
                foreach (var file in Directory.EnumerateFiles(folder)) ThumbnailService.Invalidate(file);
                var frames = new List<double>();
                var watch = Stopwatch.StartNew();
                EventHandler tick = (_, _) => { if (frames.Count == 0 || watch.Elapsed.TotalMilliseconds > frames[^1]) frames.Add(watch.Elapsed.TotalMilliseconds); };
                var load = tab.NavigateAsync(pictures);
                System.Windows.Media.CompositionTarget.Rendering += tick;
                double done = 0;
                while (done == 0 && watch.ElapsedMilliseconds < 5000)
                {
                    await Task.Delay(10);
                    if (tab.Items.Count > 20 && tab.Items.Take(20).All(t => ThumbnailService.TryGet(ThumbnailService.KeyOf(t.Entry), UiScale.Pixels(t.ImageSize)) is not null)) done = watch.Elapsed.TotalMilliseconds;
                }
                await Task.Delay(400);
                System.Windows.Media.CompositionTarget.Rendering -= tick;
                await WithTimeout(load, 60);
                var gaps = frames.Zip(frames.Skip(1), (a, b) => b - a).Order().ToList();
                if (i > 0) runs.Add(new { on = AppSettings.Current.Animations, first20Ms = done, frames = gaps.Count, medianFrameMs = gaps[gaps.Count / 2], p95FrameMs = gaps[gaps.Count * 95 / 100], worstFrameMs = gaps[^1] });
            }
        }
        finally
        {
            AppSettings.Current.Animations = before;
            Directory.Delete(folder, true);
        }
        result["thumbs"] = runs;
    }

    private static async Task MeasureMenusAsync(MainWindow window, Dictionary<string, object?> result, int count)
    {
        var tab = window.PerfTab!;
        if (tab.Location?.FileSystemPath != Path.Combine(Root!, "10k")) await Navigate(tab, await Resolve(Path.Combine(Root!, "10k")));
        var item = tab.Items.FirstOrDefault(i => !i.IsFolder) ?? throw new InvalidOperationException("no file to open a menu on");
        var menus = new List<double?>();
        for (var i = 0; i < count; i++)
        {
            menus.Add(await window.MeasureItemMenuAsync(item));
            await Task.Delay(300);
        }
        result["itemMenuMs"] = menus;
    }

    // only keystrokes, for a profiler trace
    private static async Task MeasureFilterOnlyAsync(MainWindow window, Dictionary<string, object?> result)
    {
        var tab = window.PerfTab!;
        await Navigate(tab, await Resolve(Path.Combine(Root!, "10k")));
        await Task.Delay(2000);
        var samples = new List<object>();
        for (var i = 0; i < 6; i++) samples.AddRange(await MeasureFilterAsync(window, tab, pause: 100));
        result["filter10k"] = samples;
        var refine = new List<object>();
        for (var i = 0; i < 6; i++) refine.AddRange(await MeasureFilterAsync(window, tab, ["5", "55", "555", "55", "5", ""], pause: 100));
        result["refine10k"] = refine;
        result["scroll10k"] = await window.MeasureScrollAsync();
    }

    private static async Task MeasureListAsync(MainWindow window, Dictionary<string, object?> result)
    {
        var tab = window.PerfTab!;
        await Navigate(tab, await Resolve(Path.Combine(Root!, "10k")));
        tab.SetViewMode(ViewMode.List);
        await Task.Delay(2000);
        result["listScroll10k"] = await window.MeasureListScrollAsync();
    }

    private static async Task<List<object>> MeasureFilterAsync(MainWindow window, TabViewModel tab, int pause = 500)
    {
        var samples = new List<object>();
        foreach (var text in new[] { "7", "q", ".", "3", "z" })
            samples.AddRange(await MeasureFilterAsync(window, tab, [text, ""], pause));
        return samples;
    }

    private static async Task<List<object>> MeasureFilterAsync(MainWindow window, TabViewModel tab, string[] typing, int pause)
    {
        var samples = new List<object>();
        foreach (var typed in typing)
        {
            var changed = ViewApplied(tab);
            var watch = Stopwatch.StartNew();
            window.SetFilterBoxText(typed);
            await WithTimeout(changed, 5);
            await Rendered();
            var ms = watch.Elapsed.TotalMilliseconds;
            // cache rows and UI Automation updates come after the first frame
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            samples.Add(new { text = typed, ms, busyMs = watch.Elapsed.TotalMilliseconds, shown = tab.Items.Count });
            await Task.Delay(pause);
        }
        return samples;
    }

    private static async Task<object> Navigate(TabViewModel tab, ShellLocation location)
    {
        using var lag = new UiLagMonitor(Dispatcher.CurrentDispatcher);
        var pause = GC.GetTotalPauseDuration();
        var gcs = new[] { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) };
        var first = FirstRows(tab);
        var watch = Stopwatch.StartNew();
        var load = tab.NavigateAsync(location);
        await WithTimeout(first, 30);
        await Rendered();
        var firstMs = watch.Elapsed.TotalMilliseconds;
        await WithTimeout(load, 60);
        await Rendered();
        return new
        {
            firstRowsMs = firstMs, fullListMs = watch.Elapsed.TotalMilliseconds, items = tab.Items.Count, maxUiLagMs = lag.MaxMs, uiLagsOver50ms = lag.Over50,
            gcPauseMs = (GC.GetTotalPauseDuration() - pause).TotalMilliseconds,
            gcs = $"{GC.CollectionCount(0) - gcs[0]}/{GC.CollectionCount(1) - gcs[1]}/{GC.CollectionCount(2) - gcs[2]}",
        };
    }

    private static async Task<ShellLocation> Resolve(string path) =>
        await ShellLocation.ResolveAsync(path) ?? throw new DirectoryNotFoundException(path);

    private static object Memory()
    {
        var p = Process.GetCurrentProcess();
        p.Refresh();
        return new
        {
            workingSetMb = p.WorkingSet64 / 1048576.0,
            privateMb = p.PrivateMemorySize64 / 1048576.0,
            managedHeapMb = GC.GetTotalMemory(false) / 1048576.0,
        };
    }

    // layout runs at Render priority, so a Loaded-priority call comes after the frame is laid out
    private static Task Rendered() => Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded).Task;

    private static Task<TabViewModel> FirstTab(MainWindow window)
    {
        var done = new TaskCompletionSource<TabViewModel>();
        PropertyChangedEventHandler? handler = null;
        handler = (_, _) =>
        {
            if (window.PerfTab is not { } tab) return;
            window.ViewModel.PropertyChanged -= handler;
            done.TrySetResult(tab);
        };
        window.ViewModel.PropertyChanged += handler;
        return done.Task;
    }

    private static Task FirstRows(TabViewModel tab)
    {
        var done = new TaskCompletionSource();
        NotifyCollectionChangedEventHandler? handler = null;
        handler = (_, _) =>
        {
            if (tab.Items.Count == 0) return;
            tab.Items.CollectionChanged -= handler;
            done.TrySetResult();
        };
        tab.Items.CollectionChanged += handler;
        return done.Task;
    }

    private static Task ItemsReset(TabViewModel tab)
    {
        var done = new TaskCompletionSource();
        NotifyCollectionChangedEventHandler? handler = null;
        handler = (_, _) =>
        {
            tab.Items.CollectionChanged -= handler;
            done.TrySetResult();
        };
        tab.Items.CollectionChanged += handler;
        return done.Task;
    }

    // a filter that leaves the same items doesn't reset the list (I29), so this waits for the apply itself
    private static Task ViewApplied(TabViewModel tab)
    {
        var done = new TaskCompletionSource();
        PropertyChangedEventHandler? handler = null;
        handler = (_, e) =>
        {
            if (e.PropertyName != nameof(TabViewModel.ShowEmptyMessage)) return;
            tab.PropertyChanged -= handler;
            done.TrySetResult();
        };
        tab.PropertyChanged += handler;
        return done.Task;
    }

    private static Task Loaded(TabViewModel tab)
    {
        if (!tab.IsLoading) return Task.CompletedTask;
        var done = new TaskCompletionSource();
        PropertyChangedEventHandler? handler = null;
        handler = (_, e) =>
        {
            if (e.PropertyName != nameof(TabViewModel.IsLoading) || tab.IsLoading) return;
            tab.PropertyChanged -= handler;
            done.TrySetResult();
        };
        tab.PropertyChanged += handler;
        return done.Task;
    }

    private static async Task WithTimeout(Task task, int seconds)
    {
        if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(seconds))) != task) throw new TimeoutException($"waited {seconds} s");
        await task;
    }

    private static async Task<T> WithTimeout<T>(Task<T> task, int seconds)
    {
        await WithTimeout((Task)task, seconds);
        return await task;
    }

    private sealed class UiLagMonitor : IDisposable
    {
        private volatile bool _stop;
        private long _waitingSince;
        private double _maxMs;

        // includes a wait still running, so a stall at the very end counts
        public double MaxMs => Math.Max(_maxMs, Interlocked.Read(ref _waitingSince) is var t and > 0 ? Stopwatch.GetElapsedTime(t).TotalMilliseconds : 0);
        public int Over50 { get; private set; }

        public UiLagMonitor(Dispatcher dispatcher)
        {
            new Thread(() =>
            {
                while (!_stop)
                {
                    var start = Stopwatch.GetTimestamp();
                    Interlocked.Exchange(ref _waitingSince, start);
                    dispatcher.InvokeAsync(() => { }, DispatcherPriority.Input).Wait();
                    Interlocked.Exchange(ref _waitingSince, 0);
                    var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (ms > _maxMs) _maxMs = ms;
                    if (ms > 50) Over50++;
                    Thread.Sleep(10);
                }
            }) { IsBackground = true }.Start();
        }

        // no Join: the thread may be waiting on this (UI) thread
        public void Dispose() => _stop = true;
    }
}
