using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using ExplorerPlus.Indexing;
using ExplorerPlus.Interop;
using Microsoft.Win32.SafeHandles;

namespace ExplorerPlus.Core.Shell;

public sealed class ContentSearchInfo
{
    internal int ReadCount, NotReadCount, PartCount;

    public int Read => Volatile.Read(ref ReadCount);
    public int NotRead => Volatile.Read(ref NotReadCount);
    public int ReadInPart => Volatile.Read(ref PartCount);
    public volatile bool Truncated;
}

public static partial class ContentSearch
{
    public const string Scheme = "explorerplus-content:";
    public const string Prefix = "content:";
    public const int Limit = 10_000;

    private const long MaxTextBytes = 20L << 20, MaxDocumentBytes = 50L << 20;
    private const int BlockSize = 64 * 1024, ProbeSize = 8 * 1024;
    private const int Before = 20, After = 160;
    private const uint NotLocal = FileAttr.OFFLINE | FileAttr.RECALL_ON_OPEN | FileAttr.RECALL_ON_DATA_ACCESS;
    private static readonly TimeSpan BatchTime = TimeSpan.FromMilliseconds(200);

    private static readonly HashSet<string> Binary = new((
        ".exe .dll .sys .pdb .obj .o .lib .a .so .class .jar .pyc .wasm .node .msi .msix .cab .cat .bin .dat .iso .img .vhd .vhdx .vmdk " +
        ".zip .7z .rar .gz .tgz .xz .bz2 .zst .tar .nupkg .whl .apk .pack .idx " +
        ".jpg .jpeg .png .gif .bmp .ico .webp .avif .heic .heif .tif .tiff .psd .raw .cr2 .nef .arw .dng " +
        ".mp3 .m4a .aac .flac .wav .ogg .opus .wma .mp4 .mkv .avi .mov .wmv .webm .m4v .mpg .mpeg .ts2 .vob " +
        ".ttf .otf .woff .woff2 .eot .db .sqlite .sqlite3 .mdb .accdb .pst .ost .lnk").Split(' '), StringComparer.OrdinalIgnoreCase);

    private static readonly Encoding Ansi, StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);

    static ContentSearch()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Ansi = Encoding.GetEncoding((int)Kernel32.GetACP());
    }

    [GeneratedRegex(@"(^|\s)content:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PrefixRegex();

    public static bool IsQuery(string query) => PrefixRegex().IsMatch(query);

    // "*.cs content:some words": names before the prefix, the text after it (quotes are optional)
    internal static (string Names, string Text) Split(string query)
    {
        var match = PrefixRegex().Match(query);
        if (!match.Success) return (query.Trim(), "");
        var names = query[..match.Index];
        var text = query[(match.Index + match.Length)..].Trim();
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            if (end > 0) names += " " + text[(end + 1)..];
            text = end > 0 ? text[1..end] : text[1..];
        }
        return (names.Trim(), text);
    }

    public static string TextOf(string query) => Split(query).Text;

    public static bool CanSearch(ShellLocation? scope) => scope is { IsFileSystemFolder: true, IsSearch: false };

    public static bool IsUrl(string? text) => text?.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase) == true;

    // makes no shell calls
    public static ShellLocation Create(string query, ShellLocation folder)
    {
        query = query.Trim();
        return new ShellLocation
        {
            Pidl = folder.Pidl,
            DisplayName = $"“{TextOf(query)}” inside files in {folder.DisplayName}",
            ParsingName = Scheme + "query=" + Uri.EscapeDataString(query) + "&in=" + Uri.EscapeDataString(folder.FileSystemPath!),
            Attributes = folder.Attributes | SFGAO.FOLDER,
            SearchScope = folder,
            SearchQuery = query,
            ContentResults = new ContentSearchInfo(),
        };
    }

    // must run on an STA thread
    public static ShellLocation? FromUrl(string url)
    {
        if (!IsUrl(url)) return null;
        string? query = null, folder = null;
        foreach (var part in url[Scheme.Length..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var value = Uri.UnescapeDataString(part[(eq + 1)..]);
            if (part[..eq] == "query") query = value;
            else if (part[..eq] == "in") folder = value;
        }
        if (query is null || TextOf(query).Length == 0 || folder is null || ShellNative.TryParse(folder) is not { } pidl) return null;
        var scope = ShellLocation.FromPidl(pidl);
        return CanSearch(scope) ? Create(query, scope) : null;
    }

    // batches come at a steady pace, empty ones too, so the last files found never wait for the next
    internal static void Run(ShellLocation location, Action<List<FolderEntry>> write, CancellationToken ct)
    {
        var info = location.ContentResults!;
        info.ReadCount = info.NotReadCount = info.PartCount = 0;
        info.Truncated = false;
        var (names, text) = Split(location.SearchQuery!);
        if (text.Length == 0) return;
        var root = location.SearchScope!.FileSystemPath!;
        var options = IndexSearch.Options?.Invoke() ?? new IndexSearchOptions();
        var query = IndexQuery.Parse(names);
        var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var files = new BlockingCollection<FolderEntry>(512);
        var found = new ConcurrentQueue<FolderEntry>();
        var count = 0;
        var filters = new ConcurrentBag<FilterClient>();

        void Walk()
        {
            try { WalkFiles(root, query, options, info, files, stop.Token); }
            finally { files.CompleteAdding(); }
        }

        void Read()
        {
            var background = VolumeNative.SetThreadPriority(VolumeNative.GetCurrentThread(), VolumeNative.THREAD_MODE_BACKGROUND_BEGIN);
            using var filter = new FilterClient();
            filters.Add(filter);
            var reader = new Reader(text, filter, info, stop.Token);
            try
            {
                foreach (var file in files.GetConsumingEnumerable(stop.Token))
                {
                    if (reader.Find(file) is not { } match) continue;
                    var order = Interlocked.Increment(ref count);
                    if (order > Limit)
                    {
                        info.Truncated = true;
                        stop.Cancel();
                        break;
                    }
                    file.Match = match;
                    file.SectionOrder = order;
                    found.Enqueue(file);
                }
            }
            finally
            {
                if (background) VolumeNative.SetThreadPriority(VolumeNative.GetCurrentThread(), VolumeNative.THREAD_MODE_BACKGROUND_END);
            }
        }

        var work = Enumerable.Range(0, Readers(root)).Select(_ => (Action)Read).Prepend(Walk)
            .Select(a => Task.Factory.StartNew(a, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        var all = Task.WhenAll(work);
        try
        {
            while (true)
            {
                bool done;
                try { done = all.Wait(BatchTime, ct); }
                catch (AggregateException) { done = true; }
                var batch = new List<FolderEntry>();
                while (found.TryDequeue(out var file)) batch.Add(file);
                write(batch);
                if (done) break;
            }
            // hitting the limit cancels the rest, which isn't an error
            if (all.Exception?.Flatten().InnerExceptions.FirstOrDefault(e => e is not OperationCanceledException) is { } error) throw error;
        }
        finally
        {
            stop.Cancel();
            foreach (var filter in filters) filter.Dispose();
        }
    }

    // a hard disk reads one file at a time; a server answers several
    private static int Readers(string root)
    {
        var drive = Path.GetPathRoot(root)!;
        if (drive.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(drive).DriveType == DriveType.Network) return 4;
        return DriveService.IsSsd(drive) == true ? Math.Clamp(Environment.ProcessorCount / 2, 2, 8) : 1;
    }

    private static void WalkFiles(string root, IndexQuery query, IndexSearchOptions options, ContentSearchInfo info,
        BlockingCollection<FolderEntry> files, CancellationToken ct)
    {
        var top = root.TrimEnd('\\');
        var stack = new Stack<string>();
        stack.Push(top);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            var atTop = ReferenceEquals(dir, top);
            List<FolderEntry> listed;
            try { listed = FastFolderEnumerator.Enumerate(dir, ct).ToList(); }
            catch (Exception ex) when (ex is not OperationCanceledException && !atTop)
            {
                Interlocked.Increment(ref info.NotReadCount);
                continue;
            }
            foreach (var file in listed.Where(e => !e.IsFolder && Visible(e, options)).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
                if (!Binary.Contains(file.Extension) && query.MatchesName(file.Name, out _) && query.MatchesPath(file.Path)) files.Add(file, ct);
            // junctions and links aren't followed (they can loop)
            foreach (var sub in listed.Where(e => e.IsFolder && (e.FileAttributes & FileAttr.REPARSE_POINT) == 0 && Visible(e, options) && !IsExcluded(e.Name))
                         .OrderByDescending(e => e.Name, StringComparer.OrdinalIgnoreCase))
                stack.Push(sub.Path!);
        }
    }

    private static bool Visible(FolderEntry e, IndexSearchOptions options) =>
        (options.IncludeHidden || !e.IsHidden) && (options.IncludeProtected || !e.IsProtectedSystem);

    private static bool IsExcluded(string name) =>
        name.Equals(".git", StringComparison.OrdinalIgnoreCase) || name.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase);

    // one per thread: it keeps its buffers
    internal sealed class Reader(string text, FilterClient filter, ContentSearchInfo info, CancellationToken ct)
    {
        private readonly byte[] _bytes = new byte[BlockSize];
        private readonly char[] _chars = new char[BlockSize + Before + After + text.Length * 2 + 16];
        private readonly string _words = Words(text);

        // the first line with the text, or null
        public string? Find(FolderEntry file)
        {
            if ((file.FileAttributes & NotLocal) != 0)
            {
                Interlocked.Increment(ref info.NotReadCount);
                return null;
            }
            try
            {
                var zipped = DocumentText.IsZipped(file.Extension);
                if (!zipped && !DocumentText.IsFiltered(file.Extension)) return FindInText(file.Path!);
                var document = file.Size > MaxDocumentBytes ? null
                    : zipped ? DocumentText.ReadZipped(file.Path!, ct) : filter.Read(file.Path!);
                if (document is null)
                {
                    Interlocked.Increment(ref info.NotReadCount);
                    return null;
                }
                Interlocked.Increment(ref info.ReadCount);
                var words = Words(document);
                var at = words.IndexOf(_words, StringComparison.OrdinalIgnoreCase);
                return at < 0 ? null : Snippet(words, at, _words.Length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Xml.XmlException or NotSupportedException)
            {
                Interlocked.Increment(ref info.NotReadCount);
                return null;
            }
        }

        private string? FindInText(string path)
        {
            using var handle = File.OpenHandle(FastFolderEnumerator.ToLongPath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
            var length = RandomAccess.GetLength(handle);
            var end = Math.Min(length, MaxTextBytes);
            long at = 0, lines = 0;
            var have = 0;
            Decoder? decoder = null;
            var multibyte = false;
            var again = false;
            while (at < end)
            {
                ct.ThrowIfCancellationRequested();
                var got = RandomAccess.Read(handle, _bytes.AsSpan(0, (int)Math.Min(BlockSize, end - at)), at);
                if (got == 0) break;
                var block = _bytes.AsSpan(0, got);
                if (at == 0)
                {
                    decoder = DecoderFor(block, out var mark);
                    if (decoder is null)
                    {
                        Interlocked.Increment(ref info.ReadCount);
                        return null; // binary
                    }
                    block = block[mark..];
                }
                at += got;
                var last = at >= end;
                have += Decode(ref decoder!, block, _chars.AsSpan(have), last && end == length, ref multibyte);

                var chars = _chars.AsSpan(0, have);
                var hit = chars.IndexOf(text, StringComparison.OrdinalIgnoreCase);
                if (hit >= 0 && (last || again || have - hit - text.Length >= After))
                {
                    Interlocked.Increment(ref info.ReadCount);
                    return $"{lines + chars[..hit].Count('\n') + 1}: {Snippet(chars, hit, text.Length)}";
                }
                // a hit at the very end waits for the rest of its line
                again = hit >= 0;
                var keep = Math.Max(0, (hit >= 0 ? hit : have - text.Length) - Before - 1);
                lines += chars[..keep].Count('\n');
                chars[keep..].CopyTo(_chars);
                have -= keep;
            }
            Interlocked.Increment(ref info.ReadCount);
            if (end < length) Interlocked.Increment(ref info.PartCount);
            return null;
        }

        private static Decoder? DecoderFor(ReadOnlySpan<byte> start, out int mark)
        {
            mark = 0;
            if (start.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) { mark = 3; return Encoding.UTF8.GetDecoder(); }
            if (start.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])) { mark = 2; return Encoding.Unicode.GetDecoder(); }
            if (start.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF])) { mark = 2; return Encoding.BigEndianUnicode.GetDecoder(); }
            return start[..Math.Min(start.Length, ProbeSize)].Contains((byte)0) ? null : StrictUtf8.GetDecoder();
        }

        // without a mark it is UTF-8 until a byte says otherwise, then the ANSI code page
        private static int Decode(ref Decoder decoder, ReadOnlySpan<byte> block, Span<char> chars, bool flush, ref bool multibyte)
        {
            try
            {
                var got = decoder.GetChars(block, chars, flush);
                multibyte |= got != block.Length;
                return got;
            }
            catch (DecoderFallbackException)
            {
                decoder = (multibyte ? Encoding.UTF8 : Ansi).GetDecoder();
                return decoder.GetChars(block, chars, flush);
            }
        }

        private static string Snippet(ReadOnlySpan<char> chars, int hit, int length)
        {
            var from = Math.Max(0, hit - Before);
            var line = chars[from..hit].LastIndexOfAny('\r', '\n');
            var start = line < 0 ? from : from + line + 1;
            var to = Math.Min(chars.Length, hit + length + After);
            var stop = chars[(hit + length)..to].IndexOfAny('\r', '\n');
            var end = stop < 0 ? to : hit + length + stop;
            var shown = Words(chars[start..end]);
            var cut = line < 0 && from > 0 && chars[from - 1] is not ('\r' or '\n');
            return (cut ? "…" : "") + shown + (stop < 0 && to < chars.Length ? "…" : "");
        }

        // runs of spaces, line ends and control characters as one space
        private static string Words(ReadOnlySpan<char> chars)
        {
            var words = new StringBuilder(chars.Length);
            var space = false;
            foreach (var c in chars)
            {
                if (char.IsWhiteSpace(c) || char.IsControl(c)) { space = words.Length > 0; continue; }
                if (space) words.Append(' ');
                space = false;
                words.Append(c);
            }
            return words.ToString();
        }
    }
}
