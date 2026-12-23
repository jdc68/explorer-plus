using System.IO;
using ExplorerPlus.App.Services;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.App.ViewModels;

public sealed partial class TabViewModel
{
    // ---------- Folders expanded in the list (I61) ----------

    public static int MaxTreeRows { get; set; } = 20_000;

    private readonly Dictionary<string, Branch> _expanded = new(StringComparer.OrdinalIgnoreCase);
    private bool _isTree;
    private TreeWatcher? _treeWatch;
    private Task? _treeApply;
    private bool _treeChanged;
    private IReadOnlyList<ItemViewModel>? _pendingSelect;
    private bool _selectsInPlace;

    private sealed class Branch(ItemViewModel item, IDisposable sizes)
    {
        public ItemViewModel Item { get; set; } = item;
        public List<ItemViewModel>? Rows { get; set; } // null while it's being read
        public bool ChangedWhileRead { get; set; }
        public CancellationTokenSource Reading { get; } = new();

        public void Close()
        {
            Reading.Cancel();
            sizes.Dispose();
            Item.IsExpanded = false;
        }
    }

    public bool IsTree
    {
        get => _isTree;
        private set => Set(ref _isTree, value);
    }

    // the pane notes what is on screen and returns how to put it back
    public Func<Action?>? HoldScroll { get; set; }

    // called right before the listed items change; not while a folder opens or the filter is typed
    public Action? ItemsChanging { get; set; }

    // the selection asked for right now must not scroll the list
    public bool SelectsInPlace => _selectsInPlace;

    private IReadOnlyCollection<ItemViewModel> AllRows =>
        _expanded.Count == 0 ? _all : [.. _all, .. _expanded.Values.SelectMany(b => b.Rows ?? [])];

    private static string TreeKey(string path) => path.TrimEnd('\\');

    private static string SelectionKey(ItemViewModel item) => item.Entry.Path ?? item.Name;

    private Branch? BranchOf(string? path) =>
        path is not null && Path.GetDirectoryName(TreeKey(path)) is { } folder ? _expanded.GetValueOrDefault(TreeKey(folder)) : null;

    public Task ToggleExpandedAsync(ItemViewModel item) => item.IsExpanded ? CollapseAsync(item) : ExpandAsync(item);

    public async Task ExpandAsync(ItemViewModel item)
    {
        if (!_isTree || !item.HasChevron) return;
        var key = TreeKey(item.Entry.Path!);
        if (_expanded.ContainsKey(key)) return;
        var branch = new Branch(item, FolderSizeWatcher.Track(item.Entry.Path!));
        _expanded[key] = branch;
        item.IsExpanded = true;
        WatchTree();
        try
        {
            await _treeWatch!.Started;
            var others = _expanded.Values.Sum(b => b.Rows?.Count ?? 0);
            var rows = await ReadLevelAsync(item, MaxTreeRows - others, branch.Reading.Token);
            if (branch.Reading.IsCancellationRequested) return;
            branch.Rows = rows;
        }
        catch (Exception ex)
        {
            if (branch.Reading.IsCancellationRequested) return;
            Forget(key);
            Notice?.Invoke(ex.Message);
            return;
        }
        await ApplyViewAsync(keepSelection: true, filterOnly: true, keepScroll: true);
        if (branch.Reading.IsCancellationRequested) return;
        RequestFolderSizes(branch.Rows, restart: false);
        if (branch.ChangedWhileRead) ScheduleRefresh();
    }

    public async Task CollapseAsync(ItemViewModel item)
    {
        if (!item.IsExpanded || item.Entry.Path is not { } path) return;
        Forget(path);
        // a selection inside goes to the folder, as in Explorer's own tree
        List<ItemViewModel>? select = _selectedItems.Any(i => i.IsInside(item))
            ? [.. _selectedItems.Where(i => i != item && !i.IsInside(item)), item] : null;
        await ApplyViewAsync(keepSelection: true, select: select, filterOnly: true, keepScroll: true);
    }

    private async Task<List<ItemViewModel>> ReadLevelAsync(ItemViewModel folder, int room, CancellationToken ct)
    {
        var path = folder.Entry.Path!;
        var location = await ShellLocation.ResolveAsync(path) ?? throw new DirectoryNotFoundException($"“{folder.Name}” couldn't be opened.");
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var rows = new List<ItemViewModel>();
        await foreach (var batch in FolderLoader.LoadAsync(location, reading.Token))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var e in batch) rows.Add(NewItem(e, folder));
            if (rows.Count <= room) continue;
            reading.Cancel(); // the loader waits for a reader until then
            throw new InvalidOperationException($"“{folder.Name}” has too many items to show inside the list. Open it instead.");
        }
        ct.ThrowIfCancellationRequested();
        return rows;
    }

    // The open folders read again, parents first. Nothing changes on screen until AttachLevels
    private async Task<Dictionary<string, (ItemViewModel Item, List<ItemViewModel> Rows)>> RelistAsync(List<ItemViewModel> fresh, CancellationToken ct)
    {
        var levels = new Dictionary<string, (ItemViewModel, List<ItemViewModel>)>(StringComparer.OrdinalIgnoreCase);
        var folders = new Dictionary<string, ItemViewModel>(StringComparer.OrdinalIgnoreCase);
        void Know(List<ItemViewModel> rows)
        {
            foreach (var i in rows)
                if (i.HasChevron) folders.TryAdd(TreeKey(i.Entry.Path!), i);
        }
        Know(fresh);
        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var room = MaxTreeRows;
        // folders opened meanwhile are read too
        while (_expanded.Keys.Where(k => !tried.Contains(k)).MinBy(k => k.Length) is { } key)
        {
            tried.Add(key);
            if (!folders.TryGetValue(key, out var item)) continue;
            try
            {
                var rows = await ReadLevelAsync(item, room, ct);
                room -= rows.Count;
                levels[key] = (item, rows);
                Know(rows);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { Notice?.Invoke(ex.Message); }
        }
        return levels;
    }

    private void AttachLevels(Dictionary<string, (ItemViewModel Item, List<ItemViewModel> Rows)> levels)
    {
        foreach (var key in _expanded.Keys.ToList())
        {
            if (!_expanded.TryGetValue(key, out var branch)) continue; // went with a folder above
            if (!levels.TryGetValue(key, out var level)) { Forget(key); continue; }
            branch.Reading.Cancel();
            branch.Item = level.Item;
            branch.Rows = level.Rows;
            level.Item.IsExpanded = true;
        }
    }

    private void Forget(string? path)
    {
        if (path is null || _expanded.Count == 0) return;
        var folder = TreeKey(path);
        foreach (var key in _expanded.Keys.Where(k => IsSameOrInside(k, folder)).ToList())
            if (_expanded.Remove(key, out var branch)) branch.Close();
        WatchTree();
    }

    private void ForgetExpanded()
    {
        foreach (var branch in _expanded.Values) branch.Close();
        _expanded.Clear();
        WatchTree();
    }

    // only while folders are open, so a plain list costs nothing more
    private void WatchTree()
    {
        if (_expanded.Count == 0)
        {
            _treeWatch?.Dispose();
            _treeWatch = null;
            return;
        }
        _treeWatch ??= new TreeWatcher(_location!.FileSystemPath!, changes =>
        {
            if (changes is null) { ScheduleRefresh(); return; }
            foreach (var c in changes) OnShellChange(c);
        });
        _treeWatch.SetFolders(_expanded.Keys);
    }

    // open handles in this folder, let go while its drive is ejected
    internal void ReleaseWatches()
    {
        _treeWatch?.Dispose();
        _treeWatch = null;
        _gitVersion++;
        _gitWatch?.Dispose();
        _gitWatch = null;
    }

    internal void RestoreWatches()
    {
        if (_location is not { } location) return;
        WatchTree();
        if (_gitWatch is null) _ = FindRepositoryAsync(location);
    }

    private void UpdateTree()
    {
        var on = AppSettings.Current.ExpandFolders && Kind == LocationKind.Folder && _location is { IsFileSystemFolder: true }
                 && _viewMode == ViewMode.Details && _groupBy is null;
        // a filter shows the plain list, and clearing it the open folders again
        IsTree = on && ListFilter.Length == 0;
        if (on || _expanded.Count == 0) return;
        ForgetExpanded();
        _ = ApplyViewAsync(keepSelection: true);
    }

    private Dictionary<ItemViewModel, ItemViewModel[]>? SnapshotLevels()
    {
        if (_expanded.Count == 0) return null;
        var levels = new Dictionary<ItemViewModel, ItemViewModel[]>();
        foreach (var b in _expanded.Values)
            if (b.Rows is { Count: > 0 } rows) levels[b.Item] = rows.ToArray();
        return levels.Count > 0 ? levels : null;
    }

    private static ItemViewModel[] WithLevels(ItemViewModel[] top, Dictionary<ItemViewModel, ItemViewModel[]> levels, ItemComparer comparer,
        bool showHidden, bool showProtected)
    {
        var result = new List<ItemViewModel>(top.Length + levels.Values.Sum(l => l.Length));
        void Add(ItemViewModel[] level)
        {
            foreach (var item in level)
            {
                result.Add(item);
                if (!levels.TryGetValue(item, out var rows)) continue;
                var inside = rows.Where(i => PassesFilter(i, "", showHidden, showProtected)).ToArray();
                Array.Sort(inside, comparer);
                Add(inside);
            }
        }
        Add(top);
        return result.ToArray();
    }

    // many changes in a row are shown together
    private Task ApplyTreeAsync()
    {
        _treeChanged = true;
        return _treeApply is { IsCompleted: false } running ? running : _treeApply = Run();

        async Task Run()
        {
            while (_treeChanged)
            {
                await Task.Delay(40);
                _treeChanged = false;
                // the end of a load shows it all anyway
                if (!_isLoading) await ApplyViewAsync(keepSelection: true, filterOnly: true, keepScroll: true);
            }
        }
    }

    private async Task AddOrUpdateNestedAsync(string? path)
    {
        if (BranchOf(path) is not { } branch) return;
        if (branch.Rows is null) { branch.ChangedWhileRead = true; return; }
        var entry = await Task.Run(() => FastFolderEnumerator.Stat(path!));
        if (BranchOf(path) != branch || branch.Rows is not { } rows) return;
        if (entry is null) { RemoveNested(path); return; }
        var row = rows.Find(i => string.Equals(i.Name, entry.Name, StringComparison.OrdinalIgnoreCase));
        if (row is null) rows.Add(row = NewItem(entry, branch.Item));
        else
        {
            row.Update(entry);
            if (!row.IsFolder) Forget(path);
        }
        if (row.IsFolder) RequestFolderSizes([row], restart: false);
        await ApplyTreeAsync();
    }

    private void RemoveNested(string? path)
    {
        if (BranchOf(path) is not { } branch) return;
        if (branch.Rows is null) { branch.ChangedWhileRead = true; return; }
        var name = Path.GetFileName(TreeKey(path!));
        if (branch.Rows.RemoveAll(i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase)) == 0) return;
        Forget(path);
        _ = ApplyTreeAsync();
    }

    // a renamed folder stays open, with what was open inside it
    private async Task OnRenamedAsync(string dir, string? from, string? to)
    {
        var old = from is null ? null : TreeKey(from);
        var open = old is null || to is null ? []
            : _expanded.Keys.Where(k => IsSameOrInside(k, old)).OrderBy(k => k.Length).Select(k => TreeKey(to) + k[old.Length..]).ToList();
        var picked = BranchOf(from) is null ? null : _selectedItems.FirstOrDefault(i => SamePath(i.Entry.Path, from));
        var others = _selectedItems.Where(i => i != picked).ToList();
        Remove(dir, from);
        await AddOrUpdateAsync(dir, to);
        if (picked is not null && to is not null && FindByPath(to) is { } renamed) SelectionRequested?.Invoke([renamed, .. others]);
        foreach (var path in open)
            if (FindByPath(path) is { } folder) await ExpandAsync(folder);
    }
}
