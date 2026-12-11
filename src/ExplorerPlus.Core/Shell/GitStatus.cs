using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace ExplorerPlus.Core.Shell;

public enum GitState { Clean, Ignored, Untracked, Added, Renamed, Staged, Modified, Deleted, Conflict }

public static class GitStatus
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RootLifetime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private static readonly ConcurrentDictionary<string, (string? Root, long At)> Roots = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (Task<Snapshot?> Task, long At)> Snapshots = new(StringComparer.OrdinalIgnoreCase);
    private static long _noGitAt;

    internal static string Executable { get; set; } = "git";
    internal static TimeSpan NoGitRetry { get; set; } = TimeSpan.FromMinutes(1);

    internal sealed class Snapshot
    {
        // paths relative to the repository root, with forward slashes; folders end with a slash
        public Dictionary<string, GitState> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(string Prefix, GitState State)> Folders { get; } = [];
    }

    public static string Label(GitState state) => state switch
    {
        GitState.Clean => "",
        GitState.Staged => "Staged",
        _ => state.ToString(),
    };

    // null when the item isn't in a repository or git can't be run
    public static async Task<GitState?> GetAsync(string path, bool isFolder, CancellationToken ct = default)
    {
        if (NoGit) return null;
        var folder = isFolder ? path : Path.GetDirectoryName(path) ?? path;
        var root = KnownRoot(folder, out var known) ? known : await Task.Run(() => FindRoot(folder), ct).ConfigureAwait(false);
        if (root is null) return null;
        var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
        if (relative == ".") return null;
        if (relative == ".git" || relative.StartsWith(".git/", StringComparison.OrdinalIgnoreCase)) return null;
        var snapshot = await GetSnapshotAsync(root).WaitAsync(ct).ConfigureAwait(false);
        return snapshot is null ? null : StateOf(snapshot, relative, isFolder);
    }

    public static void Invalidate() => Snapshots.Clear();

    public static void Invalidate(string root) => Snapshots.TryRemove(root, out _);

    // installing git doesn't need a restart
    private static bool NoGit
    {
        get
        {
            var at = Interlocked.Read(ref _noGitAt);
            return at != 0 && Environment.TickCount64 - at < NoGitRetry.TotalMilliseconds;
        }
    }

    // the repository of a folder on a local drive; null outside one, inside .git and on network drives
    public static string? RepositoryOf(string folder)
    {
        if (!IsLocal(folder) || FindRoot(folder) is not { } root) return null;
        var relative = Path.GetRelativePath(root, folder).Replace('\\', '/');
        return relative == ".git" || relative.StartsWith(".git/", StringComparison.OrdinalIgnoreCase) ? null : root;
    }

    // never on a drive root, where git status would read the whole drive
    public static bool ShowsColumnIn(string folder, string? root) => root is not null && !IsDriveRoot(folder) && !IsDriveRoot(root);

    private static bool IsDriveRoot(string path) => path.TrimEnd('\\').Length <= 2;

    private static bool IsLocal(string folder)
    {
        if (folder.Length < 3 || folder[1] != ':' || !char.IsAsciiLetter(folder[0])) return false;
        try { return new DriveInfo(folder[..1]).DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Ram; }
        catch { return false; }
    }

    // where HEAD and index are: .git, or the folder a worktree's or submodule's .git file names
    internal static string? GitDir(string root)
    {
        var dotGit = Path.Combine(root, ".git");
        if (Directory.Exists(dotGit)) return dotGit;
        try
        {
            var line = File.ReadLines(dotGit).FirstOrDefault();
            if (line is null || !line.StartsWith("gitdir:", StringComparison.Ordinal)) return null;
            var dir = Path.GetFullPath(Path.Combine(root, line[7..].Trim()));
            return Directory.Exists(dir) ? dir : null;
        }
        catch { return null; }
    }

    internal static GitState StateOf(Snapshot snapshot, string relative, bool isFolder)
    {
        if (!isFolder && snapshot.Files.TryGetValue(relative, out var own)) return own;
        var key = isFolder ? relative.TrimEnd('/') + "/" : relative;
        foreach (var (prefix, state) in snapshot.Folders)
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return state;
        if (!isFolder) return GitState.Clean;

        // a folder shows the most pressing change inside it; ignored files alone don't count
        var worst = GitState.Clean;
        foreach (var (file, state) in snapshot.Files)
            if (state > worst && state != GitState.Ignored && file.StartsWith(key, StringComparison.OrdinalIgnoreCase)) worst = state;
        foreach (var (prefix, state) in snapshot.Folders)
            if (state > worst && state != GitState.Ignored && prefix.StartsWith(key, StringComparison.OrdinalIgnoreCase)) worst = state;
        return worst is GitState.Untracked or GitState.Clean ? worst : worst == GitState.Conflict ? GitState.Conflict : GitState.Modified;
    }

    private static bool KnownRoot(string folder, out string? root)
    {
        root = null;
        if (!Roots.TryGetValue(folder, out var known) || Environment.TickCount64 - known.At >= RootLifetime.TotalMilliseconds) return false;
        root = known.Root;
        return true;
    }

    internal static string? FindRoot(string folder)
    {
        if (KnownRoot(folder, out var known)) return known;
        var now = Environment.TickCount64;
        string? root = null;
        for (var dir = folder.TrimEnd('\\'); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir)?.TrimEnd('\\'))
        {
            var git = Path.Combine(dir.Length == 2 ? dir + "\\" : dir, ".git");
            if (Directory.Exists(git) || File.Exists(git))
            {
                root = dir.Length == 2 ? dir + "\\" : dir;
                break;
            }
            if (dir.Length <= 3) break;
        }
        if (Roots.Count > 10_000) Roots.Clear();
        Roots[folder] = (root, now);
        return root;
    }

    private static Task<Snapshot?> GetSnapshotAsync(string root)
    {
        var now = Environment.TickCount64;
        if (Snapshots.TryGetValue(root, out var known) && now - known.At < Lifetime.TotalMilliseconds) return known.Task;
        var task = Task.Run(() => Read(root));
        Snapshots[root] = (task, now);
        return task;
    }

    private static Snapshot? Read(string root)
    {
        var info = new ProcessStartInfo(Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "-C", root, "--no-optional-locks", "-c", "core.quotepath=off", "status", "--porcelain=v1", "-z", "--ignored=matching", "-unormal" })
            info.ArgumentList.Add(a);
        try
        {
            using var process = Process.Start(info);
            if (process is null) return null;
            Interlocked.Exchange(ref _noGitAt, 0);
            _ = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(Timeout))
            {
                try { process.Kill(); } catch { }
                return null;
            }
            return process.ExitCode == 0 ? Parse(output.GetAwaiter().GetResult()) : null;
        }
        catch (Win32Exception)
        {
            Interlocked.Exchange(ref _noGitAt, Environment.TickCount64); // not installed
            return null;
        }
    }

    internal static Snapshot Parse(string output)
    {
        var snapshot = new Snapshot();
        var fields = output.Split('\0');
        for (var i = 0; i < fields.Length; i++)
        {
            var f = fields[i];
            if (f.Length < 4) continue;
            char x = f[0], y = f[1];
            var path = f[3..];
            if (x is 'R' or 'C') i++; // the original path follows
            var state = StateOf(x, y);
            if (path.EndsWith('/')) snapshot.Folders.Add((path, state));
            else snapshot.Files[path] = state;
        }
        return snapshot;
    }

    private static GitState StateOf(char x, char y) => (x, y) switch
    {
        ('?', '?') => GitState.Untracked,
        ('!', '!') => GitState.Ignored,
        ('U', _) or (_, 'U') or ('A', 'A') or ('D', 'D') => GitState.Conflict,
        (_, 'D') or ('D', _) => GitState.Deleted,
        (_, 'M') or (_, 'T') => GitState.Modified,
        ('R', _) => GitState.Renamed,
        ('A', _) => GitState.Added,
        _ => GitState.Staged,
    };
}
