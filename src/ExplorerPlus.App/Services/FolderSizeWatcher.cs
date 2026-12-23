using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.App.Services;

public static class FolderSizeWatcher
{
    private static readonly List<FileSystemWatcher> Watchers = [];
    private static readonly HashSet<string> Pending = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, int> Open = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, long> Touched = new(StringComparer.OrdinalIgnoreCase);
    // the index service reads the change journal every half second, so it is asked a second after a change
    private static readonly long IndexLag = Stopwatch.Frequency;
    private static readonly long ChangeLag = 2 * Stopwatch.Frequency;
    private static readonly List<ChangeWatch> Watches = [];
    private static DispatcherTimer? _timer;
    private static bool _started;

    /// <summary>
    /// Folders whose size may have changed since the last notification, coalesced, on the UI thread: cached sizes that
    /// were dropped, and the rows of tracked folders (or the folder itself) that something changed in.
    /// </summary>
    public static event Action<IReadOnlyCollection<string>>? Changed;

    public static void Start()
    {
        _timer?.Stop();
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(800), DispatcherPriority.Background, (_, _) => Flush(), Dispatcher.CurrentDispatcher);
        _timer.Start();
        if (_started) return;
        _started = true;
        FolderSizeService.Instance.Invalidated += path => { lock (Pending) Pending.Add(path); };
        FolderSizeService.Instance.Log += line =>
        {
            try
            {
                Directory.CreateDirectory(AppPaths.DataFolder);
                File.AppendAllText(Path.Combine(AppPaths.DataFolder, "folder-sizes.log"), $"{DateTime.Now:O} {line}{Environment.NewLine}");
            }
            catch (IOException) { }
        };

        // One recursive watcher per local drive (ReadDirectoryChangesW on the thread pool, never the UI thread).
        Task.Run(() =>
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType is DriveType.Fixed or DriveType.Removable && drive.IsReady) WatchDrive(drive.RootDirectory.FullName);
                }
                catch { }
            }
        });
    }

    private static void WatchDrive(string root)
    {
        try
        {
            var w = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            w.Created += (_, e) => { FolderSizeService.Instance.Invalidate(e.FullPath); Touch(e.FullPath); };
            w.Changed += (_, e) => { FolderSizeService.Instance.Invalidate(e.FullPath); Touch(e.FullPath); };
            w.Deleted += (_, e) => { FolderSizeService.Instance.Invalidate(e.FullPath, includeDescendants: true); Touch(e.FullPath); };
            w.Renamed += (_, e) =>
            {
                FolderSizeService.Instance.Invalidate(e.OldFullPath, includeDescendants: true);
                FolderSizeService.Instance.Invalidate(e.FullPath);
                Touch(e.OldFullPath);
                Touch(e.FullPath);
            };
            // Buffer overflow: we lost track, so nothing cached on this drive can be trusted.
            w.Error += (_, _) => FolderSizeService.Instance.Invalidate(root, includeDescendants: true);
            w.EnableRaisingEvents = true;
            lock (Watchers) Watchers.Add(w);
        }
        catch { /* a drive we can't watch just keeps the age limit */ }
    }

    // its handle keeps a drive from being ejected; returns the drives that were watched
    public static Task<IReadOnlyList<string>> ReleaseAsync(IReadOnlyList<string> roots) => Task.Run<IReadOnlyList<string>>(() =>
    {
        List<FileSystemWatcher> released;
        lock (Watchers)
        {
            released = Watchers.Where(w => roots.Contains(w.Path, StringComparer.OrdinalIgnoreCase)).ToList();
            foreach (var w in released) Watchers.Remove(w);
        }
        foreach (var w in released) w.Dispose();
        return released.Select(w => w.Path).ToList();
    });

    public static void WatchAgain(IReadOnlyList<string> roots) => Task.Run(() =>
    {
        foreach (var root in roots)
        {
            // changes in between went unseen
            FolderSizeService.Instance.Invalidate(root, includeDescendants: true);
            WatchDrive(root);
        }
    });

    public static IDisposable Track(string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(folder);
        lock (Open) Open[folder] = Open.GetValueOrDefault(folder) + 1;
        return new Tracking(folder);
    }

    private sealed class Tracking(string folder) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            lock (Open)
                if (--Open[folder] == 0) Open.Remove(folder);
        }
    }

    // changed runs on the UI thread about two seconds after the first change that counts, and at most that often
    public static IDisposable WatchChanges(string? scope, Func<string, bool> counts, Action changed)
    {
        var watch = new ChangeWatch(scope is null ? null : Path.TrimEndingDirectorySeparator(scope), counts, changed);
        lock (Open) Watches.Add(watch);
        return watch;
    }

    private sealed class ChangeWatch(string? scope, Func<string, bool> counts, Action changed) : IDisposable
    {
        public long Since; // under the Open lock; 0 while nothing waits

        public bool Matches(string path) => (scope is null || RowFor(path, scope) is not null) && counts(path);

        public void Fire() => changed();

        public void Dispose()
        {
            lock (Open) Watches.Remove(this);
        }
    }

    private static void Touch(string path)
    {
        lock (Open)
        {
            if (Open.Count == 0 && Watches.Count == 0) return;
            var now = Stopwatch.GetTimestamp();
            foreach (var folder in Open.Keys)
                if (RowFor(path, folder) is { } row) Touched.TryAdd(row, now);
            foreach (var watch in Watches)
                if (watch.Since == 0 && watch.Matches(path)) watch.Since = now;
        }
    }

    // the open folder's own entry that path is or lies in, or the folder itself
    internal static string? RowFor(string path, string folder)
    {
        if (!path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) return null;
        if (path.Length == folder.Length) return folder;
        var start = folder.Length;
        if (!folder.EndsWith('\\'))
        {
            if (path[start] != '\\') return null;
            start++;
        }
        var end = path.IndexOf('\\', start);
        return end < 0 ? path : path[..end];
    }

    /// <summary>Stops the flush timer while no window is open, so an idle background process doesn't wake up.</summary>
    public static void SetActive(bool active)
    {
        if (_timer is null) return;
        if (active) _timer.Start();
        else _timer.Stop();
    }

    private static void Flush()
    {
        var paths = new List<string>();
        var fire = new List<ChangeWatch>();
        lock (Pending)
        {
            paths.AddRange(Pending);
            Pending.Clear();
        }
        lock (Open)
        {
            var ready = Stopwatch.GetTimestamp() - IndexLag;
            foreach (var (path, at) in Touched)
                if (at <= ready) paths.Add(path);
            foreach (var path in paths) Touched.Remove(path);

            var due = Stopwatch.GetTimestamp() - ChangeLag;
            foreach (var watch in Watches)
                if (watch.Since != 0 && watch.Since <= due)
                {
                    watch.Since = 0;
                    fire.Add(watch);
                }
        }
        if (paths.Count > 0) Changed?.Invoke(paths);
        foreach (var watch in fire) watch.Fire();
    }
}
