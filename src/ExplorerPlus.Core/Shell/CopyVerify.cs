using System.Diagnostics;
using System.Runtime.InteropServices;
using ExplorerPlus.Interop;
using Microsoft.Win32.SafeHandles;

namespace ExplorerPlus.Core.Shell;

public enum VerifyProblem { Missing, Size, Content, CopyUnreadable, OriginalUnreadable }

public sealed record VerifyFailure(string Source, string Copy, VerifyProblem Problem, string? Detail = null)
{
    public string Name => Path.GetFileName(Copy.TrimEnd('\\'));

    public string? Folder => Path.GetDirectoryName(Copy.TrimEnd('\\'));

    public string Text => Problem switch
    {
        VerifyProblem.Missing => "Missing from the copy",
        VerifyProblem.Size => "Different size",
        VerifyProblem.Content => "Different content",
        VerifyProblem.CopyUnreadable => "Can't read the copy",
        _ => "Can't read the original",
    };
}

// NotChecked: items without a path (a phone) and cloud files that aren't on this PC
public sealed record VerifyResult(int Files, long Bytes, IReadOnlyList<VerifyFailure> Failures, int NotChecked)
{
    public string Summary
    {
        get
        {
            var left = NotChecked == 0 ? "" : NotChecked == 1 ? " 1 item couldn't be checked." : $" {NotChecked:N0} items couldn't be checked.";
            if (Files == 0) return left.Length > 0 ? "Nothing was verified." + left : "There was nothing to verify.";
            var what = $"{(Files == 1 ? "1 file" : $"{Files:N0} files")} ({SizeFormat.FormatWithBytes(Bytes)})";
            return Failures.Count == 0 ? $"Verified {what}: the copy matches.{left}" : $"Checked {what}: {Failures.Count:N0} didn't match.{left}";
        }
    }
}

public static class CopyVerify
{
    // a big chunk keeps a hard disk from seeking between the two files all the time
    private const int Chunk = 8 << 20;
    private const int Alignment = 4096;
    private const FileOptions NoBuffering = (FileOptions)0x20000000;
    private const FileAttributes NotLocal = FileAttributes.Offline | (FileAttributes)(FileAttr.RECALL_ON_OPEN | FileAttr.RECALL_ON_DATA_ACCESS);

    private readonly record struct Pair(string Source, string Copy, long Size);

    // compares what the log says was copied, byte by byte; the copy is read from the disk, not the file cache
    // the first such read waits for Windows to write the copy out, so a cancel doesn't wait for the thread
    public static Task<VerifyResult> RunAsync(FileOpLog log, IProgress<CopyProgress>? progress, CancellationToken cancel) =>
        Task.Factory.StartNew(() => Run(log, progress, cancel), cancel, TaskCreationOptions.LongRunning, TaskScheduler.Default).WaitAsync(cancel);

    internal static VerifyResult Run(FileOpLog log, IProgress<CopyProgress>? progress, CancellationToken cancel)
    {
        var pairs = new List<Pair>();
        var failures = new List<VerifyFailure>();
        var notChecked = 0;
        foreach (var entry in log.Entries.Where(e => e.Kind == FileOpKind.Copy))
        {
            cancel.ThrowIfCancellationRequested();
            if (entry.Source is null || entry.Result is null) notChecked++;
            else Collect(Raw(entry.Source), Raw(entry.Result), entry.WholeTree, pairs, failures, ref notChecked, cancel);
        }

        var total = pairs.Sum(p => p.Size);
        long bytes = 0;
        var files = 0;
        var clock = Stopwatch.StartNew();
        void Report(bool always = false)
        {
            if (!always && clock.ElapsedMilliseconds < 100) return;
            clock.Restart();
            var now = new CopyProgress(Math.Min(bytes, total), total, files, pairs.Count);
            progress?.Report(now);
            log.ReportProgress(now.Fraction);
        }

        Report(true);
        using var buffers = new Buffers(Chunk);
        foreach (var pair in pairs)
        {
            cancel.ThrowIfCancellationRequested();
            var before = bytes;
            var failure = Compare(pair, buffers, n =>
            {
                bytes += n;
                Report();
            }, cancel);
            if (failure is not null) failures.Add(failure);
            bytes = before + pair.Size;
            files++;
            Report();
        }
        Report(true);
        return new VerifyResult(files, total, failures, notChecked);
    }

    private static void Collect(string source, string copy, bool wholeTree, List<Pair> pairs, List<VerifyFailure> failures, ref int notChecked,
        CancellationToken cancel)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(source); }
        catch (Exception ex) when (IsReadError(ex))
        {
            failures.Add(Failure(source, copy, VerifyProblem.OriginalUnreadable, ex));
            return;
        }
        if (!attributes.HasFlag(FileAttributes.Directory))
        {
            if ((attributes & NotLocal) != 0) notChecked++;
            else pairs.Add(new Pair(source, copy, SizeOf(source)));
            return;
        }
        if (!Directory.Exists(copy)) failures.Add(Failure(source, copy, VerifyProblem.Missing));
        if (!wholeTree) return;

        var folders = new Stack<(string Source, string Copy)>([(source, copy)]);
        while (folders.TryPop(out var folder))
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                foreach (var item in new DirectoryInfo(folder.Source).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
                {
                    var to = Path.Join(folder.Copy, item.Name);
                    if (item is FileInfo file)
                    {
                        if ((file.Attributes & NotLocal) != 0) notChecked++;
                        else pairs.Add(new Pair(file.FullName, to, file.Length));
                        continue;
                    }
                    if (!Directory.Exists(to)) failures.Add(Failure(item.FullName, to, VerifyProblem.Missing));
                    if (!item.Attributes.HasFlag(FileAttributes.ReparsePoint) || item.LinkTarget is null) folders.Push((item.FullName, to));
                }
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                failures.Add(Failure(folder.Source, folder.Copy, VerifyProblem.OriginalUnreadable, ex));
            }
        }
    }

    private static VerifyFailure? Compare(Pair pair, Buffers buffers, Action<int> read, CancellationToken cancel)
    {
        var problem = VerifyProblem.OriginalUnreadable;
        try
        {
            using var source = Open(pair.Source, FileOptions.SequentialScan);
            var length = RandomAccess.GetLength(source);
            problem = VerifyProblem.CopyUnreadable;
            using var copy = OpenCopy(pair.Copy);
            if (RandomAccess.GetLength(copy) != length) return Failure(pair.Source, pair.Copy, VerifyProblem.Size);
            for (long offset = 0; offset < length; offset += Chunk)
            {
                cancel.ThrowIfCancellationRequested();
                var wanted = (int)Math.Min(Chunk, length - offset);
                problem = VerifyProblem.OriginalUnreadable;
                var a = Fill(source, buffers.Source, offset, wanted);
                problem = VerifyProblem.CopyUnreadable;
                var b = Fill(copy, buffers.Copy, offset, wanted);
                if (a != wanted || b != wanted) return Failure(pair.Source, pair.Copy, VerifyProblem.Size);
                if (!buffers.Source[..wanted].SequenceEqual(buffers.Copy[..wanted])) return Failure(pair.Source, pair.Copy, VerifyProblem.Content);
                read(wanted);
            }
            return null;
        }
        catch (Exception ex) when (IsReadError(ex))
        {
            var missing = problem == VerifyProblem.CopyUnreadable && ex is FileNotFoundException or DirectoryNotFoundException && !Path.Exists(pair.Copy);
            return Failure(pair.Source, pair.Copy, missing ? VerifyProblem.Missing : problem, missing ? null : ex);
        }
    }

    internal static bool IsSame(SafeFileHandle source, SafeFileHandle copy, Buffers buffers, Action<int> read, CancellationToken cancel)
    {
        var length = RandomAccess.GetLength(source);
        if (RandomAccess.GetLength(copy) != length) return false;
        for (long offset = 0; offset < length; offset += buffers.Chunk)
        {
            cancel.ThrowIfCancellationRequested();
            var wanted = (int)Math.Min(buffers.Chunk, length - offset);
            if (Fill(source, buffers.Source, offset, wanted) != wanted || Fill(copy, buffers.Copy, offset, wanted) != wanted ||
                !buffers.Source[..wanted].SequenceEqual(buffers.Copy[..wanted])) return false;
            read(wanted);
        }
        return true;
    }

    // an unbuffered read needs an aligned offset, so a short read mid-file ends it
    private static int Fill(SafeFileHandle handle, Span<byte> buffer, long offset, int wanted)
    {
        buffer = buffer[..((wanted + Alignment - 1) / Alignment * Alignment)];
        var done = 0;
        while (done < wanted)
        {
            var n = RandomAccess.Read(handle, buffer[done..], offset + done);
            done += n;
            if (n == 0 || done % Alignment != 0) break;
        }
        return Math.Min(done, wanted);
    }

    private static SafeFileHandle Open(string path, FileOptions options) =>
        File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, options);

    internal static SafeFileHandle OpenCopy(string path)
    {
        try { return Open(path, NoBuffering); }
        // some network file systems refuse unbuffered reads
        catch (IOException ex) when (ex is not (FileNotFoundException or DirectoryNotFoundException)) { return Open(path, FileOptions.SequentialScan); }
    }

    private static long SizeOf(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception ex) when (IsReadError(ex)) { return 0; }
    }

    private static bool IsReadError(Exception ex) => ex is IOException or UnauthorizedAccessException;

    private static VerifyFailure Failure(string source, string copy, VerifyProblem problem, Exception? error = null) =>
        new(Plain(source), Plain(copy), problem, error is null ? null : Plain(error.Message));

    // names ending in a dot or a space need the raw form
    private static string Raw(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    private static string Plain(string text) => text.Replace(@"\\?\UNC\", @"\\").Replace(@"\\?\", "");

    internal sealed unsafe class Buffers(int chunk) : IDisposable
    {
        private readonly byte* _memory = (byte*)NativeMemory.AlignedAlloc(2 * (nuint)chunk, Alignment);

        public int Chunk => chunk;

        public Span<byte> Source => new(_memory, chunk);

        public Span<byte> Copy => new(_memory + chunk, chunk);

        public void Dispose() => NativeMemory.AlignedFree(_memory);
    }
}
