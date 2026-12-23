using System.Buffers.Binary;
using System.IO.Enumeration;
using System.Security.AccessControl;
using System.Security.Principal;
using ExplorerPlus.Interop;
using Microsoft.Win32.SafeHandles;

namespace ExplorerPlus.Core.Shell;

internal sealed record BinTotal(long Bytes, long Items);

internal sealed class BinUsage : IDisposable
{
    internal static readonly Lazy<string?> Sid = new(() => WindowsIdentity.GetCurrent().User?.Value);
    private static readonly Dictionary<string, BinUsage> Bins = new(StringComparer.OrdinalIgnoreCase);
    private const int FlushDelayMs = 500;

    private readonly object _gate = new();
    private readonly object _flushing = new();
    private readonly object _evicting = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _dirty = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _unread = new(StringComparer.OrdinalIgnoreCase);
    private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Timer _timer;
    private FileSystemWatcher? _watcher;
    private bool _ready, _failed, _summing, _stale;
    private long _bytes, _items, _unknown;

    internal BinUsage(string folder)
    {
        Folder = folder;
        _timer = new Timer(_ => Flush());
    }

    internal string Folder { get; }

    internal Task Ready => _first.Task;

    // null while the first sum runs, after a $I it can't read, or when watching failed
    internal BinTotal? Total
    {
        get
        {
            Flush();
            lock (_gate) return _ready && !_failed && _unknown == 0 ? new BinTotal(_bytes, _items) : null;
        }
    }

    internal static string? FolderOf(string root) => Sid.Value is { } sid ? Path.Combine(root, "$Recycle.Bin", sid) : null;

    internal static BinUsage For(string folder)
    {
        lock (Bins)
        {
            if (Bins.TryGetValue(folder, out var usage)) return usage;
            Bins[folder] = usage = new BinUsage(folder);
            usage.Start();
            return usage;
        }
    }

    // the user's bin on a fixed NTFS drive; null where the shell keeps the count
    internal static BinUsage? ForRoot(string root)
    {
        if (FolderOf(root) is not { } folder) return null;
        lock (Bins)
            if (Bins.TryGetValue(folder, out var known)) return known;
        if (Kernel32.GetDriveTypeW(root) != VolumeNative.DRIVE_FIXED) return null;
        var fs = new char[32];
        if (!VolumeNative.GetVolumeInformationW(root, null, 0, out _, out _, out _, fs, fs.Length) || new string(fs).TrimEnd('\0') != "NTFS") return null;
        return IsSafe(folder) ? For(folder) : null;
    }

    // a junction, or a folder another user made first, would send our items elsewhere
    internal static bool IsSafe(string folder)
    {
        try
        {
            var info = new DirectoryInfo(folder);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                info.Parent is not { } bin || bin.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            return info.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner &&
                (owner.Value == Sid.Value || owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException) { return false; }
    }

    // the size a $I holds, version 1 (Vista to 8) or 2 (10 and later); -1 for anything else
    internal static long SizeIn(ReadOnlySpan<byte> head, long length)
    {
        if (head.Length < 24) return -1;
        var size = BinaryPrimitives.ReadInt64LittleEndian(head[8..]);
        var valid = BinaryPrimitives.ReadInt64LittleEndian(head) switch
        {
            1 => length == 544,
            2 => head.Length >= 28 && length == 28 + BinaryPrimitives.ReadInt32LittleEndian(head[24..]) * 2L,
            _ => false,
        };
        return valid && size >= 0 ? size : -1;
    }

    // the drive is about to be ejected; the next question starts a new count
    internal static void Release(string root)
    {
        BinUsage? known = null;
        if (FolderOf(root) is { } folder)
            lock (Bins) Bins.TryGetValue(folder, out known);
        known?.Dispose();
    }

    internal void Added(string binPath, long size)
    {
        if (Id(Path.GetFileName(binPath)) is not { } id) return;
        lock (_gate)
        {
            if (_ready) Set(id, new Entry(true, true, size, DateTime.UtcNow.ToFileTimeUtc()));
            else _dirty.Add(id);
        }
    }

    // as Windows does: the oldest items go for good until the batch fits; false leaves the batch to the shell
    internal bool MakeRoom(long batch, long capacity)
    {
        lock (_evicting)
        {
            Flush();
            long need;
            List<(string Id, Entry Entry)> oldest;
            lock (_gate)
            {
                if (!_ready || _failed || _unknown > 0 || batch > capacity) return false;
                need = _bytes + batch - capacity;
                if (need <= 0) return true;
                oldest = _entries.Where(e => e.Value is { Info: true, Item: true }).Select(e => (e.Key, e.Value))
                    .OrderBy(e => e.Value.Deleted).ThenBy(e => e.Key, StringComparer.OrdinalIgnoreCase).ToList();
            }
            foreach (var (id, entry) in oldest)
            {
                if (need <= 0) break;
                if (!Evict(id)) return false;
                need -= entry.Size;
            }
            return need <= 0;
        }
    }

    // the item before its $I, so a failure never leaves an item the bin can't list
    private bool Evict(string id)
    {
        var item = Path.Combine(Folder, "$R" + id);
        var gone = FastDelete.DeleteTree(item);
        lock (_gate)
        {
            if (!gone)
            {
                _dirty.Add(id);
                return false;
            }
            var infoGone = FastDelete.DeleteOne(@"\\?\" + Path.Combine(Folder, "$I" + id)) == 0;
            Set(id, infoGone ? Entry.None : new Entry(true, false, -1, 0));
            return true;
        }
    }

    internal void Start()
    {
        try
        {
            var watcher = new FileSystemWatcher(Folder)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            watcher.Created += OnChanged;
            watcher.Deleted += OnChanged;
            watcher.Changed += OnChanged;
            watcher.Renamed += (_, e) =>
            {
                Touch(e.OldName);
                OnChanged(null, e);
            };
            watcher.Error += (_, _) => Resum();
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            Fail();
            return;
        }
        Resum();
    }

    public void Dispose()
    {
        lock (Bins)
            if (Bins.TryGetValue(Folder, out var known) && known == this) Bins.Remove(Folder);
        _watcher?.Dispose();
        _timer.Dispose();
    }

    private void OnChanged(object? sender, FileSystemEventArgs e) => Touch(e.Name);

    private void Touch(string? name)
    {
        if (Id(name) is not { } id) return;
        lock (_gate) _dirty.Add(id);
        try { _timer.Change(FlushDelayMs, Timeout.Infinite); } catch (ObjectDisposedException) { }
    }

    // a missed event (the watcher's buffer ran over) makes the whole folder read again
    private void Resum()
    {
        lock (_gate)
        {
            _ready = false;
            if (_summing) { _stale = true; return; }
            _summing = true;
        }
        new Thread(SumLoop) { IsBackground = true, Name = "BinUsage", Priority = ThreadPriority.BelowNormal }.Start();
    }

    private void SumLoop()
    {
        var background = VolumeNative.SetThreadPriority(VolumeNative.GetCurrentThread(), VolumeNative.THREAD_MODE_BACKGROUND_BEGIN);
        try
        {
            while (true)
            {
                lock (_gate) _stale = false;
                var found = Sum();
                lock (_gate)
                {
                    if (found is null) break;
                    if (_stale) continue;
                    _entries.Clear();
                    _unread.Clear();
                    _bytes = _items = _unknown = 0;
                    foreach (var (id, entry) in found) Set(id, entry);
                    _ready = true;
                    break;
                }
            }
        }
        finally
        {
            if (background) VolumeNative.SetThreadPriority(VolumeNative.GetCurrentThread(), VolumeNative.THREAD_MODE_BACKGROUND_END);
            lock (_gate) _summing = false;
        }
        bool failed;
        lock (_gate) failed = !_ready;
        if (failed) Fail();
        else Flush();
        _first.TrySetResult();
    }

    private Dictionary<string, Entry>? Sum()
    {
        try
        {
            var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false };
            var found = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in new FileSystemEnumerable<string>(Folder, (ref FileSystemEntry e) => e.FileName.ToString(), options))
            {
                if (Id(name) is not { } id) continue;
                var entry = found.GetValueOrDefault(id, Entry.None);
                found[id] = char.ToUpperInvariant(name[1]) == 'I' ? entry with { Info = true } : entry with { Item = true };
            }
            // the shell counts only items that have both files
            foreach (var (id, entry) in found.ToList())
                if (entry.Info && entry.Item) found[id] = InfoOf(Path.Combine(Folder, "$I" + id));
            return found;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private void Flush()
    {
        try
        {
            lock (_flushing)
            {
                string[] ids;
                lock (_gate)
                {
                    if (!_ready || _dirty.Count == 0 && _unread.Count == 0) return;
                    ids = [.. _dirty.Union(_unread, StringComparer.OrdinalIgnoreCase)];
                    _dirty.Clear();
                }
                var read = ids.Select(id => (Id: id, Entry: Read(id))).ToList();
                lock (_gate)
                    foreach (var (id, entry) in read) Set(id, entry);
            }
        }
        catch (ObjectDisposedException) { }
    }

    private Entry Read(string id)
    {
        var info = Path.Combine(Folder, "$I" + id);
        var hasInfo = File.Exists(info);
        var hasItem = Path.Exists(Path.Combine(Folder, "$R" + id));
        return hasInfo && hasItem ? InfoOf(info) : new Entry(hasInfo, hasItem, -1, 0);
    }

    // a paired item with its size and deletion time; the size is -1 when the $I can't be read
    private static Entry InfoOf(string info)
    {
        try
        {
            using SafeFileHandle file = File.OpenHandle(info, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> head = stackalloc byte[28];
            var read = RandomAccess.Read(file, head, 0);
            var size = SizeIn(head[..read], RandomAccess.GetLength(file));
            return new Entry(true, true, size, size >= 0 ? BinaryPrimitives.ReadInt64LittleEndian(head[16..]) : 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new Entry(true, true, -1, 0); }
    }

    private void Set(string id, Entry entry)
    {
        if (_entries.TryGetValue(id, out var old)) Count(old, -1);
        if (entry.Info || entry.Item)
        {
            _entries[id] = entry;
            Count(entry, 1);
        }
        else _entries.Remove(id);
        // a $I still being written is read again next time
        if (entry is { Info: true, Item: true, Size: < 0 }) _unread.Add(id);
        else _unread.Remove(id);
    }

    private void Count(Entry entry, int sign)
    {
        if (!entry.Info || !entry.Item) return;
        if (entry.Size < 0) _unknown += sign;
        else
        {
            _bytes += sign * entry.Size;
            _items += sign;
        }
    }

    private void Fail()
    {
        lock (_gate) _failed = true;
        Dispose();
        _first.TrySetResult();
    }

    private static string? Id(string? name) =>
        name is { Length: > 2 } && name[0] == '$' && char.ToUpperInvariant(name[1]) is 'I' or 'R' ? name[2..] : null;

    private readonly record struct Entry(bool Info, bool Item, long Size, long Deleted)
    {
        public static readonly Entry None = new(false, false, -1, 0);
    }
}
