using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Shell;

// Finished is the last report of the fast path, which may hand the rest to the shell after it; All means nothing is left for the shell
public sealed record CopyProgress(long Bytes, long TotalBytes, int Files, int TotalFiles, bool Finished = false, bool All = false)
{
    public CopyStage Stage { get; init; }

    // a move is half copying and half checking
    public double Fraction => Stage switch
    {
        CopyStage.Moving => Done / 2,
        CopyStage.Checking => 0.5 + Done / 2,
        _ => Done,
    };

    private double Done => TotalBytes > 0 ? Math.Min(1, (double)Bytes / TotalBytes) : TotalFiles > 0 ? (double)Files / TotalFiles : 1;
}

public enum CopyStage { Copying, Moving, Checking }

internal sealed record FastCopyResult(IReadOnlyList<int> Copied, IReadOnlyList<int> ForShell, bool Cancelled);

internal static partial class FastCopy
{
    private static readonly int Threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
    private const int EachNoticeLimit = 10;
    private const int ErrorFileExists = 80, ErrorAlreadyExists = 183;
    private const FileAttributes FolderAttributes = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.NotContentIndexed;

    // what isn't copied goes to the shell; a cancel keeps what was done and hands nothing on
    public static FastCopyResult Run(IReadOnlyList<string> sources, string destination, FileOpLog? log, IProgress<CopyProgress>? progress = null,
        CancellationToken cancel = default, Func<string, bool?>? isSsd = null)
    {
        var (plan, shell) = Plan(sources, destination, isSsd ?? DriveService.IsSsd);
        if (plan.Count == 0) return new FastCopyResult([], shell, false);
        if (cancel.IsCancellationRequested) return new FastCopyResult([], [], true);

        using var copier = new Copier(plan, Path.GetFullPath(destination), progress, log, shell.Count == 0);
        copier.Run(cancel);

        var copied = new List<int>();
        foreach (var item in plan)
        {
            if (item.Done || copier.Cancelled && item.Made && Directory.Exists(item.Target))
            {
                copied.Add(item.Index);
                log?.RecordCopy(item.Source, item.Target);
                // a cancelled folder keeps the files done so far, so it's undoable too
                if (!item.Done && copier.Each) ShellNotify.Created(item.Target, item.IsFolder);
            }
            else if (!copier.Cancelled)
            {
                if (item.Made) RemoveTree(item.Target);
                shell.Add(item.Index);
            }
        }
        if (!copier.Each && copied.Count > 0) ShellNotify.UpdateDir(copier.Destination);
        if (!copier.Cancelled && shell.Count == 0) log?.ReportProgress(1);
        shell.Sort();
        return new FastCopyResult(copied, copier.Cancelled ? [] : shell, copier.Cancelled);
    }

    private static (List<Item> Plan, List<int> Shell) Plan(IReadOnlyList<string> sources, string destination, Func<string, bool?> isSsd)
    {
        var everything = Enumerable.Range(0, sources.Count).ToList();
        var plan = new List<Item>();
        var shell = new List<int>();
        var disks = new Disks(new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase), isSsd);
        try
        {
            var folder = Normal(destination);
            if (!Directory.Exists(folder) || !Qualifies(folder, disks)) return ([], everything);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < sources.Count; index++)
            {
                var source = Normal(sources[index]);
                var name = Path.GetFileName(source);
                var parent = Path.GetDirectoryName(source);
                if (!names.Add(name)) return ([], everything);
                var target = Path.Combine(folder, name);
                if (name.Length == 0 || parent is null || Path.Exists(target) || !Qualifies(parent, disks) ||
                    folder.Equals(source, StringComparison.OrdinalIgnoreCase) || folder.StartsWith(source + "\\", StringComparison.OrdinalIgnoreCase) ||
                    TryWalk(index, source, target) is not { } item)
                    shell.Add(index);
                else
                    plan.Add(item);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return ([], everything);
        }
        return (plan, shell);
    }

    // a fixed NTFS or ReFS drive with a letter, on an SSD, reached without passing a link
    private static bool Qualifies(string folder, Disks disks)
    {
        if (disks.Folders.TryGetValue(folder, out var known)) return known;
        var root = new char[260];
        var fs = new char[32];
        var ok = Kernel32.GetVolumePathNameW(folder, root, (uint)root.Length) && new string(root).TrimEnd('\0') is { Length: 3 } mount &&
                 Kernel32.GetDriveTypeW(mount) == VolumeNative.DRIVE_FIXED &&
                 VolumeNative.GetVolumeInformationW(mount, null, 0, out _, out _, out _, fs, fs.Length) &&
                 new string(fs).TrimEnd('\0') is "NTFS" or "ReFS" &&
                 !BehindLink(folder, mount) && (disks.Ssd.TryGetValue(mount, out var ssd) ? ssd : disks.Ssd[mount] = disks.IsSsd(mount) == true);
        return disks.Folders[folder] = ok;
    }

    private sealed record Disks(Dictionary<string, bool> Folders, Dictionary<string, bool> Ssd, Func<string, bool?> IsSsd);

    private static bool BehindLink(string folder, string root)
    {
        for (var dir = folder; dir is not null && dir.Length > root.Length; dir = Path.GetDirectoryName(dir))
            if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) return true;
        return false;
    }

    private static Item? TryWalk(int index, string source, string target)
    {
        try { return Walk(index, source, target); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    // null when the item has a link or a cloud file anywhere inside
    private static Item? Walk(int index, string source, string target)
    {
        var attributes = File.GetAttributes(source);
        if ((attributes & (FileAttributes.ReparsePoint | FastRecycle.Cloud)) != 0) return null;
        var isFolder = attributes.HasFlag(FileAttributes.Directory);
        var item = new Item(index, source, target, isFolder);
        if (!isFolder)
        {
            item.Files.Add(new Job(item, source, target, new FileInfo(source).Length));
            item.Pending = 1;
            return item;
        }

        item.Folders.Add(new Folder(source, target, attributes));
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false };
        var entries = new FileSystemEnumerable<Entry>(source, (ref FileSystemEntry e) => new Entry(e.ToFullPath(), e.Attributes, e.Length), options)
        {
            ShouldRecursePredicate = (ref FileSystemEntry e) => (e.Attributes & FileAttributes.ReparsePoint) == 0,
        };
        foreach (var entry in entries)
        {
            if ((entry.Attributes & (FileAttributes.ReparsePoint | FastRecycle.Cloud)) != 0) return null;
            var to = Path.Join(target, Path.GetRelativePath(source, entry.Path));
            if (entry.Attributes.HasFlag(FileAttributes.Directory))
                item.Folders.Add(new Folder(entry.Path, to, entry.Attributes));
            else
                item.Files.Add(new Job(item, entry.Path, to, entry.Length));
        }
        item.Pending = item.Files.Count;
        return item;
    }

    // removes a folder this copy made, with no links in it
    private static void RemoveTree(string path)
    {
        try
        {
            var entries = new FileSystemEnumerable<(string Path, bool IsFolder)>(path,
                (ref FileSystemEntry e) => (e.ToFullPath(), e.IsDirectory && (e.Attributes & FileAttributes.ReparsePoint) == 0),
                new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
            {
                ShouldRecursePredicate = (ref FileSystemEntry e) => (e.Attributes & FileAttributes.ReparsePoint) == 0,
            }.ToList();
            foreach (var (file, _) in entries.Where(e => !e.IsFolder)) FastDelete.DeleteOne(Long(file));
            foreach (var (folder, _) in entries.Where(e => e.IsFolder).OrderByDescending(e => e.Path.Length)) FastDelete.DeleteOne(Long(folder));
            FastDelete.DeleteOne(Long(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string Normal(string path)
    {
        var full = Path.GetFullPath(path);
        return full.Length > 3 ? full.TrimEnd('\\') : full;
    }

    private static string Long(string path) => @"\\?\" + path;

    private sealed unsafe class Copier : IDisposable
    {
        private readonly List<Item> _plan;
        private readonly List<Job> _jobs;
        private readonly IProgress<CopyProgress>? _progress;
        private readonly FileOpLog? _log;
        private readonly long _totalBytes;
        private readonly bool _all, _move;
        private readonly int* _stop = (int*)NativeMemory.AllocZeroed(sizeof(int));
        private long _bytes;
        private int _files;
        private int _next;
        private volatile bool _cancelled, _failed;

        public Copier(List<Item> plan, string destination, IProgress<CopyProgress>? progress, FileOpLog? log, bool all, bool move = false)
        {
            _move = move;
            _all = all;
            _plan = plan;
            _jobs = plan.SelectMany(i => i.Files).ToList();
            _totalBytes = _jobs.Sum(j => j.Size);
            _progress = progress;
            _log = log;
            Destination = destination.Length > 3 ? destination.TrimEnd('\\') : destination;
            Each = plan.Count < EachNoticeLimit;
        }

        public string Destination { get; }

        public bool Each { get; }

        public bool Cancelled => _cancelled;

        public void Run(CancellationToken cancel)
        {
            using var registration = cancel.Register(() =>
            {
                _cancelled = true;
                Volatile.Write(ref *_stop, 1);
            });
            if (!MakeFolders()) Stop();
            using var ticked = new ManualResetEvent(false);
            var timer = new Timer(_ => Report(), null, 100, 100);
            var threads = Enumerable.Range(0, Math.Min(Threads, Math.Max(1, _jobs.Count)))
                .Select(_ => new Thread(Work) { IsBackground = true, Name = "FastCopy" }).ToList();
            foreach (var thread in threads) thread.Start();
            foreach (var thread in threads) thread.Join();
            timer.Dispose(ticked);
            ticked.WaitOne();
            Report(true);
        }

        private void Stop()
        {
            _failed = true;
            Volatile.Write(ref *_stop, 1);
        }

        private bool Halted => _cancelled || _failed;

        private void Report(bool finished = false)
        {
            var now = new CopyProgress(Interlocked.Read(ref _bytes), _totalBytes, Volatile.Read(ref _files), _jobs.Count, finished && !_move, finished && !_move && _all && !Halted)
                { Stage = _move ? CopyStage.Moving : CopyStage.Copying };
            _progress?.Report(now);
            _log?.ReportProgress(now.Fraction);
        }

        private bool MakeFolders()
        {
            foreach (var item in _plan)
            {
                if (Halted) return true;
                try
                {
                    // the top folder must be new, so a failure later removes only what this copy made
                    if (item.IsFolder)
                    {
                        if (!Kernel32.CreateDirectoryW(Long(item.Target), IntPtr.Zero)) return false;
                        item.Made = true;
                    }
                    foreach (var folder in item.Folders.Skip(1)) Directory.CreateDirectory(folder.Target);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
                if (item.Files.Count == 0) Finish(item);
            }
            return true;
        }

        private void Work()
        {
            var state = new Counter(this);
            var context = GCHandle.Alloc(state);
            try
            {
                var parameters = new COPYFILE2_EXTENDED_PARAMETERS
                {
                    dwSize = (uint)sizeof(COPYFILE2_EXTENDED_PARAMETERS),
                    dwCopyFlags = Kernel32.COPY_FILE_FAIL_IF_EXISTS,
                    pfCancel = _stop,
                    pProgressRoutine = (IntPtr)(delegate* unmanaged[Stdcall]<byte*, IntPtr, int>)&OnProgress,
                    pvCallbackContext = GCHandle.ToIntPtr(context),
                };
                while (!Halted)
                {
                    var index = Interlocked.Increment(ref _next) - 1;
                    if (index >= _jobs.Count) break;
                    var job = _jobs[index];
                    if (job.Item.Failed) continue;
                    state.Seen = 0;
                    var hr = Kernel32.CopyFile2(Long(job.Source), Long(job.Target), &parameters);
                    if (hr >= 0)
                    {
                        if (_move)
                        {
                            KeepCreated(job.Source, job.Target, false);
                            job.Written = WrittenOf(job.Target);
                        }
                        if (job.Size > state.Seen) Interlocked.Add(ref _bytes, job.Size - state.Seen);
                        Interlocked.Increment(ref _files);
                        if (Interlocked.Decrement(ref job.Item.Pending) == 0) Finish(job.Item);
                        continue;
                    }
                    // a name taken meanwhile isn't ours to remove
                    if ((hr & 0xFFFF) is not (ErrorFileExists or ErrorAlreadyExists) && File.Exists(job.Target)) FastDelete.DeleteOne(Long(job.Target));
                    job.Item.Failed = true;
                    if (!_cancelled) Stop();
                }
            }
            finally { context.Free(); }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int OnProgress(byte* message, IntPtr context)
        {
            if (*(int*)message == Kernel32.COPYFILE2_CALLBACK_CHUNK_FINISHED && GCHandle.FromIntPtr(context).Target is Counter counter)
            {
                var total = *(long*)(message + Kernel32.COPYFILE2_TOTAL_BYTES_OFFSET);
                Interlocked.Add(ref counter.Owner._bytes, total - counter.Seen);
                counter.Seen = total;
            }
            return Kernel32.COPYFILE2_PROGRESS_CONTINUE;
        }

        // folders get their attributes once everything inside is written; their dates are new, as with the shell
        private void Finish(Item item)
        {
            for (var i = item.Folders.Count - 1; i >= 0; i--)
            {
                var folder = item.Folders[i];
                if (_move) KeepCreated(folder.Source, folder.Target, true);
                if ((folder.Attributes & FolderAttributes) == 0) continue;
                try { File.SetAttributes(folder.Target, FileAttributes.Directory | (folder.Attributes & FolderAttributes)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            item.Done = true;
            if (Each) ShellNotify.Created(item.Target, item.IsFolder);
        }

        public void Dispose() => NativeMemory.Free(_stop);

        private sealed class Counter(Copier owner)
        {
            public readonly Copier Owner = owner;
            public long Seen;
        }
    }

    private sealed class Item(int index, string source, string target, bool isFolder)
    {
        public readonly int Index = index;
        public readonly string Source = source;
        public readonly string Target = target;
        public readonly bool IsFolder = isFolder;
        public readonly List<Folder> Folders = [];
        public readonly List<Job> Files = [];
        public int Pending;
        public volatile bool Made, Done, Failed;
    }

    private sealed record Job(Item Item, string Source, string Target, long Size)
    {
        // date and size of the copy as we made it, for a move
        public (DateTime, long)? Written;
        public bool Moved, Changed;
    }

    private sealed record Folder(string Source, string Target, FileAttributes Attributes);

    private readonly record struct Entry(string Path, FileAttributes Attributes, long Length);
}
