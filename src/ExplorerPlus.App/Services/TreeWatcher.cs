using System.IO;
using ExplorerPlus.Interop;

namespace ExplorerPlus.App.Services;

// Changes in folders expanded in the list. One handle on the shown folder: a watch on a folder inside it would keep
// everything above that folder from being renamed, and the shell's own recursive watch hears nothing while another
// tab watches the same folder
public sealed class TreeWatcher : IDisposable
{
    private const int Limit = 1000; // more at once: read the folders again instead

    private readonly List<ShellChange> _changes = [];
    private readonly HashSet<ShellChange> _updates = [];
    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    private readonly Action<IReadOnlyList<ShellChange>?> _changed;
    private FileSystemWatcher? _watcher;
    private bool _posted;
    private bool _lost;
    private bool _disposed;
    private volatile HashSet<string> _folders = [];

    // changed runs on this thread; null when it lost track
    public TreeWatcher(string root, Action<IReadOnlyList<ShellChange>?> changed)
    {
        _changed = changed;
        Started = Task.Run(() => Start(root));
    }

    public Task Started { get; }

    public void SetFolders(IEnumerable<string> folders) => _folders = new HashSet<string>(folders, StringComparer.OrdinalIgnoreCase);

    private void Start(string root)
    {
        try
        {
            var watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.Attributes,
            };
            watcher.Created += (_, e) => Add(new ShellChange(SHCNE.CREATE, e.FullPath, null));
            watcher.Deleted += (_, e) => Add(new ShellChange(SHCNE.DELETE, e.FullPath, null));
            watcher.Changed += (_, e) => Add(new ShellChange(SHCNE.UPDATEITEM, e.FullPath, null));
            watcher.Renamed += (_, e) => Add(new ShellChange(SHCNE.RENAMEITEM, e.OldFullPath, e.FullPath));
            watcher.Error += (_, _) => Lose();
            watcher.EnableRaisingEvents = true;
            lock (_changes)
            {
                if (!_disposed) { _watcher = watcher; return; }
            }
            watcher.Dispose();
        }
        catch { /* a folder that can't be watched still has F5 */ }
    }

    private void Add(ShellChange change)
    {
        if (Path.GetDirectoryName(change.Path1) is not { } folder || !_folders.Contains(Path.TrimEndingDirectorySeparator(folder))) return;
        lock (_changes)
        {
            if (_lost || change.Event == SHCNE.UPDATEITEM && !_updates.Add(change)) return;
            _changes.Add(change);
            if (_changes.Count > Limit) _lost = true;
            Post();
        }
    }

    private void Lose()
    {
        lock (_changes)
        {
            _lost = true;
            Post();
        }
    }

    private void Post()
    {
        if (_posted) return;
        _posted = true;
        Task.Delay(100).ContinueWith(_ => _ui?.Post(_ => Flush(), null), TaskScheduler.Default);
    }

    private void Flush()
    {
        ShellChange[]? changes;
        lock (_changes)
        {
            changes = _lost ? null : _changes.ToArray();
            _changes.Clear();
            _updates.Clear();
            _posted = _lost = false;
            if (_disposed) return;
        }
        _changed(changes);
    }

    public void Dispose()
    {
        FileSystemWatcher? watcher;
        lock (_changes)
        {
            _disposed = true;
            watcher = _watcher;
            _watcher = null;
        }
        // closing a handle can wait for a network drive
        if (watcher is not null) Task.Run(watcher.Dispose);
    }
}
