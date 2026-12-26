using System.Runtime.InteropServices;
using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Shell;

// Changed: the copy didn't match its original, which stayed where it was and doesn't go to the shell either
internal sealed record DriveMoveResult(IReadOnlyList<int> ForShell, bool Cancelled, int Changed);

internal static partial class FastCopy
{
    private const int CheckChunk = 1 << 20;
    // reading a copy back waits until it is on the disk, so with bigger files the shell is faster (I80)
    private const long WorthwhileAverage = 1 << 20;

    // for items on another drive than the destination: copies, compares, then deletes the originals whose copy matched
    // after it, every file is in one place only: moved, or still at the source with its copy removed
    public static DriveMoveResult Move(IReadOnlyList<string> sources, string destination, FileOpLog? log, IProgress<CopyProgress>? progress = null,
        CancellationToken cancel = default, Func<string, bool?>? isSsd = null)
    {
        var (plan, shell) = Plan(sources, destination, isSsd ?? DriveService.IsSsd);
        var volumes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var target = plan.Count > 0 ? FastMove.VolumeOf(Normal(destination), volumes) : null;
        foreach (var item in plan.Where(i => !Movable(i, target, volumes)).ToList())
        {
            plan.Remove(item);
            shell.Add(item.Index);
        }
        if (plan.Sum(i => i.Files.Sum(j => j.Size)) > WorthwhileAverage * plan.Sum(i => i.Files.Count))
        {
            shell.AddRange(plan.Select(i => i.Index));
            plan.Clear();
        }
        shell.Sort();
        if (cancel.IsCancellationRequested) return new DriveMoveResult([], true, 0);
        if (plan.Count == 0) return new DriveMoveResult(shell, false, 0);

        var changed = 0;
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool cancelled;
        using (var copier = new Copier(plan, Path.GetFullPath(destination), progress, log, shell.Count == 0, move: true))
        {
            copier.Run(cancel);
            cancelled = copier.Cancelled;
            if (cancelled)
            {
                foreach (var item in plan) RemoveCopies(item, copier.Each);
            }
            else
            {
                foreach (var item in plan.Where(i => !i.Done))
                {
                    RemoveCopies(item, copier.Each);
                    shell.Add(item.Index);
                }
                var ready = plan.Where(i => i.Done).ToList();
                cancelled = Settle(ready, progress, log, cancel);
                foreach (var item in ready)
                {
                    var gone = !cancelled && item.Files.All(j => j.Moved) && RemoveFolders(item);
                    if (gone) log?.RecordMove(item.Source, item.Target);
                    else
                    {
                        foreach (var job in item.Files.Where(j => j.Moved)) log?.RecordMove(job.Source, job.Target);
                        RemoveCopies(item, copier.Each);
                        var bad = item.Files.Where(j => j.Changed).ToList();
                        foreach (var job in bad) log?.RecordFailure(FileOpKind.Move, job.Source, FileOpLog.ChangedWhileMoving);
                        changed += bad.Count;
                        if (bad.Count == 0 && !cancelled) shell.Add(item.Index);
                    }
                    if (gone && copier.Each) ShellNotify.Deleted(item.Source, item.IsFolder);
                    else folders.Add(item.IsFolder && !gone ? item.Source : Path.GetDirectoryName(item.Source)!);
                }
            }
            if (!copier.Each) folders.Add(copier.Destination);
            foreach (var folder in folders) ShellNotify.UpdateDir(folder);
            progress?.Report(new CopyProgress(0, 0, 0, 0, true, !cancelled && shell.Count == 0) { Stage = CopyStage.Checking });
        }
        shell.Sort();
        if (!cancelled && shell.Count == 0) log?.ReportProgress(1);
        return new DriveMoveResult(cancelled ? [] : shell, cancelled, changed);
    }

    // inside one volume a move is a rename; Windows' own folders (Documents, Downloads) are read-only or system and
    // moving them also changes where Windows looks for them, which only the shell does
    private static bool Movable(Item item, string? target, Dictionary<string, string?> volumes) =>
        target is not null && FastMove.VolumeOf(Path.GetDirectoryName(item.Source)!, volumes) is { } own &&
        !own.Equals(target, StringComparison.OrdinalIgnoreCase) &&
        !item.Folders.Any(f => (f.Attributes & (FileAttributes.ReadOnly | FileAttributes.System)) != 0);

    // true when cancelled
    private static bool Settle(List<Item> items, IProgress<CopyProgress>? progress, FileOpLog? log, CancellationToken cancel)
    {
        var jobs = items.SelectMany(i => i.Files).ToList();
        if (jobs.Count == 0) return cancel.IsCancellationRequested;
        long total = jobs.Sum(j => j.Size), bytes = 0;
        int files = 0, next = 0;
        void Report()
        {
            var now = new CopyProgress(Interlocked.Read(ref bytes), total, Volatile.Read(ref files), jobs.Count) { Stage = CopyStage.Checking };
            progress?.Report(now);
            log?.ReportProgress(now.Fraction);
        }

        Report();
        using var ticked = new ManualResetEvent(false);
        var timer = new Timer(_ => Report(), null, 100, 100);
        var threads = Enumerable.Range(0, Math.Min(Threads, jobs.Count)).Select(_ => new Thread(() =>
        {
            using var buffers = new CopyVerify.Buffers(CheckChunk);
            while (!cancel.IsCancellationRequested && Interlocked.Increment(ref next) - 1 is var index && index < jobs.Count)
            {
                try { SettleOne(jobs[index], buffers, n => Interlocked.Add(ref bytes, n), cancel); }
                // stays at the source
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException) { }
                Interlocked.Increment(ref files);
            }
        }) { IsBackground = true, Name = "FastMove" }).ToList();
        foreach (var thread in threads) thread.Start();
        foreach (var thread in threads) thread.Join();
        timer.Dispose(ticked);
        ticked.WaitOne();
        Report();
        return cancel.IsCancellationRequested && jobs.Any(j => !j.Moved);
    }

    // one handle from the first byte compared to the delete, and nobody else can write or replace the file meanwhile
    private static unsafe void SettleOne(Job job, CopyVerify.Buffers buffers, Action<int> read, CancellationToken cancel)
    {
        const uint flags = VolumeNative.FILE_FLAG_OPEN_REPARSE_POINT | (uint)FileOptions.SequentialScan;
        using var source = VolumeNative.CreateFileW(Long(job.Source), VolumeNative.GENERIC_READ | VolumeNative.DELETE, VolumeNative.FILE_SHARE_READ,
            IntPtr.Zero, VolumeNative.OPEN_EXISTING, flags, IntPtr.Zero);
        if (source.IsInvalid) return;
        using (var copy = CopyVerify.OpenCopy(Long(job.Target)))
            if (!CopyVerify.IsSame(source, copy, buffers, read, cancel))
            {
                job.Changed = true;
                return;
            }
        cancel.ThrowIfCancellationRequested();
        var delete = VolumeNative.FILE_DISPOSITION_FLAG_DELETE | VolumeNative.FILE_DISPOSITION_FLAG_POSIX_SEMANTICS |
                     VolumeNative.FILE_DISPOSITION_FLAG_IGNORE_READONLY_ATTRIBUTE;
        job.Moved = VolumeNative.SetFileInformationByHandle(source, VolumeNative.FileDispositionInfoEx, &delete, sizeof(uint));
    }

    // only empty folders go, so a file that appeared meanwhile stays
    private static bool RemoveFolders(Item item)
    {
        for (var i = item.Folders.Count - 1; i >= 0; i--)
            if (FastDelete.DeleteOne(Long(item.Folders[i].Source)) != 0) return false;
        return true;
    }

    // what wasn't moved is still at the source; a copy someone changed since is left alone
    private static void RemoveCopies(Item item, bool notify)
    {
        if (item.IsFolder && !item.Made) return;
        foreach (var job in item.Files.Where(j => !j.Moved && j.Written is not null))
            if (WrittenOf(job.Target) == job.Written) FastDelete.DeleteOne(Long(job.Target));
        for (var i = item.Folders.Count - 1; i >= 0; i--) FastDelete.DeleteOne(Long(item.Folders[i].Target));
        if (notify && !Path.Exists(item.Target)) ShellNotify.Deleted(item.Target, item.IsFolder);
    }

    // a move keeps the created date, as with the shell
    private static void KeepCreated(string source, string target, bool isFolder)
    {
        try
        {
            var created = File.GetCreationTimeUtc(Long(source));
            if (isFolder) Directory.SetCreationTimeUtc(Long(target), created);
            else File.SetCreationTimeUtc(Long(target), created);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static (DateTime, long)? WrittenOf(string path)
    {
        try { return new FileInfo(Long(path)) is { Exists: true } file ? (file.LastWriteTimeUtc, file.Length) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
