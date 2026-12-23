using System.Runtime.InteropServices;
using System.Text;

namespace ExplorerPlus.Core.Viewing;

/// <param name="Line">The number of the line in the file, from 1.</param>
/// <param name="IsContinued">The row carries on a long line begun in the row above.</param>
/// <param name="IsOpen">The line carries on in the row below.</param>
public readonly record struct TextRow(string Text, long Line, bool IsContinued, bool IsOpen);

public readonly record struct TextPoint(long Row, int Column) : IComparable<TextPoint>
{
    public int CompareTo(TextPoint other) => Row != other.Row ? Row.CompareTo(other.Row) : Column.CompareTo(other.Column);
}

public readonly record struct TextMatch(long Row, int Column, int Length);

public sealed class TextFile : IDisposable
{
    public const int BlockRows = 64;
    public const int MaxNeedle = 400;

    private const int MaxRow = 2048;
    private const int FirstRead = 256 * 1024;
    private const int ChunkSize = 4 << 20;
    private const long RemoteLimit = 64L << 20;
    private const long CloudLimit = 1L << 20;
    private const FileAttributes InCloud = (FileAttributes)0x00400000 | (FileAttributes)0x00040000 | FileAttributes.Offline;

    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _stopped;
    private readonly Lock _lock = new();
    private readonly List<(long Offset, long Line, bool Continued)> _blocks = [];
    private readonly TextKind _kind;
    private readonly int _unit;
    private readonly long _end;
    private long _indexed, _rows, _lines;
    private bool _open, _complete;

    private TextFile(string path, long length, DateTime modified, long end, TextKind kind)
    {
        (Path, Length, Modified, _end, _kind) = (path, length, modified, end, kind);
        _unit = kind.Encoding is UnicodeEncoding ? 2 : 1;
        _indexed = kind.Mark;
        _stopped = _stop.Token;
    }

    public string Path { get; }
    public long Length { get; }
    public DateTime Modified { get; }
    public string EncodingName => _kind.Name;

    /// <summary>Only the start is read: the file is on another computer or in the cloud.</summary>
    public bool IsCut => _end < Length;
    public long End => _end;

    public long Rows { get { lock (_lock) return _rows; } }
    public long Lines { get { lock (_lock) return _lines; } }
    public bool IsComplete { get { lock (_lock) return _complete; } }
    public double Share { get { lock (_lock) return _end == 0 ? 1 : (double)_indexed / _end; } }

    /// <summary>More rows are known, or all of them. Raised on a background thread.</summary>
    public event Action? Progress;

    // null for a binary file or one that can't be read. The start is ready on return, the rest is indexed behind.
    // The file is never held open: a handle would stop renames of the folder and ejects.
    public static TextFile? Open(string path)
    {
        try
        {
            var info = new FileInfo(path);
            var length = info.Length;
            var limit = (info.Attributes & InCloud) != 0 ? CloudLimit : IsRemote(path) ? RemoteLimit : long.MaxValue;
            var end = Math.Min(length, limit);
            var start = new byte[(int)Math.Min(FirstRead, end)];
            var n = ReadAt(path, 0, start);
            if (n < start.Length) (start, end) = (start[..n], n);
            if (TextProbe.Detect(start, end > n) is not { } kind) return null;
            var file = new TextFile(path, length, info.LastWriteTimeUtc, end, kind);
            file.Index(start.AsSpan(kind.Mark), n == end);
            if (!file._complete)
                new Thread(file.IndexRest) { IsBackground = true, Name = "TextIndex", Priority = ThreadPriority.BelowNormal }.Start();
            return file;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        Progress = null;
    }

    private static bool IsRemote(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal) && !path.StartsWith(@"\\?\", StringComparison.Ordinal)) return true;
        try { return System.IO.Path.GetPathRoot(path) is { Length: > 0 } root && new DriveInfo(root).DriveType == DriveType.Network; }
        catch (ArgumentException) { return false; }
    }

    private static int ReadAt(string path, long offset, Span<byte> buffer)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var total = 0;
        while (total < buffer.Length)
        {
            var n = RandomAccess.Read(handle, buffer[total..], offset + total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    // ---------- Index ----------

    private void IndexRest()
    {
        try
        {
            var buffer = new byte[ChunkSize];
            while (!_stopped.IsCancellationRequested)
            {
                var want = (int)Math.Min(ChunkSize, _end - _indexed);
                var n = ReadAt(Path, _indexed, buffer.AsSpan(0, want));
                var last = n < want || _indexed + n >= _end;
                Index(buffer.AsSpan(0, n), last);
                Progress?.Invoke();
                if (last) return;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            lock (_lock) _complete = true;
            Progress?.Invoke();
        }
    }

    // only the indexing thread changes the fields, so it reads them without the lock
    private void Index(ReadOnlySpan<byte> bytes, bool last)
    {
        var added = new List<(long, long, bool)>();
        var (rows, lines, open) = (_rows, _lines, _open);
        var at = 0;
        while (NextRow(bytes[at..], last, out var length, out _, out var nowOpen))
        {
            if (!open) lines++;
            if (rows++ % BlockRows == 0) added.Add((_indexed + at, lines, open));
            open = nowOpen;
            at += length;
        }
        lock (_lock)
        {
            _blocks.AddRange(added);
            (_rows, _lines, _open) = (rows, lines, open);
            _indexed += at;
            _complete = last;
        }
    }

    // false when the bytes end before the row does; the index and the reader have to agree on this
    private bool NextRow(ReadOnlySpan<byte> b, bool last, out int length, out int content, out bool open)
    {
        length = content = 0;
        open = false;
        var window = MaxRow + 2 * _unit;
        var part = b[..Math.Min(b.Length, window)];
        if (_unit == 2) part = part[..(part.Length & ~1)];
        if (part.IsEmpty) return false;

        var at = _unit == 1 ? part.IndexOf((byte)'\n') : MemoryMarshal.Cast<byte, char>(part).IndexOf(Unit('\n')) * 2;
        if (at >= 0)
        {
            length = at + _unit;
            content = at;
            if (_unit == 1 ? at > 0 && part[at - 1] == '\r' : at > 0 && MemoryMarshal.Cast<byte, char>(part)[at / 2 - 1] == Unit('\r')) content -= _unit;
            return true;
        }
        if (part.Length < window && !last) return false;
        if (part.Length <= MaxRow)
        {
            length = content = part.Length;
            return true;
        }

        var cut = MaxRow;
        if (_unit == 2)
        {
            if (char.IsHighSurrogate(Unit(MemoryMarshal.Cast<byte, char>(part)[cut / 2 - 1]))) cut -= 2;
        }
        else if (_kind.Encoding is UTF8Encoding)
        {
            for (var back = 0; back < 3 && (part[cut] & 0xC0) == 0x80; back++) cut--;
        }
        length = content = cut;
        open = true;
        return true;
    }

    // to and from the file's byte order
    private char Unit(char c) => _kind.Encoding.CodePage == 1201 ? (char)((c << 8) | (c >> 8)) : c;

    // ---------- Reading ----------

    // empty when the file can't be read any more; the last block grows while the file is being indexed
    public TextRow[] ReadBlock(long block)
    {
        long offset, line, end;
        bool continued;
        int count;
        lock (_lock)
        {
            if (block < 0 || block >= _blocks.Count) return [];
            (offset, line, continued) = _blocks[(int)block];
            end = block + 1 < _blocks.Count ? _blocks[(int)block + 1].Offset : _indexed;
            count = (int)Math.Min(BlockRows, _rows - block * BlockRows);
        }
        try
        {
            // and one row more, which tells whether the last one goes on
            var bytes = new byte[(int)Math.Min(end - offset + MaxRow + 4, _end - offset)];
            var b = bytes.AsSpan(0, ReadAt(Path, offset, bytes));
            var rows = new List<TextRow>(count);
            while (rows.Count < count && NextRow(b, last: true, out var length, out var content, out var open))
            {
                rows.Add(new TextRow(TextProbe.Decode(_kind, b[..content]), line, continued, open));
                if (!open) line++;
                continued = open;
                b = b[length..];
            }
            return [.. rows];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // null when it is longer than maxChars
    public string? GetText(TextPoint from, TextPoint to, int maxChars, CancellationToken ct = default)
    {
        var text = new StringBuilder();
        for (var block = from.Row / BlockRows; block <= to.Row / BlockRows; block++)
        {
            ct.ThrowIfCancellationRequested();
            var rows = ReadBlock(block);
            if (rows.Length == 0) break;
            for (var i = 0; i < rows.Length; i++)
            {
                var row = block * BlockRows + i;
                if (row < from.Row) continue;
                if (row > to.Row) break;
                var s = rows[i].Text;
                var start = row == from.Row ? Math.Min(from.Column, s.Length) : 0;
                var stop = row == to.Row ? Math.Min(to.Column, s.Length) : s.Length;
                if (stop > start) text.Append(s, start, stop - start);
                if (row < to.Row && !rows[i].IsOpen) text.Append("\r\n");
            }
            if (text.Length > maxChars) return null;
        }
        return text.ToString();
    }

    // ---------- Search ----------

    // blocking, in file order; waits for the index where it has to
    public void Find(string needle, bool matchCase, int limit, Action<List<TextMatch>, double> report, CancellationToken ct)
    {
        if (needle.Length is 0 or > MaxNeedle) return;
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopped);
        ct = both.Token;
        var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        byte[] bytes = [];
        char[] chars = [];
        var starts = new List<int>();
        var found = 0;

        for (var block = 0; found < limit;)
        {
            ct.ThrowIfCancellationRequested();
            long offset, end;
            int next;
            bool complete;
            lock (_lock)
            {
                complete = _complete;
                // the last block may still grow
                var ready = complete ? _blocks.Count : _blocks.Count - 1;
                if (block >= ready)
                {
                    if (complete) return;
                    next = -1;
                    offset = end = 0;
                }
                else
                {
                    offset = _blocks[block].Offset;
                    next = block + 1;
                    while (next < ready && _blocks[next].Offset - offset < ChunkSize) next++;
                    end = next < _blocks.Count ? _blocks[next].Offset : _indexed;
                }
            }
            if (next < 0) { ct.WaitHandle.WaitOne(20); continue; }

            // and one row more, for a match that runs over the end of a long line's part
            var size = (int)Math.Min(end - offset + MaxRow + 4, _end - offset);
            if (bytes.Length < size) bytes = new byte[size + ChunkSize / 4];
            int n;
            try { n = ReadAt(Path, offset, bytes.AsSpan(0, size)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
            if (chars.Length < n * 2 + 16) chars = new char[n * 2 + 16];

            starts.Clear();
            int at = 0, length = 0, own = -1, wanted = (int)(end - offset);
            var wasOpen = false;
            var span = bytes.AsSpan(0, n);
            while (true)
            {
                if (at >= wanted)
                {
                    if (own >= 0) break;
                    own = starts.Count;
                    if (!wasOpen) break;
                }
                if (!NextRow(span[at..], last: true, out var rowLength, out var content, out wasOpen)) break;
                var row = span.Slice(at, content);
                starts.Add(length);
                length += TextProbe.EncodingFor(_kind, row).GetChars(row, chars.AsSpan(length));
                if (!wasOpen) chars[length++] = '\n';
                at += rowLength;
            }
            if (own < 0) own = starts.Count;

            var matches = new List<TextMatch>();
            var text = chars.AsSpan(0, length);
            var ownEnd = own < starts.Count ? starts[own] : length;
            for (int from = 0, r = 0; found < limit;)
            {
                var hit = ((ReadOnlySpan<char>)text[from..]).IndexOf(needle, comparison);
                if (hit < 0 || (hit += from) >= ownEnd) break;
                while (r + 1 < starts.Count && starts[r + 1] <= hit) r++;
                matches.Add(new TextMatch((long)block * BlockRows + r, hit - starts[r], needle.Length));
                found++;
                from = hit + needle.Length;
            }
            report(matches, (double)end / Math.Max(1, _end));
            block = next;
        }
    }
}
