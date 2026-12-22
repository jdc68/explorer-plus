using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;

namespace ExplorerPlus.Indexing;

public readonly record struct IndexHit(string Path, uint Attributes, long Key, long Size = -1, long Modified = 0, long Created = 0)
{
    public bool IsFolder => (Attributes & VolumeIndex.DirectoryAttribute) != 0;
}

public sealed record IndexSearchOptions(bool IncludeHidden = true, bool IncludeProtected = false, bool IncludeAppData = true,
    bool IncludeSystemFolders = true);

public enum CleanupKind : byte { Largest = 1, Old = 2, Empty = 3 }

/// <summary>
/// Every file and folder name on one NTFS volume, kept in flat arrays indexed by MFT record number (the low 48 bits
/// of a file reference number): parent record, sequence number, attributes, and the name as a slice of one big
/// byte pool. About 40 bytes plus the name per item, and no object per item. Searches take a read lock and
/// run in parallel; journal updates take the write lock.
/// </summary>
public sealed partial class VolumeIndex
{
    public const uint DirectoryAttribute = 0x10;
    private const uint Hidden = 0x2, System = 0x4, ReparsePoint = 0x400;
    private const int Absent = -2, Top = -1;
    private const int MaxDepth = 512;
    private const int ChunkSize = 1 << 15;
    private const int MaxName = 255;

    /// <summary>Records below this are NTFS metadata ($MFT, $LogFile, $Extend, ...), never listed.</summary>
    private const int FirstUserRecord = 16;

    private readonly ReaderWriterLockSlim _lock = new(LockRecursionPolicy.NoRecursion);
    private int[] _parent;
    private ushort[] _sequence;
    private uint[] _attributes;
    private int[] _nameStart; // one byte per character there, or ~start for a name that needs two
    private byte[] _nameLength;
    private long[] _size; // a file's own size; a folder's total of everything below it
    private long[] _modified;
    private long[] _created;
    private byte[] _names;
    private int _namesUsed;
    private int _namesWasted;
    private int _count;
    private readonly ulong _rootReference;

    /// <param name="root">The drive's root path, such as <c>C:\</c>.</param>
    /// <param name="rootReference">File reference number of the root folder.</param>
    /// <param name="capacity">Expected number of MFT records (grows as needed).</param>
    /// <param name="nameCapacity">Expected bytes of names; 0 for a guess from <paramref name="capacity"/>.</param>
    public VolumeIndex(string root, ulong rootReference, uint serialNumber, int capacity = 1 << 16, int nameCapacity = 0)
    {
        _rootReference = rootReference;
        Root = root.EndsWith('\\') ? root : root + "\\";
        SerialNumber = serialNumber;
        RootRecord = Record(rootReference);
        if (RootRecord >= 1 << 30) throw new ArgumentOutOfRangeException(nameof(rootReference), $"Implausible root reference {rootReference:X}.");
        capacity = Math.Max(capacity, RootRecord + 1);
        _parent = new int[capacity];
        Array.Fill(_parent, Absent);
        _sequence = new ushort[capacity];
        _attributes = new uint[capacity];
        _nameStart = new int[capacity];
        _nameLength = new byte[capacity];
        _size = new long[capacity];
        _modified = new long[capacity];
        _created = new long[capacity];
        _names = new byte[nameCapacity > 0 ? nameCapacity : Math.Clamp(capacity * 20L, 1024, Array.MaxLength)];
        _parent[RootRecord] = Top;
        _sequence[RootRecord] = Sequence(rootReference);
        _attributes[RootRecord] = DirectoryAttribute;
    }

    public string Root { get; }

    public bool HasSizes { get; private set; }
    public uint SerialNumber { get; }
    public int RootRecord { get; }

    /// <summary>Files and folders in the index (the root not counted).</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>Approximate memory the index holds, in bytes.</summary>
    public long MemoryBytes => (long)_parent.Length * 39 + _names.Length;

    public static int Record(ulong reference) => (int)Math.Min(reference & 0xFFFF_FFFF_FFFF, int.MaxValue);
    private static ushort Sequence(ulong reference) => (ushort)(reference >> 48);

    public void EnterWrite() => _lock.EnterWriteLock();

    public void ExitWrite()
    {
        if (_namesWasted > 1 << 20 && _namesWasted > _namesUsed / 3) CompactNames();
        _lock.ExitWriteLock();
    }

    /// <summary>Adds or updates an item. Call between <see cref="EnterWrite"/> and <see cref="ExitWrite"/>.</summary>
    public void Upsert(ulong reference, ulong parentReference, ReadOnlySpan<char> name, uint attributes)
    {
        var r = Record(reference);
        if (r < FirstUserRecord || r == RootRecord || r == int.MaxValue || name.Length == 0 || name.Length > MaxName) return;
        var parent = Record(parentReference);
        if (r >= _parent.Length) Grow(r + 1);
        var present = _parent[r] != Absent;
        if (present && _sequence[r] != Sequence(reference))
        {
            // The record now holds another file whose delete we never saw
            if (HasSizes) AddToAncestors(_parent[r], -_size[r]);
            _size[r] = 0;
            _modified[r] = 0;
            _created[r] = 0;
        }
        else if (present && _parent[r] != parent && HasSizes)
        {
            // moved: the whole total goes with it
            AddToAncestors(_parent[r], -_size[r]);
            AddToAncestors(parent, _size[r]);
        }
        if (!present)
        {
            _size[r] = 0;
            _modified[r] = 0;
            _created[r] = 0;
        }
        if (present && name.SequenceEqual(NameOf(r, stackalloc char[MaxName])))
        {
            _parent[r] = parent;
            _sequence[r] = Sequence(reference);
            _attributes[r] = attributes;
            return;
        }
        if (present) _namesWasted += NameBytes(r);
        else _count++;
        _parent[r] = parent;
        _sequence[r] = Sequence(reference);
        _attributes[r] = attributes;
        _nameStart[r] = AppendName(name);
        _nameLength[r] = (byte)name.Length;
    }

    /// <summary>Removes an item, unless its record already holds a newer file. Call inside a write.</summary>
    public void Remove(ulong reference)
    {
        var r = Record(reference);
        if (r >= _parent.Length || r == RootRecord || _parent[r] == Absent || _sequence[r] != Sequence(reference)) return;
        if (HasSizes) AddToAncestors(_parent[r], -_size[r]);
        _size[r] = 0;
        _parent[r] = Absent;
        _namesWasted += NameBytes(r);
        _nameLength[r] = 0;
        _count--;
    }

    private ReadOnlySpan<char> NameOf(int r, Span<char> buffer)
    {
        var name = buffer[.._nameLength[r]];
        if (_nameStart[r] is var start && start >= 0) Encoding.Latin1.GetChars(_names.AsSpan(start, name.Length), name);
        else _names.AsSpan(~start, name.Length * 2).CopyTo(MemoryMarshal.AsBytes(name));
        return name;
    }

    private int NameBytes(int r) => _nameStart[r] < 0 ? _nameLength[r] * 2 : _nameLength[r];

    private int AppendName(ReadOnlySpan<char> name)
    {
        var wide = name.ContainsAnyExceptInRange('\0', '\u00FF');
        var bytes = wide ? name.Length * 2 : name.Length;
        if (_namesUsed + bytes > _names.Length)
            Array.Resize(ref _names, (int)Math.Min(Array.MaxLength, Math.Max(Roomy(_names.Length), _namesUsed + bytes + 1024L)));
        var start = _namesUsed;
        if (wide) MemoryMarshal.AsBytes(name).CopyTo(_names.AsSpan(start));
        else Encoding.Latin1.GetBytes(name, _names.AsSpan(start));
        _namesUsed += bytes;
        return wide ? ~start : start;
    }

    // small steps: the arrays hold millions of items, so doubling them would waste a lot of memory
    private static long Roomy(int length) => length + (length < 1 << 20 ? length / 2L : length / 16L);

    private void Grow(int needed) => Resize((int)Math.Min(int.MaxValue - 1, Math.Max(needed, Roomy(_parent.Length))));

    private void Resize(int size)
    {
        var old = _parent.Length;
        Array.Resize(ref _parent, size);
        if (size > old) _parent.AsSpan(old).Fill(Absent);
        Array.Resize(ref _sequence, size);
        Array.Resize(ref _attributes, size);
        Array.Resize(ref _nameStart, size);
        Array.Resize(ref _nameLength, size);
        Array.Resize(ref _size, size);
        Array.Resize(ref _modified, size);
        Array.Resize(ref _created, size);
    }

    // the one-pass scan (MftReader) calls the next three on an index nobody else sees yet

    // of a file's hard links the first one wins; it may sit in an extension record read before its base record
    internal void AddScannedName(ulong reference, ulong parentReference, ReadOnlySpan<char> name)
    {
        var r = Record(reference);
        if (r < FirstUserRecord || r == RootRecord || r == int.MaxValue || name.Length is 0 or > MaxName) return;
        if (r >= _parent.Length) Grow(r + 1);
        if (_parent[r] != Absent) return;
        _count++;
        _parent[r] = Record(parentReference);
        _sequence[r] = Sequence(reference);
        _nameStart[r] = AppendName(name);
        _nameLength[r] = (byte)name.Length;
    }

    internal void SetScannedAttributes(ulong reference, uint attributes)
    {
        var r = Record(reference);
        if (r < FirstUserRecord || r == RootRecord || r == int.MaxValue) return;
        if (r >= _parent.Length) Grow(r + 1);
        _sequence[r] = Sequence(reference);
        _attributes[r] = attributes;
    }

    // drops names whose base record never came, and the spare room
    internal void FinishScan()
    {
        for (var r = FirstUserRecord; r < _parent.Length; r++)
        {
            if (_parent[r] == Absent || _attributes[r] != 0) continue;
            _parent[r] = Absent;
            _namesWasted += NameBytes(r);
            _nameLength[r] = 0;
            _count--;
        }
        CompactNames();
    }

    private static int SpareNames(int used) => Math.Max(1024, used / 32);

    private void AddToAncestors(int folder, long delta)
    {
        if (delta == 0) return;
        for (var (d, depth) = (folder, 0); d >= 0 && d < _parent.Length && _parent[d] != Absent && depth < MaxDepth; d = _parent[d], depth++)
        {
            _size[d] += delta;
            if (d == RootRecord) break;
        }
    }

    // call inside a write
    public void ApplySizes(long[] sizes, long[] modified, long[] created)
    {
        var n = Math.Min(_parent.Length, Math.Min(sizes.Length, Math.Min(modified.Length, created.Length)));
        for (var r = 0; r < _parent.Length; r++)
        {
            if (_parent[r] == Absent) continue;
            var isFile = (_attributes[r] & DirectoryAttribute) == 0;
            _size[r] = isFile && r < n ? Math.Max(0, sizes[r]) : 0;
            _modified[r] = r < n ? modified[r] : 0;
            _created[r] = r < n ? created[r] : 0;
        }
        for (var r = 0; r < _parent.Length; r++)
            if (_parent[r] >= 0 && (_attributes[r] & DirectoryAttribute) == 0 && _size[r] != 0) AddToAncestors(_parent[r], _size[r]);
        HasSizes = true;
    }

    // call inside a write
    public void SetFileInfo(ulong reference, long size, long modified, long created)
    {
        var r = Record(reference);
        if (!HasSizes || r >= _parent.Length || _parent[r] == Absent || _sequence[r] != Sequence(reference)) return;
        _modified[r] = modified;
        _created[r] = created;
        if ((_attributes[r] & DirectoryAttribute) != 0) return;
        var delta = size - _size[r];
        _size[r] = size;
        if (r != RootRecord) AddToAncestors(_parent[r], delta);
    }

    public long? FolderSize(ulong reference)
    {
        _lock.EnterReadLock();
        try
        {
            var r = Record(reference);
            if (!HasSizes || r >= _parent.Length || _parent[r] == Absent || _sequence[r] != Sequence(reference)) return null;
            return (_attributes[r] & DirectoryAttribute) != 0 ? _size[r] : null;
        }
        finally { _lock.ExitReadLock(); }
    }

    private void CompactNames()
    {
        var live = Math.Max(0, _namesUsed - _namesWasted);
        var pool = new byte[live + SpareNames(live)];
        var used = 0;
        for (var r = 0; r < _parent.Length; r++)
        {
            if (_parent[r] == Absent || _nameLength[r] == 0) continue;
            var bytes = NameBytes(r);
            var wide = _nameStart[r] < 0;
            _names.AsSpan(wide ? ~_nameStart[r] : _nameStart[r], bytes).CopyTo(pool.AsSpan(used));
            _nameStart[r] = wide ? ~used : used;
            used += bytes;
        }
        _names = pool;
        _namesUsed = used;
        _namesWasted = 0;
    }

    /// <summary>The record of a folder or file in this index, if it holds that exact file reference.</summary>
    public int? Find(ulong reference)
    {
        _lock.EnterReadLock();
        try
        {
            var r = Record(reference);
            return r < _parent.Length && _parent[r] != Absent && _sequence[r] == Sequence(reference) ? r : null;
        }
        finally { _lock.ExitReadLock(); }
    }

    public string? GetPath(int record)
    {
        _lock.EnterReadLock();
        try
        {
            var buffer = new char[MaxDepth * 64];
            var length = BuildPath(record, buffer);
            return length < 0 ? null : new string(buffer, 0, length);
        }
        finally { _lock.ExitReadLock(); }
    }

    /// <summary>Writes the full path of <paramref name="record"/> into <paramref name="buffer"/>; -1 when it can't be reached from the root.</summary>
    private int BuildPath(int record, char[] buffer)
    {
        if (record == RootRecord)
        {
            Root.CopyTo(buffer);
            return Root.Length;
        }
        Span<int> chain = stackalloc int[MaxDepth];
        var depth = 0;
        var length = Root.Length - 1; // "C:" without the trailing backslash; each part adds "\name"
        for (var r = record; r != RootRecord; r = _parent[r])
        {
            if (r < 0 || r >= _parent.Length || _parent[r] < 0 || depth == MaxDepth) return -1;
            chain[depth++] = r;
            length += 1 + _nameLength[r];
        }
        if (length > buffer.Length) return -1;
        Root.AsSpan(0, Root.Length - 1).CopyTo(buffer);
        var pos = Root.Length - 1;
        for (var i = depth - 1; i >= 0; i--)
        {
            buffer[pos++] = '\\';
            NameOf(chain[i], buffer.AsSpan(pos, _nameLength[chain[i]]));
            pos += _nameLength[chain[i]];
        }
        return pos;
    }

    /// <summary>
    /// Finds the items matching <paramref name="query"/> under <paramref name="scopeRecord"/> (or the whole volume),
    /// best first, at most <paramref name="limit"/> of them. <paramref name="canList"/> is asked once per parent
    /// folder (its record and path), so the caller can drop what the user isn't allowed to see. Returns the hits and the number of matches
    /// before that filter and the limit.
    /// </summary>
    public (List<IndexHit> Hits, int Total) Search(IndexQuery query, IndexSearchOptions options, int? scopeRecord, int limit,
        Func<int, string, bool>? canList = null, CancellationToken ct = default) =>
        Search(query, false, options, scopeRecord, limit, canList, ct);

    // the typo pass: names one letter off in some word, none of those Search finds
    public (List<IndexHit> Hits, int Total) SearchSimilar(IndexQuery query, IndexSearchOptions options, int? scopeRecord, int limit,
        Func<int, string, bool>? canList = null, CancellationToken ct = default) =>
        query.CanForgiveTypos ? Search(query, true, options, scopeRecord, limit, canList, ct) : ([], 0);

    private (List<IndexHit> Hits, int Total) Search(IndexQuery query, bool similar, IndexSearchOptions options, int? scopeRecord, int limit,
        Func<int, string, bool>? canList, CancellationToken ct)
    {
        if (query.IsEmpty) return ([], 0);
        _lock.EnterReadLock();
        var state = ArrayPool<byte>.Shared.Rent(_parent.Length);
        try
        {
            var scope = scopeRecord ?? RootRecord;
            Array.Clear(state, 0, _parent.Length);
            state[scope] = InScope;
            var parts = new List<List<long>>();
            var chunks = (_parent.Length + ChunkSize - 1) / ChunkSize;
            Parallel.For(0, chunks, new ParallelOptions { CancellationToken = ct },
                () => new Worker(),
                (chunk, _, worker) =>
                {
                    var end = Math.Min(_parent.Length, (chunk + 1) * ChunkSize);
                    for (var r = chunk * ChunkSize; r < end; r++) Test(r, scope, query, similar, options, state, worker);
                    return worker;
                },
                worker => { lock (parts) parts.Add(worker.Keys); });

            var total = parts.Sum(p => p.Count);
            var keys = new long[total];
            var at = 0;
            foreach (var part in parts)
            {
                part.CopyTo(keys, at);
                at += part.Count;
            }
            Array.Sort(keys);
            return (Collect(keys.Select(k => (k, (int)(k & 0x7FFF_FFFF))), limit, canList, ct), total);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(state);
            _lock.ExitReadLock();
        }
    }

    /// <summary>
    /// Files modified or created, and folders created, between <paramref name="since"/> and <paramref name="until"/>
    /// (FILETIMEs), newest first. A hit's key is minus that time. Empty until the times have been read.
    /// </summary>
    public (List<IndexHit> Hits, int Total) Recent(long since, long until, IndexSearchOptions options, int? scopeRecord, int limit,
        Func<int, string, bool>? canList = null, CancellationToken ct = default)
    {
        _lock.EnterReadLock();
        var state = ArrayPool<byte>.Shared.Rent(_parent.Length);
        try
        {
            if (!HasSizes) return ([], 0);
            var scope = scopeRecord ?? RootRecord;
            Array.Clear(state, 0, _parent.Length);
            state[scope] = InScope;
            var parts = new List<List<(long, int)>>();
            var chunks = (_parent.Length + ChunkSize - 1) / ChunkSize;
            Parallel.For(0, chunks, new ParallelOptions { CancellationToken = ct },
                () => new Worker(),
                (chunk, _, worker) =>
                {
                    var end = Math.Min(_parent.Length, (chunk + 1) * ChunkSize);
                    for (var r = chunk * ChunkSize; r < end; r++) TestRecent(r, scope, since, until, options, state, worker);
                    return worker;
                },
                worker => { lock (parts) parts.Add(worker.Changes); });

            var found = parts.SelectMany(p => p).ToArray();
            Array.Sort(found);
            return (Collect(found, limit, canList, ct), found.Length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(state);
            _lock.ExitReadLock();
        }
    }

    /// <summary>
    /// The files below <paramref name="scopeRecord"/> in path order (a folder's files by name, then each subfolder in
    /// turn), at most <paramref name="limit"/>, only those whose extension (without the dot) is in
    /// <paramref name="extensions"/> when it is given. Folders <paramref name="canList"/> refuses are skipped with
    /// everything below them. Total counts every matching file, also past the limit.
    /// </summary>
    public (List<IndexHit> Hits, int Total) Files(IndexSearchOptions options, int scopeRecord, IReadOnlySet<string>? extensions, int limit,
        Func<int, string, bool>? canList = null, CancellationToken ct = default)
    {
        var wanted = extensions is null ? (HashSet<string>.AlternateLookup<ReadOnlySpan<char>>?)null
            : new HashSet<string>(extensions, StringComparer.OrdinalIgnoreCase).GetAlternateLookup<ReadOnlySpan<char>>();
        _lock.EnterReadLock();
        var n = _parent.Length;
        // after the fill, the children of p are children[start[p] .. start[p + 1]]
        var start = ArrayPool<int>.Shared.Rent(n + 2);
        var children = ArrayPool<int>.Shared.Rent(n);
        try
        {
            Array.Clear(start, 0, n + 2);
            for (var r = 0; r < n; r++)
                if (_parent[r] is var p && p >= 0 && p < n && r != RootRecord) start[p + 2]++;
            for (var i = 2; i < n + 2; i++) start[i] += start[i - 1];
            for (var r = 0; r < n; r++)
                if (_parent[r] is var p && p >= 0 && p < n && r != RootRecord) children[start[p + 1]++] = r;

            var hits = new List<IndexHit>();
            var total = 0;
            var files = new List<int>();
            var folders = new List<int>();
            var name = new char[MaxName];
            var other = new char[MaxName];
            Comparison<int> byName = (a, b) => NameOf(a, name).CompareTo(NameOf(b, other), StringComparison.OrdinalIgnoreCase);
            var stack = new Stack<(int Record, string Path, int Depth)>();
            stack.Push((scopeRecord, scopeRecord == RootRecord ? Root.TrimEnd('\\') : GetPathInRead(scopeRecord) ?? "", 0));
            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var (folder, path, depth) = stack.Pop();
                if (path.Length == 0) continue;
                var collecting = hits.Count < limit;
                if (collecting && canList is not null && !canList(folder, folder == RootRecord ? Root : path)) continue;
                files.Clear();
                folders.Clear();
                for (var i = start[folder]; i < start[folder + 1]; i++)
                {
                    var r = children[i];
                    var attributes = _attributes[r];
                    if (!Visible(attributes, options)) continue;
                    if ((attributes & DirectoryAttribute) != 0)
                    {
                        if (depth + 1 < MaxDepth && !IsExcludedFolder(r)) folders.Add(r);
                    }
                    else if (wanted is not { } lookup || ExtensionOf(NameOf(r, name)) is { Length: > 0 } ext && lookup.Contains(ext)) files.Add(r);
                }
                total += files.Count;
                if (collecting)
                {
                    files.Sort(byName);
                    foreach (var r in files)
                    {
                        if (hits.Count >= limit) break;
                        var filePath = string.Concat(path, "\\", NameOf(r, name));
                        hits.Add(HasSizes
                            ? new IndexHit(filePath, _attributes[r], hits.Count, _size[r], _modified[r], _created[r])
                            : new IndexHit(filePath, _attributes[r], hits.Count));
                    }
                    folders.Sort(byName);
                }
                for (var i = folders.Count - 1; i >= 0; i--)
                    stack.Push((folders[i], string.Concat(path, "\\", NameOf(folders[i], name)), depth + 1));
            }
            return (hits, total);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(start);
            ArrayPool<int>.Shared.Return(children);
            _lock.ExitReadLock();
        }
    }

    /// <summary>
    /// Clean-up lists below <paramref name="scopeRecord"/>: the largest files, or files neither modified nor created
    /// since <paramref name="before"/> (a FILETIME) of at least <paramref name="minSize"/> bytes, both biggest first
    /// (a hit's key is minus its size); or the outermost folders with no file anywhere below them, in path order
    /// (every key 0). Total counts every match. Empty until the sizes have been read.
    /// </summary>
    public (List<IndexHit> Hits, int Total) Cleanup(CleanupKind kind, long before, long minSize, IndexSearchOptions options, int? scopeRecord,
        int limit, Func<int, string, bool>? canList = null, CancellationToken ct = default)
    {
        _lock.EnterReadLock();
        var state = ArrayPool<byte>.Shared.Rent(_parent.Length);
        try
        {
            if (!HasSizes) return ([], 0);
            var scope = scopeRecord ?? RootRecord;
            Array.Clear(state, 0, _parent.Length);
            state[scope] = InScope;
            return kind switch
            {
                CleanupKind.Empty => EmptyFolders(scope, options, state, limit, canList, ct),
                CleanupKind.Old => BiggestFiles(before, Math.Max(1, minSize), scope, options, state, limit, canList, ct),
                _ => BiggestFiles(long.MaxValue, 1, scope, options, state, limit, canList, ct),
            };
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(state);
            _lock.ExitReadLock();
        }
    }

    // call inside a read
    private (List<IndexHit>, int) BiggestFiles(long before, long minSize, int scope, IndexSearchOptions options, byte[] state, int limit,
        Func<int, string, bool>? canList, CancellationToken ct)
    {
        // some may fall to the access check, so each part keeps more than asked for
        var keep = Math.Max(limit * 2, limit + 1000);
        var parts = new List<Worker>();
        var chunks = (_parent.Length + ChunkSize - 1) / ChunkSize;
        Parallel.For(0, chunks, new ParallelOptions { CancellationToken = ct },
            () => new Worker(),
            (chunk, _, worker) =>
            {
                var end = Math.Min(_parent.Length, (chunk + 1) * ChunkSize);
                for (var r = chunk * ChunkSize; r < end; r++)
                {
                    var parent = _parent[r];
                    var attributes = _attributes[r];
                    if (parent < 0 || r == scope || (attributes & DirectoryAttribute) != 0 || !Visible(attributes, options)) continue;
                    var size = _size[r];
                    if (size < minSize) continue;
                    if (before != long.MaxValue && Math.Max(_modified[r], _created[r]) is var touched && (touched <= 0 || touched >= before)) continue;
                    if (Place(parent, state, options, worker.Stack) != InScope) continue;
                    worker.Matches++;
                    var top = worker.Top;
                    if (top.Count >= keep && top.TryPeek(out var _, out var smallest) && size <= smallest) continue;
                    top.Enqueue(r, size);
                    if (top.Count > keep) top.Dequeue();
                }
                return worker;
            },
            worker => { lock (parts) parts.Add(worker); });

        var found = parts.SelectMany(p => p.Top.UnorderedItems).Select(i => (-i.Priority, i.Element)).ToArray();
        Array.Sort(found);
        return (Collect(found, limit, canList, ct), parts.Sum(p => p.Matches));
    }

    // call inside a read
    private (List<IndexHit>, int) EmptyFolders(int scope, IndexSearchOptions options, byte[] state, int limit,
        Func<int, string, bool>? canList, CancellationToken ct)
    {
        var n = _parent.Length;
        var full = ArrayPool<byte>.Shared.Rent(n);
        try
        {
            // every folder with a file, link or junction somewhere below it, hidden ones too
            Array.Clear(full, 0, n);
            for (var r = 0; r < n; r++)
            {
                if (_parent[r] < 0 || r == RootRecord) continue;
                var attributes = _attributes[r];
                if ((attributes & DirectoryAttribute) != 0 && (attributes & ReparsePoint) == 0) continue;
                for (var (d, depth) = (_parent[r], 0); d >= 0 && d < n && full[d] == 0 && depth < MaxDepth; d = _parent[d], depth++)
                {
                    full[d] = 1;
                    if (d == RootRecord) break;
                }
            }
            ct.ThrowIfCancellationRequested();

            var stack = new int[MaxDepth];
            var empty = new List<int>();
            for (var r = 0; r < n; r++)
            {
                var parent = _parent[r];
                var attributes = _attributes[r];
                if (parent < 0 || parent >= n || r == scope || r == RootRecord || full[r] != 0) continue;
                if ((attributes & DirectoryAttribute) == 0 || (attributes & ReparsePoint) != 0 || !Visible(attributes, options)) continue;
                // only the outermost: its parent holds something, or is where the list starts
                if (full[parent] == 0 && parent != scope) continue;
                if (IsSkippedFolder(r, options) || Place(parent, state, options, stack) != InScope) continue;
                empty.Add(r);
            }

            var buffer = new char[MaxDepth * 64];
            var byPath = new List<(string Path, int Record)>(empty.Count);
            foreach (var r in empty)
            {
                var length = BuildPath(r, buffer);
                if (length >= 0) byPath.Add((new string(buffer, 0, length), r));
            }
            byPath.Sort((a, b) => string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase));
            return (Collect(byPath.Select(p => (0L, p.Record)), limit, canList, ct), byPath.Count);
        }
        finally { ArrayPool<byte>.Shared.Return(full); }
    }

    private static ReadOnlySpan<char> ExtensionOf(ReadOnlySpan<char> name)
    {
        var dot = name.LastIndexOf('.');
        return dot < 0 ? default : name[(dot + 1)..];
    }

    private string? GetPathInRead(int record)
    {
        var buffer = new char[MaxDepth * 64];
        var length = BuildPath(record, buffer);
        return length < 0 ? null : new string(buffer, 0, length);
    }

    // full paths of the records in this order, without those in folders canList refuses; call inside a read
    private List<IndexHit> Collect(IEnumerable<(long Key, int Record)> ordered, int limit, Func<int, string, bool>? canList, CancellationToken ct)
    {
        var hits = new List<IndexHit>();
        var allowed = new Dictionary<int, bool>();
        var buffer = new char[MaxDepth * 64];
        foreach (var (key, r) in ordered)
        {
            if (hits.Count >= limit) break;
            ct.ThrowIfCancellationRequested();
            var length = BuildPath(r, buffer);
            if (length < 0) continue;
            var parent = _parent[r];
            if (canList is not null)
            {
                if (!allowed.TryGetValue(parent, out var ok))
                {
                    var cut = Math.Max(Root.Length, Array.LastIndexOf(buffer, '\\', length - 1));
                    allowed[parent] = ok = canList(parent, new string(buffer, 0, cut));
                }
                if (!ok) continue;
            }
            hits.Add(HasSizes
                ? new IndexHit(new string(buffer, 0, length), _attributes[r], key, _size[r], _modified[r], _created[r])
                : new IndexHit(new string(buffer, 0, length), _attributes[r], key));
        }
        return hits;
    }

    private const byte InScope = 1, OutOfScope = 2;

    private sealed class Worker
    {
        public readonly List<long> Keys = [];
        public readonly List<(long, int)> Changes = [];
        public readonly PriorityQueue<int, long> Top = new();
        public int Matches;
        public readonly char[] Path = new char[MaxDepth * 64];
        public readonly char[] Name = new char[MaxName];
        public readonly int[] Stack = new int[MaxDepth];
    }

    private void Test(int r, int scope, IndexQuery query, bool similar, IndexSearchOptions options, byte[] state, Worker worker)
    {
        var parent = _parent[r];
        if (parent < 0 || r == scope) return;
        var attributes = _attributes[r];
        if (!Visible(attributes, options)) return;
        var name = NameOf(r, worker.Name);
        int rank;
        if (!(similar ? query.MatchesNameWithTypos(name, out rank) : query.MatchesName(name, out rank))) return;
        if (Place(parent, state, options, worker.Stack) != InScope) return;
        if (query.HasPathTerms)
        {
            var length = BuildPath(r, worker.Path);
            if (length < 0 || !query.MatchesPath(worker.Path.AsSpan(0, length))) return;
        }
        // Best first: rank, then folders before files, then shorter names.
        var isFile = (attributes & DirectoryAttribute) == 0 ? 1L : 0L;
        worker.Keys.Add(((long)rank << 56) | (isFile << 48) | ((long)_nameLength[r] << 32) | (uint)r);
    }

    private void TestRecent(int r, int scope, long since, long until, IndexSearchOptions options, byte[] state, Worker worker)
    {
        var parent = _parent[r];
        if (parent < 0 || r == scope) return;
        var attributes = _attributes[r];
        if (!Visible(attributes, options)) return;
        // a folder's modified time moves with every change inside it, so only its creation counts
        var changed = (attributes & DirectoryAttribute) != 0 ? _created[r] : Math.Max(_modified[r], _created[r]);
        if (changed < since || changed > until) return;
        if (Place(parent, state, options, worker.Stack) != InScope) return;
        worker.Changes.Add((-changed, r));
    }

    private static bool Visible(uint attributes, IndexSearchOptions options)
    {
        if (!options.IncludeHidden && (attributes & Hidden) != 0) return false;
        if (!options.IncludeProtected && (attributes & (Hidden | System)) == (Hidden | System)) return false;
        return true;
    }

    /// <summary>
    /// Whether a folder lies inside the scope and below no hidden or excluded folder, remembered per folder for the
    /// rest of the search (threads may race on a slot, but they always write the same answer).
    /// </summary>
    private byte Place(int folder, byte[] state, IndexSearchOptions options, int[] stack)
    {
        var depth = 0;
        var d = folder;
        byte result;
        while (true)
        {
            if (d < 0 || d >= _parent.Length) { result = OutOfScope; break; }
            var known = Volatile.Read(ref state[d]);
            if (known != 0) { result = known; break; }
            if (d == RootRecord || _parent[d] < 0 || depth == stack.Length || !Visible(_attributes[d], options) || IsSkippedFolder(d, options))
            {
                result = OutOfScope;
                stack[depth < stack.Length ? depth++ : depth - 1] = d;
                break;
            }
            stack[depth++] = d;
            d = _parent[d];
        }
        for (var i = 0; i < depth; i++) Volatile.Write(ref state[stack[i]], result);
        return result;
    }

    private bool IsSkippedFolder(int d, IndexSearchOptions options) =>
        IsExcludedFolder(d) ||
        !options.IncludeAppData && NameIs(d, "AppData") ||
        !options.IncludeSystemFolders && _parent[d] == RootRecord &&
        (NameIs(d, "Windows") || NameIs(d, "Program Files") || NameIs(d, "Program Files (x86)") || NameIs(d, "ProgramData"));

    /// <summary>The Recycle Bin and System Volume Information, whose contents are never useful search results.</summary>
    private bool IsExcludedFolder(int d) =>
        _parent[d] == RootRecord && (NameIs(d, "$Recycle.Bin") || NameIs(d, "System Volume Information"));

    private bool NameIs(int r, string name) =>
        _nameLength[r] == name.Length && NameOf(r, stackalloc char[MaxName]).Equals(name, StringComparison.OrdinalIgnoreCase);
}
