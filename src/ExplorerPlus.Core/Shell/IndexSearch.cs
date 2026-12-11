using System.Text.RegularExpressions;
using ExplorerPlus.Indexing;

namespace ExplorerPlus.Core.Shell;

/// <summary>What the last load of an instant-search location found (written by the loader, read by the status bar).</summary>
public sealed class IndexSearchInfo
{
    public volatile int Total;
    public volatile int Count;
    public volatile bool Scanning;

    public int Limit { get; init; } = IndexSearch.Limit;

    /// <summary>The service had more matches than it returned (before its access check).</summary>
    public bool Truncated => Total > Count && Count >= Limit;

    // a folder walk that stopped at the limit doesn't know how many more there are
    public bool CutUncounted => Total < 0 && Count >= Limit;
}

/// <summary>
/// Instant search: file names from the Explorer+ index service (which reads the NTFS master file table), shown as a
/// search-results location. Its <c>explorerplus-search:</c> URL keeps the query and the scope, so such tabs come back
/// with the session. When the service isn't installed or the scope isn't on an indexed drive, Windows Search
/// (<see cref="SearchLocation"/>) is used instead.
/// </summary>
public static partial class IndexSearch
{
    public const string Scheme = "explorerplus-search:";

    /// <summary>At most this many results are listed (best matches first).</summary>
    public const int Limit = 1000;

    private static readonly TimeSpan StatusLifetime = TimeSpan.FromSeconds(20);
    private static readonly Lock Gate = new();
    private static DateTime _statusAt;
    private static StatusResponse? _status;

    /// <summary>Whether hidden and protected files are searched; set by the app from its settings.</summary>
    public static Func<IndexSearchOptions>? Options { get; set; }

    // how much the user opened a file through Explorer+ (0 never), set by the app; called off the UI thread
    public static Func<string, double>? Usage { get; set; }

    public static bool IsUrl(string? text) => text is not null && text.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Text meant for Windows Search's query language (<c>kind:music</c>, <c>date:today</c>, <c>size:&gt;1MB</c>), which
    /// the index can't answer. A drive letter (<c>C:\</c>) doesn't count.
    /// </summary>
    public static bool IsWindowsSearchQuery(string query) => PropertyRegex().IsMatch(query);

    [GeneratedRegex(@"(^|[\s(])[A-Za-z][A-Za-z.]+:", RegexOptions.CultureInvariant)]
    private static partial Regex PropertyRegex();

    /// <summary>Forget the cached service state (after it was installed or removed).</summary>
    public static void Invalidate()
    {
        lock (Gate) _status = null;
    }

    /// <summary>The service's state, cached for a few seconds; null when it isn't running.</summary>
    public static async Task<StatusResponse?> GetStatusAsync(bool fresh = false, CancellationToken ct = default)
    {
        lock (Gate)
        {
            if (!fresh && _status is not null && DateTime.UtcNow - _statusAt < StatusLifetime) return _status;
        }
        StatusResponse? status = null;
        if (await Task.Run(IndexClient.QueryService, ct).ConfigureAwait(false) == IndexServiceState.Running)
            status = await IndexClient.GetStatusAsync(ct).ConfigureAwait(false);
        lock (Gate)
        {
            _status = status;
            _statusAt = DateTime.UtcNow;
        }
        return status;
    }

    /// <summary>Whether instant search can look inside <paramref name="scope"/>: This PC, or a folder on an indexed drive.</summary>
    public static async Task<bool> CanSearchAsync(ShellLocation? scope)
    {
        if (scope is null || scope.IsSearch) return false;
        if (!scope.IsThisPC && scope.FileSystemPath is not { Length: >= 3 } path) return false;
        var status = await GetStatusAsync().ConfigureAwait(false);
        // an older service would turn the search down, so Windows Search does it until the service is updated
        if (status is not { Speaks: true }) return false;
        if (scope.IsThisPC) return status.Volumes.Count > 0;
        var root = Path.GetPathRoot(scope.FileSystemPath!);
        return status.Volumes.Any(v => string.Equals(v.Root, root, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The results location for <paramref name="query"/> in <paramref name="scope"/>. Makes no shell calls.</summary>
    public static ShellLocation Create(string query, ShellLocation scope)
    {
        query = query.Trim();
        var url = Scheme + "query=" + Uri.EscapeDataString(query) +
                  (scope.FileSystemPath is { } path && !scope.IsThisPC ? "&in=" + Uri.EscapeDataString(path) : "");
        return new ShellLocation
        {
            Pidl = scope.Pidl,
            DisplayName = $"Search results in {scope.DisplayName}",
            ParsingName = url,
            Attributes = scope.Attributes | Interop.SFGAO.FOLDER,
            SearchScope = scope,
            SearchQuery = query,
            IndexResults = new IndexSearchInfo(),
        };
    }

    /// <summary>Rebuilds a search from its URL (session restore, the address bar). Must run on an STA thread.</summary>
    public static ShellLocation? FromUrl(string url)
    {
        if (!IsUrl(url)) return null;
        string? query = "", scopePath = null;
        foreach (var part in url[Scheme.Length..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string value;
            try { value = Uri.UnescapeDataString(part[(eq + 1)..]); }
            catch (UriFormatException) { continue; }
            if (part[..eq].Equals("query", StringComparison.OrdinalIgnoreCase)) query = value;
            else if (part[..eq].Equals("in", StringComparison.OrdinalIgnoreCase)) scopePath = value;
        }
        var pidl = ShellNative.TryParse(scopePath ?? ShellLocation.Known.ThisPC);
        return pidl is null ? null : Create(query, ShellLocation.FromPidl(pidl));
    }

    /// <summary>Asks the service, then stats the hits a chunk at a time so the first rows show at once (no stat once the service knows sizes).</summary>
    internal static IEnumerable<FolderEntry> Enumerate(ShellLocation location, CancellationToken ct)
    {
        var info = location.IndexResults!;
        if (string.IsNullOrWhiteSpace(location.SearchQuery))
        {
            info.Total = info.Count = 0;
            yield break;
        }
        var options = Options?.Invoke() ?? new IndexSearchOptions();
        var scope = location.SearchScope is { IsThisPC: false, FileSystemPath: { } path } ? path : null;
        // an older service turns down the typo flag, so it only goes to one that says it takes it
        var typos = GetStatusAsync(ct: ct).GetAwaiter().GetResult() is { HasTypos: true };
        var request = new SearchRequest(location.SearchQuery ?? "", scope, Limit, options.IncludeHidden, options.IncludeProtected, typos);
        var response = IndexClient.SearchAsync(request, ct).GetAwaiter().GetResult();
        if (response is null && typos) response = IndexClient.SearchAsync(request with { Typos = false }, ct).GetAwaiter().GetResult();
        if (response is null) throw new IOException("The Explorer+ index service isn't responding.");
        if (response.Status == SearchStatus.NotIndexed) throw new IOException("This folder isn't on a drive the index service reads.");
        info.Total = response.Total;
        info.Count = response.Hits.Count;
        info.Scanning = response.Scanning;
        var order = 0;
        foreach (var entry in ToEntries(Rank(response.Hits, request.Query, Usage, ProfileFolder), ct))
        {
            entry.SectionOrder = order++;
            yield return entry;
        }
    }

    private static readonly string ProfileFolder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    // the service's tiers stay; inside one, files opened before, then the profile's, the rest, system folders
    internal static List<SearchHit> Rank(List<SearchHit> hits, string query, Func<string, double>? usage, string? profile)
    {
        var parsed = IndexQuery.Parse(query);
        return hits
            .Select((hit, i) => (Hit: hit, Tier: parsed.TierOf(Path.GetFileName(hit.Path.AsSpan())), Used: usage?.Invoke(hit.Path) ?? 0,
                Place: PlaceOf(hit.Path, profile), Index: i))
            .OrderBy(x => x.Tier)
            .ThenByDescending(x => x.Used)
            .ThenBy(x => x.Place)
            .ThenBy(x => x.Index)
            .Select(x => x.Hit)
            .ToList();
    }

    // 0 under the profile (not its AppData), 2 in Windows, Program Files or ProgramData on any drive, 1 elsewhere
    internal static int PlaceOf(string path, string? profile)
    {
        if (!string.IsNullOrEmpty(profile) && path.Length > profile.Length && path[profile.Length] == '\\' &&
            path.StartsWith(profile, StringComparison.OrdinalIgnoreCase))
        {
            var rest = path.AsSpan(profile.Length + 1);
            return rest.StartsWith("AppData", StringComparison.OrdinalIgnoreCase) && (rest.Length == 7 || rest[7] == '\\') ? 1 : 0;
        }
        var root = Path.GetPathRoot(path.AsSpan()).Length;
        if (root == 0) return 1;
        var top = path.AsSpan(root);
        var slash = top.IndexOf('\\');
        if (slash >= 0) top = top[..slash];
        return top.Equals("Windows", StringComparison.OrdinalIgnoreCase) || top.Equals("Program Files", StringComparison.OrdinalIgnoreCase) ||
               top.Equals("Program Files (x86)", StringComparison.OrdinalIgnoreCase) || top.Equals("ProgramData", StringComparison.OrdinalIgnoreCase)
            ? 2 : 1;
    }

    // the hits as entries, in order; ones without a size or time are statted a chunk at a time
    internal static IEnumerable<FolderEntry> ToEntries(List<SearchHit> all, CancellationToken ct)
    {
        const int chunk = 256;
        for (var i = 0; i < all.Count; i += chunk)
        {
            ct.ThrowIfCancellationRequested();
            var hits = all.Skip(i).Take(chunk).ToList();
            var unknown = hits.Where(h => h.Size < 0 || h.Modified <= 0).Select(h => h.Path).ToList();
            var statted = unknown.Count == 0 ? null
                : HomeFeed.StatAll(unknown, ct).Where(e => e.Path is not null).ToDictionary(e => e.Path!, StringComparer.OrdinalIgnoreCase);
            foreach (var hit in hits)
            {
                var entry = hit.Size >= 0 && hit.Modified > 0
                    ? FastFolderEnumerator.FromIndex(hit.Path, hit.Attributes, hit.Size, hit.Modified, hit.Created)
                    : statted!.GetValueOrDefault(hit.Path);
                if (entry is not null) yield return entry;
            }
        }
    }

    /// <summary>
    /// Folder totals from the index service, -1 for each one it can't answer; null when the service has no sizes for
    /// any of these drives, so the caller measures them itself.
    /// </summary>
    public static async Task<long[]?> GetFolderSizesAsync(IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        if (paths.Count == 0) return null;
        if (paths.Count > IndexProtocol.MaxFolderSizes)
        {
            var all = new List<long>(paths.Count);
            foreach (var chunk in paths.Chunk(IndexProtocol.MaxFolderSizes))
            {
                if (await GetFolderSizesAsync(chunk, ct).ConfigureAwait(false) is not { } part) return null;
                all.AddRange(part);
            }
            return [.. all];
        }
        var status = await GetStatusAsync(ct: ct).ConfigureAwait(false);
        // a cached status from while the service was still reading sizes would send every folder to the slow walk
        if (status is not null && !HasSizesFor(status, paths) && paths.Any(p => SizesComing(status, p)))
            status = await GetStatusAsync(fresh: true, ct: ct).ConfigureAwait(false);
        if (status is not { Speaks: true } || !HasSizesFor(status, paths)) return null;
        return await IndexClient.GetFolderSizesAsync(paths, ct).ConfigureAwait(false);
    }

    /// <summary>The service is running and still reading the sizes of the drive that holds <paramref name="path"/>.</summary>
    public static async Task<bool> FolderSizesComingAsync(string path, CancellationToken ct = default)
    {
        var status = await GetStatusAsync(fresh: true, ct: ct).ConfigureAwait(false);
        return status is not null && SizesComing(status, path);
    }

    private static bool HasSizesFor(StatusResponse status, IReadOnlyList<string> paths) =>
        paths.Any(p => status.Volumes.Any(v => v.HasSizes && p.StartsWith(v.Root, StringComparison.OrdinalIgnoreCase)));

    private static bool SizesComing(StatusResponse status, string path) =>
        status.Volumes.Any(v => !v.HasSizes && v.State != VolumeState.Failed && path.StartsWith(v.Root, StringComparison.OrdinalIgnoreCase));
}
