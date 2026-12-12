using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Shell;

public sealed record DeleteCount(int Items, bool HasFolders, long Files, long Folders, long Bytes, bool Done)
{
    public long Entries => Files + Folders;
}

internal sealed record FastDeleteResult(IReadOnlyList<int> Deleted, IReadOnlyList<int> ForShell, int Failed);

// InTurn: one folder after another, only a big folder's files shared
internal readonly record struct DeletePace(int Threads, bool InTurn);

public static class FastDelete
{
    private static readonly int Threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
    internal static readonly DeletePace Ssd = new(Threads, false);
    // a hard disk is faster one folder at a time (I56)
    internal static readonly DeletePace Disk = new(Threads, true);
    private const int Batch = 256;
    private const int EachNoticeLimit = 10;
    private const int ProgressStep = 128;
    private const uint ShareAll = VolumeNative.FILE_SHARE_READ | VolumeNative.FILE_SHARE_WRITE | VolumeNative.FILE_SHARE_DELETE;
    private const uint OpenFlags = VolumeNative.FILE_FLAG_BACKUP_SEMANTICS | VolumeNative.FILE_FLAG_OPEN_REPARSE_POINT;
    private const int ErrorInvalidFunction = 1, ErrorFileNotFound = 2, ErrorPathNotFound = 3, ErrorAccessDenied = 5;
    private const int ErrorNotSupported = 50, ErrorInvalidParameter = 87;
    internal const int ErrorSharingViolation = 32, ErrorLockViolation = 33;

    public static bool IsInUse(int hresult) => hresult == HResultOf(ErrorSharingViolation) || hresult == HResultOf(ErrorLockViolation);

    private static int HResultOf(int error) => unchecked((int)0x80070000) | error;

    public static string PromptText(IReadOnlyList<string> paths, DeleteCount count)
    {
        var what = paths.Count == 1 ? $"\u201c{Path.GetFileName(paths[0].TrimEnd('\\'))}\u201d" : $"{paths.Count:N0} items";
        var details = SizeFormat.FormatWithBytes(count.Bytes);
        if (count.HasFolders)
            details += $", {(count.Files == 1 ? "1 file" : $"{count.Files:N0} files")} {(paths.Count == 1 ? "inside" : "in all")}";
        if (!count.Done) details = $"counting\u2026 {details} so far";
        return $"Permanently delete {what} ({details})? This can't be undone.";
    }

    // never follows links; touches the disk, so never on the UI thread
    public static DeleteCount Count(IReadOnlyList<string> paths, IProgress<DeleteCount>? progress = null, CancellationToken ct = default)
    {
        long files = 0, folders = 0, bytes = 0, seen = 0;
        var hasFolders = false;
        var clock = Stopwatch.StartNew();
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true };
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { continue; }
            if (!attributes.HasFlag(FileAttributes.Directory) || attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                files++;
                try { if (!attributes.HasFlag(FileAttributes.Directory)) bytes += new FileInfo(path).Length; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                continue;
            }
            hasFolders = true;
            folders++;
            var entries = new FileSystemEnumerable<(bool IsFolder, long Size)>(path,
                (ref FileSystemEntry e) => (e.IsDirectory, e.IsDirectory ? 0 : e.Length), options)
            {
                ShouldRecursePredicate = (ref FileSystemEntry e) => (e.Attributes & FileAttributes.ReparsePoint) == 0,
            };
            try
            {
                foreach (var (isFolder, size) in entries)
                {
                    if (isFolder) folders++;
                    else
                    {
                        files++;
                        bytes += size;
                    }
                    if (++seen % 1024 != 0) continue;
                    ct.ThrowIfCancellationRequested();
                    if (progress is not null && clock.ElapsedMilliseconds >= 100)
                    {
                        progress.Report(new DeleteCount(paths.Count, hasFolders, files, folders, bytes, false));
                        clock.Restart();
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return new DeleteCount(paths.Count, hasFolders, files, folders, bytes, true);
    }

    // in-use failures go to the log, anything else left to the shell
    internal static FastDeleteResult Run(IReadOnlyList<string> sources, FileOpLog? log, long expected = 0, Func<string, bool?>? isSsd = null)
    {
        var (plan, shell) = Plan(sources);
        if (plan.Count == 0) return new FastDeleteResult([], shell, 0);
        var walk = new Walk(plan, log, expected, PaceOf(plan.Select(r => r.Volume), isSsd ?? DriveService.IsSsd));
        walk.Run();

        var deleted = new List<int>();
        var failed = 0;
        foreach (var root in plan)
        {
            if (root.Errors.Count == 0 && (File.Exists(root.Path) || Directory.Exists(root.Path))) root.Errors.Add((root.Path, -1));
            if (root.Errors.Count == 0)
            {
                deleted.Add(root.Index);
                log?.RecordDelete(root.Path, null);
            }
            else if (log is null || root.Errors.Any(e => e.Error is not (ErrorSharingViolation or ErrorLockViolation)))
                shell.Add(root.Index);
            else
            {
                failed++;
                foreach (var (path, error) in root.Errors) log.RecordFailure(FileOpKind.Delete, path, HResultOf(error));
            }
        }
        if (plan.Count >= EachNoticeLimit)
            foreach (var folder in plan.Where(r => r.Errors.Count == 0).Select(r => Path.GetDirectoryName(r.Path)!).Distinct(StringComparer.OrdinalIgnoreCase))
                ShellNotify.UpdateDir(folder);
        // part of what was inside is gone
        foreach (var root in plan.Where(r => r.Errors.Count > 0 && r is { IsFolder: true, IsLink: false }))
            ShellNotify.UpdateDir(root.Path);
        log?.ReportProgress(1);
        shell.Sort();
        return new FastDeleteResult(deleted, shell, failed);
    }

    // one entry and all under it, never through a link and without notices; true once it's gone
    internal static bool DeleteTree(string path, Func<string, bool?>? isSsd = null)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        if (!attributes.HasFlag(FileAttributes.Directory) || attributes.HasFlag(FileAttributes.ReparsePoint)) return DeleteOne(Long(path)) == 0;
        var root = new Root(0, path, true, false, VolumeOf(path));
        new Walk([root], null, 0, PaceOf([root.Volume], isSsd ?? DriveService.IsSsd), notify: false).Run();
        return root.Errors.Count == 0 && !Path.Exists(path);
    }

    // every drive asked once; an unknown drive counts as a hard disk, and a hard disk anywhere sets the pace
    internal static DeletePace PaceOf(IEnumerable<string?> volumes, Func<string, bool?> isSsd) =>
        volumes.Distinct(StringComparer.OrdinalIgnoreCase).All(v => v is not null && isSsd(v) == true) ? Ssd : Disk;

    private static (List<Root> Plan, List<int> Shell) Plan(IReadOnlyList<string> sources)
    {
        var plan = new List<Root>();
        var shell = new List<int>();
        var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var local = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var everything = Enumerable.Range(0, sources.Count).ToList();
        for (var index = 0; index < sources.Count; index++)
        {
            try
            {
                var source = Normal(sources[index]);
                if (!all.Add(source)) return ([], everything);
                var parent = Path.GetDirectoryName(source);
                if (Path.GetFileName(source).Length == 0 || parent is null || source.StartsWith(@"\\", StringComparison.Ordinal) ||
                    source.Contains(@"\$Recycle.Bin", StringComparison.OrdinalIgnoreCase) || LocalVolume(parent, local) is not { } volume)
                {
                    shell.Add(index);
                    continue;
                }
                var attributes = File.GetAttributes(source);
                if ((attributes & FastRecycle.Cloud) != 0) shell.Add(index);
                else plan.Add(new Root(index, source, attributes.HasFlag(FileAttributes.Directory), attributes.HasFlag(FileAttributes.ReparsePoint), volume));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                shell.Add(index);
            }
        }

        // an item inside another one would be gone before its turn
        foreach (var source in all)
            for (var dir = Path.GetDirectoryName(source); dir is not null; dir = Path.GetDirectoryName(dir))
                if (all.Contains(dir)) return ([], everything);
        return (plan, shell);
    }

    // the root of a fixed or removable NTFS or ReFS drive with a letter, else null
    private static string? LocalVolume(string folder, Dictionary<string, string?> cache)
    {
        if (cache.TryGetValue(folder, out var known)) return known;
        if (VolumeOf(folder) is not { } mount) return cache[folder] = null;
        var fs = new char[32];
        var ok = Kernel32.GetDriveTypeW(mount) is VolumeNative.DRIVE_FIXED or VolumeNative.DRIVE_REMOVABLE &&
                 VolumeNative.GetVolumeInformationW(mount, null, 0, out _, out _, out _, fs, fs.Length) &&
                 new string(fs).TrimEnd('\0') is "NTFS" or "ReFS";
        return cache[folder] = ok ? mount : null;
    }

    // a drive letter's root, null for a mount point or a path that isn't there
    private static string? VolumeOf(string path)
    {
        var root = new char[260];
        return Kernel32.GetVolumePathNameW(path, root, (uint)root.Length) && new string(root).TrimEnd('\0') is { Length: 3 } mount ? mount : null;
    }

    private static string Normal(string path)
    {
        var full = Path.GetFullPath(path);
        return full.Length > 3 ? full.TrimEnd('\\') : full;
    }

    private static string Long(string path) => @"\\?\" + path;

    private static string Short(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;

    // the entry itself, never what a link points to; 0 when it's gone
    internal static unsafe int DeleteOne(string path)
    {
        using (var handle = VolumeNative.CreateFileW(path, VolumeNative.DELETE, ShareAll, IntPtr.Zero, VolumeNative.OPEN_EXISTING, OpenFlags, IntPtr.Zero))
        {
            if (handle.IsInvalid) return Gone(Marshal.GetLastWin32Error());
            var flags = VolumeNative.FILE_DISPOSITION_FLAG_DELETE | VolumeNative.FILE_DISPOSITION_FLAG_POSIX_SEMANTICS |
                        VolumeNative.FILE_DISPOSITION_FLAG_IGNORE_READONLY_ATTRIBUTE;
            if (VolumeNative.SetFileInformationByHandle(handle, VolumeNative.FileDispositionInfoEx, &flags, sizeof(uint))) return 0;
            var error = Marshal.GetLastWin32Error();
            if (error is not (ErrorInvalidParameter or ErrorNotSupported or ErrorInvalidFunction)) return error;
        }
        return DeleteClearingReadOnly(path);
    }

    // file systems without the newer flags: clear read-only, then the classic delete
    private static unsafe int DeleteClearingReadOnly(string path)
    {
        using var handle = VolumeNative.CreateFileW(path, VolumeNative.DELETE | VolumeNative.FILE_READ_ATTRIBUTES | VolumeNative.FILE_WRITE_ATTRIBUTES,
            ShareAll, IntPtr.Zero, VolumeNative.OPEN_EXISTING, OpenFlags, IntPtr.Zero);
        if (handle.IsInvalid) return Gone(Marshal.GetLastWin32Error());
        if (VolumeNative.GetFileInformationByHandle(handle, out var info) && (info.FileAttributes & (uint)FileAttributes.ReadOnly) != 0)
        {
            var basic = stackalloc long[5];
            var attributes = info.FileAttributes & ~(uint)FileAttributes.ReadOnly;
            *(uint*)(basic + 4) = attributes == 0 ? (uint)FileAttributes.Normal : attributes;
            if (!VolumeNative.SetFileInformationByHandle(handle, VolumeNative.FileBasicInfo, basic, 40)) return Marshal.GetLastWin32Error();
        }
        byte delete = 1;
        return VolumeNative.SetFileInformationByHandle(handle, VolumeNative.FileDispositionInfo, &delete, 1) ? 0 : Marshal.GetLastWin32Error();
    }

    private static int Gone(int error) => error is ErrorFileNotFound or ErrorPathNotFound ? 0 : error;

    private sealed class Root(int index, string path, bool isFolder, bool isLink, string? volume)
    {
        public readonly int Index = index;
        public readonly string Path = path;
        public readonly bool IsFolder = isFolder;
        public readonly bool IsLink = isLink;
        public readonly string? Volume = volume;
        public readonly List<(string Path, int Error)> Errors = [];
    }

    private sealed class Dir(Root root, Dir? parent, string path)
    {
        public readonly Root Root = root;
        public readonly Dir? Parent = parent;
        public readonly string Path = path;
        public int Pending = 1;
        public volatile bool Failed;
    }

    private sealed class Walk(List<Root> roots, FileOpLog? log, long expected, DeletePace pace, bool notify = true)
    {
        private readonly BlockingCollection<Action> _jobs = new();
        private readonly bool _each = notify && roots.Count < EachNoticeLimit;
        private int _outstanding;
        private long _deleted;
        private int _rootsDone;

        public void Run()
        {
            if (pace.InTurn) Post(InTurn);
            else foreach (var root in roots) Post(() => Start(root));
            var threads = Enumerable.Range(0, pace.Threads).Select(_ => new Thread(Work) { IsBackground = true, Name = "FastDelete" }).ToList();
            foreach (var thread in threads) thread.Start();
            foreach (var thread in threads) thread.Join();
        }

        private void Post(Action job)
        {
            Interlocked.Increment(ref _outstanding);
            _jobs.Add(job);
        }

        private void Work()
        {
            // low I/O and CPU priority, like FolderSizeService
            var background = VolumeNative.SetThreadPriority(VolumeNative.GetCurrentThread(), VolumeNative.THREAD_MODE_BACKGROUND_BEGIN);
            try
            {
                foreach (var job in _jobs.GetConsumingEnumerable())
                {
                    // what a failed job left is still there and goes to the shell
                    try { job(); }
                    catch (Exception) { }
                    finally
                    {
                        if (Interlocked.Decrement(ref _outstanding) == 0) _jobs.CompleteAdding();
                    }
                }
            }
            finally
            {
                if (background) VolumeNative.SetThreadPriority(VolumeNative.GetCurrentThread(), VolumeNative.THREAD_MODE_BACKGROUND_END);
            }
        }

        private void Start(Root root, Stack<Dir>? inTurn = null)
        {
            if (root.IsFolder && !root.IsLink)
            {
                Expand(new Dir(root, null, Long(root.Path)), inTurn);
                return;
            }
            Guard(root, root.Path, () =>
            {
                if (DeleteOne(Long(root.Path)) is var error and not 0) Fail(root, root.Path, error);
                else Deleted();
            });
            Finish(root);
        }

        // depth first, so each folder goes as soon as it's empty
        private void InTurn()
        {
            var next = new Stack<Dir>();
            foreach (var root in roots)
            {
                Start(root, next);
                while (next.TryPop(out var dir)) Expand(dir, next);
            }
        }

        // with inTurn the subfolders wait there and this folder is empty when it returns
        private void Expand(Dir dir, Stack<Dir>? inTurn = null)
        {
            Guard(dir.Root, dir.Path, () =>
            {
                List<(string Name, bool IsFolder)> children;
                try { children = Children(dir.Path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Fail(dir, dir.Path, ex is UnauthorizedAccessException ? ErrorAccessDenied : ex is DirectoryNotFoundException ? 0 : ex.HResult & 0xFFFF);
                    return;
                }
                var files = new List<string>();
                foreach (var (name, isFolder) in children)
                {
                    var child = dir.Path + "\\" + name;
                    if (isFolder)
                    {
                        Interlocked.Increment(ref dir.Pending);
                        var sub = new Dir(dir.Root, dir, child);
                        if (inTurn is not null) inTurn.Push(sub);
                        else Post(() => Expand(sub));
                        continue;
                    }
                    files.Add(child);
                    if (inTurn is not null || files.Count < Batch) continue;
                    var chunk = files;
                    files = [];
                    Interlocked.Increment(ref dir.Pending);
                    Post(() =>
                    {
                        Guard(dir.Root, dir.Path, () => DeleteAll(dir, chunk));
                        Release(dir);
                    });
                }
                if (inTurn is null) DeleteAll(dir, files);
                else Share(dir, files);
            });
            Release(dir);
        }

        // the other threads help with a big folder's files only, and the walk waits for them
        private void Share(Dir dir, List<string> files)
        {
            var chunks = (files.Count + Batch - 1) / Batch;
            var helpers = Math.Min(pace.Threads - 1, chunks - 1);
            if (helpers <= 0)
            {
                DeleteAll(dir, files);
                return;
            }
            var taken = -1;
            void Take()
            {
                for (int i; (i = Interlocked.Increment(ref taken)) < chunks;)
                {
                    var chunk = files.GetRange(i * Batch, Math.Min(Batch, files.Count - i * Batch));
                    Guard(dir.Root, dir.Path, () => DeleteAll(dir, chunk));
                }
            }
            using var done = new CountdownEvent(helpers);
            for (var h = 0; h < helpers; h++)
                Post(() =>
                {
                    try { Take(); }
                    finally { done.Signal(); }
                });
            Take();
            done.Wait();
        }

        // links are entries to delete, never folders to walk into
        private static List<(string, bool)> Children(string folder)
        {
            var options = new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = 0, IgnoreInaccessible = false, ReturnSpecialDirectories = false };
            return new FileSystemEnumerable<(string, bool)>(folder,
                (ref FileSystemEntry e) => (e.FileName.ToString(), e.IsDirectory && (e.Attributes & FileAttributes.ReparsePoint) == 0), options).ToList();
        }

        private void DeleteAll(Dir dir, List<string> paths)
        {
            foreach (var path in paths)
            {
                if (DeleteOne(path) is var error and not 0) Fail(dir, path, error);
                else Deleted();
            }
        }

        // a folder goes once everything in it went; nothing above a failure is tried
        private void Release(Dir? dir)
        {
            while (dir is not null && Interlocked.Decrement(ref dir.Pending) == 0)
            {
                if (!dir.Failed)
                {
                    Guard(dir.Root, dir.Path, () =>
                    {
                        if (DeleteOne(dir.Path) is var error and not 0) Fail(dir, dir.Path, error);
                        else Deleted();
                    });
                }
                if (dir.Parent is null)
                {
                    Finish(dir.Root);
                    return;
                }
                if (dir.Failed) dir.Parent.Failed = true;
                dir = dir.Parent;
            }
        }

        private void Guard(Root root, string path, Action work)
        {
            try { work(); }
            catch (Exception ex)
            {
                Fail(root, path, ex.HResult == 0 ? ErrorAccessDenied : ex.HResult & 0xFFFF);
            }
        }

        private void Fail(Dir dir, string path, int error)
        {
            if (error == 0) return;
            dir.Failed = true;
            Fail(dir.Root, path, error);
        }

        private static void Fail(Root root, string path, int error)
        {
            lock (root.Errors) root.Errors.Add((Short(path), error));
        }

        private void Finish(Root root)
        {
            bool ok;
            lock (root.Errors) ok = root.Errors.Count == 0;
            if (ok && _each) ShellNotify.Deleted(root.Path, root.IsFolder);
            Interlocked.Increment(ref _rootsDone);
            if (expected <= 0) Report();
        }

        private void Deleted()
        {
            if (Interlocked.Increment(ref _deleted) % ProgressStep == 0 && expected > 0) Report();
        }

        private void Report() =>
            log?.ReportProgress(expected > 0
                ? Math.Min(0.99, (double)Interlocked.Read(ref _deleted) / expected)
                : (double)Volatile.Read(ref _rootsDone) / roots.Count);
    }
}
