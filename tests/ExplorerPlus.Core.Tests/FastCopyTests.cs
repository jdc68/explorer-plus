using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using ExplorerPlus.App.Services;
using ExplorerPlus.Core.Shell;
using ExplorerPlus.Core.Threading;
using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Tests;

// every path here is inside fresh temp folders; the disk facts are injected, so no real SSD is needed
public class FastCopyTests : IDisposable
{
    private static readonly Regex BinEntry = new(@"^[A-Z]:\\\$Recycle\.Bin\\S-[0-9-]+\\\$R[A-Z0-9]{6}", RegexOptions.IgnoreCase);
    private static readonly Func<string, bool?> Ssd = _ => true;

    private readonly string _root = Directory.CreateTempSubdirectory("epp-fastcopy-").FullName;
    private readonly string _outside = Directory.CreateTempSubdirectory("epp-fastcopy-target-").FullName;
    private readonly List<string> _bin = [];

    public void Dispose()
    {
        foreach (var entry in _bin.Where(e => BinEntry.IsMatch(e)))
            try
            {
                if (Directory.Exists(entry))
                {
                    // the copied tree has a read-only file, which Directory.Delete refuses
                    ClearReadOnly(entry);
                    Directory.Delete(entry, true);
                }
                else File.Delete(entry);
                File.Delete(Path.Combine(Path.GetDirectoryName(entry)!, "$I" + Path.GetFileName(entry)[2..]));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        foreach (var folder in new[] { _root, _outside })
            for (var attempt = 0; attempt < 20 && Directory.Exists(folder); attempt++)
                try
                {
                    ClearReadOnly(folder);
                    Directory.Delete(folder, true);
                }
                // a folder that just held a junction can be busy for a moment
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(100); }
    }

    private static void ClearReadOnly(string folder)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var path in Directory.EnumerateFileSystemEntries(folder, "*", options))
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
    }

    private static Task<Pidl> ParseAsync(string path) => StaWorkerPool.General.Run(() => ShellNative.Parse(path));

    private string Folder(params string[] parts) => Directory.CreateDirectory(Path.Combine([_root, .. parts])).FullName;

    private static string File1(string folder, string name, int length = 5, int seed = 1)
    {
        var path = Path.Combine(folder, name);
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void Junction(string link, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        p.WaitForExit();
        Assert.NotNull(new DirectoryInfo(link).LinkTarget);
    }

    private static void AssertSameTree(string source, string copy)
    {
        var from = Directory.EnumerateFileSystemEntries(source, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(source, p)).Order().ToList();
        var to = Directory.EnumerateFileSystemEntries(copy, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(copy, p)).Order().ToList();
        Assert.Equal(from, to);
        foreach (var relative in from)
        {
            var a = Path.Combine(source, relative);
            var b = Path.Combine(copy, relative);
            // a new file is marked for backup, as with any copy
            Assert.Equal(File.GetAttributes(a) & ~FileAttributes.Archive, File.GetAttributes(b) & ~FileAttributes.Archive);
            // folders get new dates, as in a shell copy
            if (Directory.Exists(a)) continue;
            Assert.Equal(File.GetLastWriteTimeUtc(a), File.GetLastWriteTimeUtc(b));
            Assert.Equal(new FileInfo(a).Length, new FileInfo(b).Length);
            Assert.True(File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b)), relative);
        }
    }

    private string Tree(string name, int folders = 6, int filesEach = 40)
    {
        var top = Folder(name);
        var rnd = new Random(5);
        for (var f = 0; f < folders; f++)
        {
            var dir = Folder(name, $"d{f}", $"deeper{f % 2}");
            for (var i = 0; i < filesEach; i++) File1(dir, $"f{i}.bin", rnd.Next(0, 70_000), f * 1000 + i);
        }
        Folder(name, "empty");
        var hidden = Folder(name, "hidden");
        File1(hidden, "secret.txt", 10);
        File.SetAttributes(hidden, FileAttributes.Directory | FileAttributes.Hidden);
        File.SetAttributes(File1(top, "readonly.txt", 100), FileAttributes.ReadOnly);
        File.SetAttributes(File1(top, "system.dat", 100), FileAttributes.Hidden | FileAttributes.System);
        var old = new DateTime(2019, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(top, "d0", "deeper0", "f1.bin"), old);
        File.SetCreationTimeUtc(Path.Combine(top, "d0", "deeper0", "f1.bin"), old);
        return top;
    }

    private sealed class Sync<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    [Fact]
    public void A_tree_is_copied_with_the_same_content_sizes_attributes_and_dates()
    {
        var tree = Tree("Project");
        var loose = File1(_root, "loose.bin", 300_000);
        var dest = Folder("dest");
        var log = new FileOpLog();
        var reports = new List<CopyProgress>();

        var result = FastCopy.Run([tree, loose], dest, log, new Sync<CopyProgress>(p => { lock (reports) reports.Add(p); }), isSsd: Ssd);

        Assert.Equal([0, 1], result.Copied);
        Assert.Empty(result.ForShell);
        Assert.False(result.Cancelled);
        AssertSameTree(tree, Path.Combine(dest, "Project"));
        Assert.Equal(File.ReadAllBytes(loose), File.ReadAllBytes(Path.Combine(dest, "loose.bin")));
        Assert.True(Directory.Exists(Path.Combine(dest, "Project", "empty")));
        Assert.Equal([Path.Combine(dest, "Project"), Path.Combine(dest, "loose.bin")], log.TopLevel(FileOpKind.Copy).Select(e => e.Result));
        var last = reports[^1];
        Assert.True(last.Finished);
        Assert.Equal(last.TotalFiles, last.Files);
        Assert.Equal(last.TotalBytes, last.Bytes);
        Assert.Equal(6 * 40 + 4, last.TotalFiles);
    }

    [Fact]
    public void A_name_clash_goes_to_the_shell_and_the_rest_is_copied()
    {
        var from = Folder("from");
        var dest = Folder("dest");
        var a = File1(from, "a.txt", 10, 1);
        var b = File1(from, "b.txt", 10, 2);
        var old = File1(dest, "b.txt", 3, 3);
        var before = File.ReadAllBytes(old);

        var result = FastCopy.Run([a, b], dest, new FileOpLog(), isSsd: Ssd);

        Assert.Equal([0], result.Copied);
        Assert.Equal([1], result.ForShell);
        Assert.Equal(File.ReadAllBytes(a), File.ReadAllBytes(Path.Combine(dest, "a.txt")));
        Assert.Equal(before, File.ReadAllBytes(old));
    }

    [Fact]
    public void Two_sources_with_one_name_or_a_folder_into_itself_are_not_taken()
    {
        var dest = Folder("dest");
        var a = File1(Folder("one"), "same.txt");
        var b = File1(Folder("two"), "same.txt");
        Assert.Equal([0, 1], FastCopy.Run([a, b], dest, null, isSsd: Ssd).ForShell);

        var top = Folder("top");
        Assert.Equal([0], FastCopy.Run([top], Folder("top", "below"), null, isSsd: Ssd).ForShell);
        Assert.Empty(Directory.GetFileSystemEntries(dest));
        Assert.False(Directory.Exists(Path.Combine(top, "below", "top")));
    }

    [Fact]
    public void A_junction_inside_a_tree_goes_to_the_shell()
    {
        File1(_outside, "far.txt");
        var tree = Folder("tree");
        File1(tree, "near.txt");
        Junction(Path.Combine(Folder("tree", "inner"), "link"), _outside);
        var plain = File1(_root, "plain.txt");
        var dest = Folder("dest");

        var result = FastCopy.Run([tree, plain], dest, null, isSsd: Ssd);

        Assert.Equal([1], result.Copied);
        Assert.Equal([0], result.ForShell);
        Assert.False(Path.Exists(Path.Combine(dest, "tree")));
    }

    [Fact]
    public void Hard_disks_unknown_disks_and_a_destination_behind_a_link_go_to_the_shell()
    {
        var file = File1(_root, "a.txt");
        var dest = Folder("dest");

        Assert.Equal([0], FastCopy.Run([file], dest, null, isSsd: _ => false).ForShell);
        Assert.Equal([0], FastCopy.Run([file], dest, null, isSsd: _ => null).ForShell);
        var asked = new List<string>();
        Assert.Equal([0], FastCopy.Run([file], dest, null, isSsd: root => { asked.Add(root); return true; }).Copied);
        Assert.All(asked, root => Assert.Matches(@"^[A-Z]:\\$", root));

        var link = Path.Combine(_root, "linked");
        Junction(link, _outside);
        Assert.Equal([0], FastCopy.Run([file], link, null, isSsd: Ssd).ForShell);
        Assert.False(File.Exists(Path.Combine(_outside, "a.txt")));
    }

    [Fact]
    public void Cancel_keeps_finished_files_and_leaves_no_partial_one()
    {
        var tree = Folder("big");
        for (var i = 0; i < 4; i++) File1(tree, $"large{i}.bin", 24 << 20, i);
        var many = Folder("big", "many");
        for (var i = 0; i < 1500; i++) File1(many, $"s{i}.bin", 20_000, i);
        var dest = Folder("dest");
        using var cts = new CancellationTokenSource();
        var log = new FileOpLog();

        var result = FastCopy.Run([tree], dest, log, new Sync<CopyProgress>(_ => cts.Cancel()), cts.Token, Ssd);

        Assert.True(result.Cancelled);
        Assert.Empty(result.ForShell);
        var copy = Path.Combine(dest, "big");
        var copied = Directory.Exists(copy) ? Directory.GetFiles(copy, "*", SearchOption.AllDirectories) : [];
        Assert.True(copied.Length < 1504, $"{copied.Length} files copied before the cancel");
        foreach (var file in copied)
            Assert.Equal(new FileInfo(Path.Combine(tree, Path.GetRelativePath(copy, file))).Length, new FileInfo(file).Length);
        if (Directory.Exists(copy)) Assert.Equal(copy, Assert.Single(log.TopLevel(FileOpKind.Copy)).Result);

        Assert.True(FastCopy.Run([File1(_root, "x.txt")], dest, null, cancel: cts.Token, isSsd: Ssd).Cancelled);
        Assert.False(File.Exists(Path.Combine(dest, "x.txt")));
    }

    [Fact]
    public void An_error_part_way_removes_the_partial_copy_and_hands_the_rest_to_the_shell()
    {
        var tree = Folder("tree");
        for (var i = 0; i < 200; i++) File1(tree, $"f{i:D3}.bin", 4000, i);
        var locked = File1(tree, "f100.bin", 4000, 100);
        var after = File1(_root, "after.txt");
        var dest = Folder("dest");
        var log = new FileOpLog();

        FastCopyResult result;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            result = FastCopy.Run([tree, after], dest, log, isSsd: Ssd);

        Assert.False(result.Cancelled);
        Assert.Contains(0, result.ForShell);
        Assert.False(Path.Exists(Path.Combine(dest, "tree")));
        Assert.Equal(2, result.Copied.Count + result.ForShell.Count);
        foreach (var index in result.Copied) Assert.Equal(1, index);
        Assert.Equal(result.Copied.Count, log.TopLevel(FileOpKind.Copy).Count);
        Assert.Equal(result.Copied.Contains(1), File.Exists(Path.Combine(dest, "after.txt")));
    }

    [Fact]
    public async Task Copy_through_the_operation_logs_it_and_undo_sends_the_copies_to_the_bin()
    {
        var tree = Tree("Docs", folders: 2, filesEach: 5);
        var loose = File1(_root, "one.txt", 50);
        var dest = Folder("dest");
        var log = new FileOpLog();
        var progress = new List<double>();
        log.Progress += p => { lock (progress) progress.Add(p); };
        var items = new[] { await ParseAsync(tree), await ParseAsync(loose) };

        Assert.Equal(FileOpResult.Succeeded, await FileOperations.CopyAsync(items, await ParseAsync(dest), IntPtr.Zero, log: log));

        AssertSameTree(tree, Path.Combine(dest, "Docs"));
        var copies = log.TopLevel(FileOpKind.Copy).Select(e => e.Result!).ToList();
        Assert.Equal([Path.Combine(dest, "Docs"), Path.Combine(dest, "one.txt")], copies, StringComparer.OrdinalIgnoreCase);
        lock (progress) Assert.Equal(1.0, progress[^1]);

        var redo = Assert.IsType<RecycledRecord>(await new CreatedRecord(copies, "Copy").RevertAsync(IntPtr.Zero));
        _bin.AddRange(await StaWorkerPool.General.Run(() => redo.BinItems.Select(p =>
        {
            using var native = p.ToNative();
            return ShellNative.GetName(native.Ptr, SIGDN.FILESYSPATH)!;
        }).ToList()));
        Assert.Empty(Directory.GetFileSystemEntries(dest));
        Assert.True(File.Exists(loose));
        Assert.True(Directory.Exists(tree));
    }

    [Fact]
    public void A_watcher_hears_each_new_item_and_a_bigger_batch_as_a_folder_update()
    {
        var file = File1(_root, "watched.txt");
        var folder = Folder("watched");
        File1(folder, "inner.txt");
        var dest = Folder("dest");
        var batch = Folder("batch");
        var many = Enumerable.Range(0, 12).Select(i => File1(Folder("many"), $"m{i}.txt")).ToList();
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var watcher = (ShellChangeWatcher)Activator.CreateInstance(typeof(ShellChangeWatcher), nonPublic: true)!;
                var seen = new List<ShellChange>();
                using var watch = watcher.Watch(ShellNative.Parse(dest), false, SHCNE.ALLEVENTS, c => { lock (seen) seen.Add(c); });
                using var batchWatch = watcher.Watch(ShellNative.Parse(batch), false, SHCNE.ALLEVENTS, c => { lock (seen) seen.Add(c); });

                Assert.Equal(2, FastCopy.Run([file, folder], dest, new FileOpLog(), isSsd: Ssd).Copied.Count);
                Assert.Equal(12, FastCopy.Run(many, batch, new FileOpLog(), isSsd: Ssd).Copied.Count);

                bool Has(SHCNE kind, string path) { lock (seen) return seen.Any(c => c.Event == kind && string.Equals(c.Path1, path, StringComparison.OrdinalIgnoreCase)); }
                bool All() => Has(SHCNE.CREATE, Path.Combine(dest, "watched.txt")) && Has(SHCNE.MKDIR, Path.Combine(dest, "watched")) && Has(SHCNE.UPDATEDIR, batch);
                for (var wait = Stopwatch.StartNew(); !All() && wait.Elapsed < TimeSpan.FromSeconds(10);) Pump(TimeSpan.FromMilliseconds(50));
                lock (seen) Assert.True(All(), string.Join("; ", seen.Select(c => $"{c.Event} {c.Path1}")));
            }
            catch (Exception ex) { error = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }

    [Fact]
    public void The_progress_text_has_sizes_files_and_speed()
    {
        Assert.Equal("1.00 MB of 2.00 MB · 3 of 10 files · 512 KB/s", CopyWatch.DetailOf(new CopyProgress(1 << 20, 2 << 20, 3, 10), 512 * 1024));
        Assert.Equal("500 bytes of 1,000 bytes", CopyWatch.DetailOf(new CopyProgress(500, 1000, 0, 1), 0));
    }

    private static void Pump(TimeSpan time)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(time, DispatcherPriority.Background, (s, _) =>
        {
            ((DispatcherTimer)s!).Stop();
            frame.Continue = false;
        }, Dispatcher.CurrentDispatcher);
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
}
