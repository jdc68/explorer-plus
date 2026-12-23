using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Principal;
using ExplorerPlus.Interop;
using Microsoft.Win32.SafeHandles;

namespace ExplorerPlus.Indexing;

/// <summary>
/// The index service's state: one <see cref="VolumeReader"/> per fixed NTFS volume (one per volume, however many
/// drive letters it has), rechecked every minute so new and removed drives are picked up.
/// </summary>
public sealed class IndexHost(string? snapshotFolder = null) : IDisposable
{
    private static readonly TimeSpan RescanVolumes = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Whether a user may list a folder, remembered for a few minutes: checking means opening the folder, which
    /// takes milliseconds on a spinning disk, and a broad search checks thousands of folders.
    /// </summary>
    private static readonly TimeSpan AccessLifetime = TimeSpan.FromMinutes(5);
    private const int AccessCacheLimit = 500_000;
    private readonly ConcurrentDictionary<(string User, uint Volume, int Folder), (bool Allowed, long Expires)> _access = new();

    /// <summary>Where slow searches are reported (the service's log).</summary>
    public static Action<string>? Log { get; set; }
    private readonly Dictionary<string, VolumeReader> _readers = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan ReleaseTime = TimeSpan.FromSeconds(30);
    private readonly Dictionary<string, long> _released = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();
    private Timer? _timer;
    private long _lastQuery;
    private int _trims; // left to do; the array pool lets go of its arrays only on the second collection

    public void Start() => _timer = new Timer(_ => Tick(), null, TimeSpan.Zero, RescanVolumes);

    public void Dispose()
    {
        _timer?.Dispose();
        lock (_gate)
        {
            foreach (var reader in _readers.Values) reader.Stop(); // all at once: each saves its index
            foreach (var reader in _readers.Values) reader.Dispose();
            _readers.Clear();
        }
    }

    public IReadOnlyList<VolumeReader> Readers
    {
        get { lock (_gate) return [.. _readers.Values.OrderBy(r => r.Root, StringComparer.OrdinalIgnoreCase)]; }
    }

    private void Tick()
    {
        RefreshVolumes();
        // a while after the last search, when no remembered access check is valid any more, give its memory back
        if (Volatile.Read(ref _trims) == 0 || Environment.TickCount64 - Volatile.Read(ref _lastQuery) < AccessLifetime.TotalMilliseconds) return;
        Interlocked.Decrement(ref _trims);
        _access.Clear();
        VolumeReader.FreeMemory();
    }

    // for an eject: closes its handles and leaves the volume alone for a while; one still there after that is read again
    public void Release(string volume)
    {
        VolumeReader? reader;
        lock (_gate)
        {
            _released[volume] = Environment.TickCount64 + (long)ReleaseTime.TotalMilliseconds;
            _readers.Remove(volume, out reader);
        }
        reader?.Dispose();
    }

    internal void RefreshVolumes()
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // volume name -> root
        var drives = VolumeNative.GetLogicalDrives();
        for (var i = 0; i < 26; i++)
        {
            if ((drives & (1u << i)) == 0) continue;
            var root = $"{(char)('A' + i)}:\\";
            if (VolumeNative.GetDriveTypeW(root) != VolumeNative.DRIVE_FIXED || !IsNtfs(root)) continue;
            var name = new char[64];
            if (!Kernel32.GetVolumeNameForVolumeMountPointW(root, name, (uint)name.Length)) continue;
            found.TryAdd(new string(name).TrimEnd('\0'), root);
        }
        lock (_gate)
        {
            foreach (var gone in _readers.Keys.Where(k => !found.ContainsKey(k)).ToList())
            {
                _readers[gone].Dispose();
                _readers.Remove(gone);
            }
            foreach (var (volume, root) in found)
            {
                if (_readers.ContainsKey(volume)) continue;
                if (_released.TryGetValue(volume, out var until) && until > Environment.TickCount64) continue;
                _released.Remove(volume);
                var reader = new VolumeReader(root, volume, snapshotFolder);
                _readers[volume] = reader;
                reader.Start();
            }
        }
    }

    private static bool IsNtfs(string root)
    {
        var fs = new char[32];
        return VolumeNative.GetVolumeInformationW(root, null, 0, out _, out _, out _, fs, fs.Length) &&
               new string(fs).TrimEnd('\0').Equals("NTFS", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Runs a search over every indexed volume, or inside <paramref name="scope"/>. Call it on a thread that
    /// impersonates the client: the scope is opened and folders are checked with the client's own rights.
    /// </summary>
    public SearchResponse Search(SearchRequest request, CancellationToken ct = default)
    {
        var query = IndexQuery.Parse(request.Query);
        if (query.IsEmpty) return new SearchResponse(SearchStatus.Ok, 0, [], false);
        var options = new IndexSearchOptions(request.IncludeHidden, request.IncludeProtected);
        return WithTypos(query, request.Typos, request.Limit, (similar, limit) => Run(request.Scope, limit,
            $"{(similar ? "typo search" : "search")}: {request.Query}",
            (index, scope, l, canList) => similar
                ? index.SearchSimilar(query, options, scope, l, canList, ct)
                : index.Search(query, options, scope, l, canList, ct)));
    }

    // the exact pass over every volume first; the typo pass only when that found too little, its hits after the exact ones
    internal static SearchResponse WithTypos(IndexQuery query, bool typos, int limit, Func<bool, int, SearchResponse> run)
    {
        var exact = run(false, limit);
        if (!typos || !query.CanForgiveTypos || exact.Status != SearchStatus.Ok || exact.Total >= IndexQuery.TypoThreshold ||
            exact.Hits.Count >= limit)
            return exact;
        var similar = run(true, limit - exact.Hits.Count);
        if (similar.Status != SearchStatus.Ok) return exact;
        return new SearchResponse(SearchStatus.Ok, exact.Total + similar.Total, [.. exact.Hits, .. similar.Hits], exact.Scanning || similar.Scanning);
    }

    /// <summary>What changed since the request's time, newest first. Call it impersonating the client, like <see cref="Search"/>.</summary>
    public SearchResponse Recent(RecentRequest request, CancellationToken ct = default)
    {
        var options = new IndexSearchOptions(request.IncludeHidden, request.IncludeProtected, request.IncludeAppData);
        // a little ahead of now, for clocks that differ slightly; further out is a wrong date that would always top the list
        var until = DateTime.UtcNow.AddHours(1).ToFileTimeUtc();
        return Run(request.Scope, request.Limit, "recent changes",
            (index, scope, limit, canList) => index.Recent(request.Since, until, options, scope, limit, canList, ct),
            needsTimes: true);
    }

    /// <summary>Every file below the request's folder, in path order. Call it impersonating the client, like <see cref="Search"/>.</summary>
    public SearchResponse Files(FilesRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(request.Scope)) return new SearchResponse(SearchStatus.BadRequest, 0, [], false);
        var options = new IndexSearchOptions(request.IncludeHidden, request.IncludeProtected);
        var extensions = request.Extensions?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Run(request.Scope, request.Limit, "flat view",
            (index, scope, limit, canList) => index.Files(options, scope ?? index.RootRecord, extensions, limit, canList, ct));
    }

    /// <summary>The largest files, old files or empty folders. Call it impersonating the client, like <see cref="Search"/>.</summary>
    public SearchResponse Cleanup(CleanupRequest request, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(request.Kind)) return new SearchResponse(SearchStatus.BadRequest, 0, [], false);
        var all = request.IncludeSystem;
        var options = new IndexSearchOptions(IncludeHidden: all, IncludeProtected: all, IncludeAppData: all, IncludeSystemFolders: all);
        return Run(request.Scope, request.Limit, $"clean up ({request.Kind})",
            (index, scope, limit, canList) => index.Cleanup(request.Kind, request.Before, request.MinSize, options, scope, limit, canList, ct),
            needsTimes: true);
    }

    // runs a query on every volume, or inside scope, with the client's access checks; the best keys come first
    private SearchResponse Run(string? scopePath, int requestedLimit, string what,
        Func<VolumeIndex, int?, int, Func<int, string, bool>, (List<IndexHit> Hits, int Total)> query, bool needsTimes = false)
    {
        var readers = Readers;
        var scanning = readers.Any(r => r.Index is null && r.State == VolumeState.Scanning);
        var limit = Math.Clamp(requestedLimit, 1, 100_000);

        List<(VolumeIndex Index, int? Scope)> targets = [];
        if (string.IsNullOrEmpty(scopePath))
        {
            targets.AddRange(readers.Where(r => r.Index is not null).Select(r => (r.Index!, (int?)null)));
        }
        else
        {
            if (!TryOpenScope(scopePath, out var serial, out var reference)) return new SearchResponse(SearchStatus.NotIndexed, 0, [], scanning);
            var index = readers.Select(r => r.Index).FirstOrDefault(i => i is not null && i.SerialNumber == serial);
            if (index is null) return new SearchResponse(scanning ? SearchStatus.Ok : SearchStatus.NotIndexed, 0, [], scanning);
            var record = index.Find(reference);
            if (record is null) return new SearchResponse(SearchStatus.NotIndexed, 0, [], scanning);
            targets.Add((index, record));
        }
        if (needsTimes && targets.Any(t => !t.Index.HasSizes)) scanning = true;

        var user = WindowsIdentity.GetCurrent(ifImpersonating: true)?.User?.Value ?? "";
        if (_access.Count > AccessCacheLimit) _access.Clear();
        var now = Environment.TickCount64;
        Volatile.Write(ref _lastQuery, now);
        Volatile.Write(ref _trims, 2);
        var sw = Stopwatch.StartNew();
        var opened = 0;
        var hits = new List<IndexHit>();
        var total = 0;
        foreach (var (index, scope) in targets)
        {
            var serial = index.SerialNumber;
            var (found, count) = query(index, scope, limit, (record, folder) =>
            {
                var key = (user, serial, record);
                if (_access.TryGetValue(key, out var known) && known.Expires > now) return known.Allowed;
                opened++;
                var allowed = CanList(folder);
                _access[key] = (allowed, now + (long)AccessLifetime.TotalMilliseconds);
                return allowed;
            });
            hits.AddRange(found);
            total += count;
        }
        if (sw.ElapsedMilliseconds > 1000)
            Log?.Invoke($"Slow {what} ({sw.ElapsedMilliseconds:N0} ms, {total:N0} matches, {opened:N0} folders checked)");
        // stable, so hits with equal keys keep each volume's own order
        hits = [.. hits.OrderBy(h => h.Key).Take(limit)];
        return new SearchResponse(SearchStatus.Ok, total, hits.Select(h => new SearchHit(h.Path, h.Attributes, h.Size, h.Modified, h.Created)).ToList(), scanning);
    }


    // -1 when unknown or the caller may not list the folder; call it impersonating the client, like Search
    public long[] FolderSizes(IReadOnlyList<string> paths)
    {
        var indexes = Readers.Select(r => r.Index).OfType<VolumeIndex>().Where(i => i.HasSizes).ToList();
        var sizes = new long[paths.Count];
        for (var i = 0; i < paths.Count; i++)
        {
            sizes[i] = -1;
            if (indexes.Count == 0) continue;
            using var handle = Open(paths[i], VolumeNative.FILE_LIST_DIRECTORY);
            if (handle.IsInvalid || !VolumeNative.GetFileInformationByHandle(handle, out var info)) continue;
            var index = indexes.FirstOrDefault(x => x.SerialNumber == info.VolumeSerialNumber);
            var reference = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
            if (index?.FolderSize(reference) is { } size) sizes[i] = size;
        }
        return sizes;
    }

    public StatusResponse Status() =>
        new(IndexProtocol.Version, Readers.Select(r => new VolumeStatus(r.Root, r.State, r.Index?.Count ?? 0, r.Error, r.Index?.HasSizes == true)).ToList());

    private static bool TryOpenScope(string path, out uint serial, out ulong reference)
    {
        serial = 0;
        reference = 0;
        using var handle = Open(path, VolumeNative.FILE_READ_ATTRIBUTES);
        if (handle.IsInvalid || !VolumeNative.GetFileInformationByHandle(handle, out var info)) return false;
        serial = info.VolumeSerialNumber;
        reference = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
        return true;
    }

    /// <summary>Whether the (impersonated) caller may list <paramref name="folder"/>.</summary>
    private static bool CanList(string folder)
    {
        using var handle = Open(folder, VolumeNative.FILE_LIST_DIRECTORY);
        return !handle.IsInvalid;
    }

    private static SafeFileHandle Open(string path, uint access)
    {
        if (path.Length >= 248 && !path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = @"\\?\" + path;
        return VolumeNative.CreateFileW(path, access,
            VolumeNative.FILE_SHARE_READ | VolumeNative.FILE_SHARE_WRITE | VolumeNative.FILE_SHARE_DELETE, IntPtr.Zero,
            VolumeNative.OPEN_EXISTING, VolumeNative.FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
    }
}
