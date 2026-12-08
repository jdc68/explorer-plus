using ExplorerPlus.Core.Threading;
using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Shell;

public static class NetworkFolder
{
    private static readonly TimeSpan FastPoll = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SlowPoll = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FastFor = TimeSpan.FromMinutes(1);

    internal static StaWorkerPool Worker { get; } = new(1, "ShellNetwork");

    private static readonly object Gate = new();
    private static readonly List<Action> Listeners = [];
    private static Timer? _timer;
    private static DateTime _watchStart;

    // Network finds computers in the background and only the folder object that started looking sees them,
    // so it stays bound (on Worker only) while a tab shows it
    private static IShellFolder? _folder;
    private static Pidl? _pidl;
    private static string? _seen;

    public static IDisposable Watch(Action changed)
    {
        lock (Gate)
        {
            Listeners.Add(changed);
            if (_timer is null)
            {
                _watchStart = DateTime.UtcNow;
                _timer = new Timer(_ => Poll(), null, FastPoll, Timeout.InfiniteTimeSpan);
            }
        }
        return new Registration(() =>
        {
            lock (Gate)
            {
                if (!Listeners.Remove(changed) || Listeners.Count > 0) return;
                _timer?.Dispose();
                _timer = null;
            }
            _ = Worker.Run(ReleaseIfUnwatched);
        });
    }

    internal static IEnumerable<FolderEntry> Enumerate(Pidl pidl, CancellationToken ct)
    {
        var items = List(pidl, ct);
        if (!ct.IsCancellationRequested) _seen = Signature(items);
        ReleaseIfUnwatched();
        return items;
    }

    private static List<FolderEntry> List(Pidl pidl, CancellationToken ct)
    {
        if (_folder is null || _pidl is null || !_pidl.Equals(pidl))
        {
            ShellNative.Release(_folder);
            _folder = ShellNative.BindToFolder(pidl);
            _pidl = pidl;
        }
        return ShellFolderEnumerator.Enumerate(_folder, pidl, network: true, ct).ToList();
    }

    private static void Poll()
    {
        Worker.Run(() =>
        {
            if (_pidl is null || _seen is null) return;
            string now;
            try { now = Signature(List(_pidl, CancellationToken.None)); }
            catch { return; }
            if (now == _seen) return;
            _seen = now;
            Action[] listeners;
            lock (Gate) listeners = [.. Listeners];
            foreach (var l in listeners)
                try { l(); } catch { /* one tab's failure doesn't stop the others */ }
        }).ContinueWith(_ =>
        {
            lock (Gate) _timer?.Change(DateTime.UtcNow - _watchStart < FastFor ? FastPoll : SlowPoll, Timeout.InfiniteTimeSpan);
        }, TaskScheduler.Default);
    }

    private static void ReleaseIfUnwatched()
    {
        lock (Gate) if (Listeners.Count > 0) return;
        ShellNative.Release(_folder);
        _folder = null;
        _pidl = null;
        _seen = null;
    }

    private static string Signature(List<FolderEntry> items) =>
        string.Join('\n', items.Select(i => i.Name + '\t' + i.Section).Order(StringComparer.Ordinal));

    private sealed class Registration(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}
