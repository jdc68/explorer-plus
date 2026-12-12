using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows.Threading;
using ExplorerPlus.App.Services;
using ExplorerPlus.Core.Shell;
using ExplorerPlus.Core.Threading;
using ExplorerPlus.Interop;
using Xunit.Abstractions;

namespace ExplorerPlus.Core.Tests;

// every path here is inside a fresh temp folder; nothing else is ever deleted
public class FastDeleteTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("epp-fastdel-").FullName;
    private readonly string _outside = Directory.CreateTempSubdirectory("epp-fastdel-target-").FullName;

    public void Dispose()
    {
        foreach (var folder in new[] { _root, _outside })
            try { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private string Folder(params string[] parts) => Directory.CreateDirectory(Path.Combine([_root, .. parts])).FullName;

    private static string File1(string folder, string name, int length = 5)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, new string('x', length));
        return path;
    }

    private static void Junction(string link, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        p.WaitForExit();
        Assert.NotNull(new DirectoryInfo(link).LinkTarget);
    }

    // a symlink needs admin rights or developer mode; without them that part is skipped
    private static bool TrySymlink(Func<FileSystemInfo> create)
    {
        try { create(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_deep_tree_with_read_only_files_and_folders_is_removed(bool ssd)
    {
        var tree = Folder("node_modules");
        for (var a = 0; a < 8; a++)
        for (var b = 0; b < 4; b++)
        {
            var leaf = Folder("node_modules", $"pkg{a}", "lib", $"part{b}", "dist");
            for (var f = 0; f < 6; f++) File1(leaf, $"f{f}.js");
            File.SetAttributes(File1(leaf, "locked-down.txt"), FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System);
        }
        var flat = Folder("node_modules", "flat");
        for (var f = 0; f < 700; f++) File1(flat, $"many{f}.txt", 1);
        File.SetAttributes(File1(flat, "ro.txt"), FileAttributes.ReadOnly);
        new DirectoryInfo(Folder("node_modules", "pkg0", "lib")).Attributes |= FileAttributes.ReadOnly;
        var loose = File1(_root, "loose.txt");
        File.SetAttributes(loose, FileAttributes.ReadOnly);

        var log = new FileOpLog();
        var result = FastDelete.Run([tree, loose], log, isSsd: _ => ssd);

        Assert.Equal([0, 1], result.Deleted);
        Assert.Empty(result.ForShell);
        Assert.False(Directory.Exists(tree));
        Assert.False(File.Exists(loose));
        Assert.Equal([tree, loose], log.TopLevel(FileOpKind.Delete).Select(e => e.Source));
        Assert.Empty(log.Failures);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Links_inside_the_tree_are_removed_and_what_they_point_to_survives(bool ssd)
    {
        var keep = File1(_outside, "keep.txt");
        var keepInner = File1(Directory.CreateDirectory(Path.Combine(_outside, "inner")).FullName, "deep.txt");
        var tree = Folder("tree");
        File1(Folder("tree", "sub"), "a.txt");
        Junction(Path.Combine(tree, "sub", "junction"), _outside);
        var topJunction = Path.Combine(_root, "top-junction");
        Junction(topJunction, _outside);
        var dirLink = TrySymlink(() => Directory.CreateSymbolicLink(Path.Combine(tree, "dir-link"), _outside));
        var fileLink = TrySymlink(() => File.CreateSymbolicLink(Path.Combine(tree, "file-link.txt"), keep));

        var result = FastDelete.Run([tree, topJunction], new FileOpLog(), isSsd: _ => ssd);

        Assert.Equal([0, 1], result.Deleted);
        Assert.False(Directory.Exists(tree));
        Assert.False(Directory.Exists(topJunction));
        Assert.True(File.Exists(keep));
        Assert.True(File.Exists(keepInner));
        Assert.Equal(3, Directory.EnumerateFileSystemEntries(_outside, "*", SearchOption.AllDirectories).Count());
        // so the run shows whether the symlink cases were covered
        output.WriteLine($"directory symlink tested: {dirLink}, file symlink tested: {fileLink}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_locked_file_is_reported_for_the_in_use_flow_and_the_rest_goes(bool ssd)
    {
        var tree = Folder("busy");
        var locked = File1(tree, "open.txt");
        var free = File1(Folder("busy", "sub"), "free.txt");
        var other = File1(_root, "other.txt");
        var log = new FileOpLog();

        FastDeleteResult result;
        IReadOnlyList<FileHolder> holders;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            result = FastDelete.Run([tree, other], log, isSsd: _ => ssd);
            holders = FileLocks.FindHolders(FileLocks.PathsToCheck(log.Failures));
        }

        Assert.Equal([1], result.Deleted);
        Assert.Empty(result.ForShell);
        Assert.Equal(1, result.Failed);
        Assert.True(File.Exists(locked));
        Assert.False(File.Exists(free));
        Assert.False(File.Exists(other));
        var failure = Assert.Single(log.Failures);
        Assert.Equal(locked, failure.Source);
        Assert.True(FastDelete.IsInUse(failure.HResult));
        Assert.Contains(holders, h => h.ProcessId == Environment.ProcessId);

        // Try again, once the file is closed
        Assert.Equal([0], FastDelete.Run([tree], new FileOpLog(), isSsd: _ => ssd).Deleted);
        Assert.False(Directory.Exists(tree));
    }

    [Fact]
    public void Without_a_log_a_locked_item_goes_to_the_shell()
    {
        var locked = File1(_root, "open.txt");
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Equal([0], FastDelete.Run([locked], null).ForShell);
        Assert.True(File.Exists(locked));
    }

    [Fact]
    public void Access_denied_goes_to_the_shell_for_its_elevation_prompt()
    {
        var folder = Folder("guarded");
        var guarded = File1(folder, "guarded.txt");
        var free = File1(folder, "free.txt");
        var me = WindowsIdentity.GetCurrent().User!;
        var fileRule = new FileSystemAccessRule(me, FileSystemRights.Delete, AccessControlType.Deny);
        var folderRule = new FileSystemAccessRule(me, FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Deny);
        var fileInfo = new FileInfo(guarded);
        var folderInfo = new DirectoryInfo(folder);
        var fileAcl = fileInfo.GetAccessControl();
        fileAcl.AddAccessRule(fileRule);
        fileInfo.SetAccessControl(fileAcl);
        var folderAcl = folderInfo.GetAccessControl();
        folderAcl.AddAccessRule(folderRule);
        folderInfo.SetAccessControl(folderAcl);
        try
        {
            var log = new FileOpLog();
            var result = FastDelete.Run([folder], log);

            Assert.Equal([0], result.ForShell);
            Assert.Empty(result.Deleted);
            Assert.Empty(log.Failures);
            Assert.True(File.Exists(guarded));
            Assert.False(File.Exists(free));
        }
        finally
        {
            fileAcl.RemoveAccessRule(fileRule);
            fileInfo.SetAccessControl(fileAcl);
            folderAcl.RemoveAccessRule(folderRule);
            folderInfo.SetAccessControl(folderAcl);
        }
    }

    [Fact]
    public void Paths_longer_than_260_characters_are_deleted()
    {
        var parts = new List<string> { "long" };
        while (Path.Combine([_root, .. parts]).Length < 420) parts.Add(new string('d', 40));
        var deepest = Folder([.. parts]);
        var file = File1(deepest, new string('f', 60) + ".txt");
        Assert.True(file.Length > 260);

        Assert.Equal([0], FastDelete.Run([Path.Combine(_root, "long")], new FileOpLog()).Deleted);
        Assert.False(Directory.Exists(Path.Combine(_root, "long")));
    }

    [Fact]
    public void A_nested_or_repeated_selection_a_missing_item_and_the_bin_are_left_to_the_shell()
    {
        var folder = Folder("top");
        var file = File1(folder, "a.txt");
        var bin = File1(Folder("$Recycle.Bin", "S-1-5-21-0"), "$Rabc.txt");

        Assert.Equal([0, 1], FastDelete.Run([folder, file], new FileOpLog()).ForShell);
        Assert.Equal([0, 1], FastDelete.Run([file, file], new FileOpLog()).ForShell);
        Assert.Equal([0], FastDelete.Run([Path.Combine(_root, "missing.txt")], new FileOpLog()).ForShell);
        Assert.Equal([0], FastDelete.Run([bin], new FileOpLog()).ForShell);
        Assert.True(File.Exists(file));
        Assert.True(File.Exists(bin));
    }

    [Fact]
    public async Task Delete_takes_the_fast_path_only_after_the_caller_asked_and_reports_progress()
    {
        var file = File1(_root, "a.txt");
        var folder = Folder("Docs");
        for (var i = 0; i < 300; i++) File1(folder, $"b{i}.txt");
        var count = FastDelete.Count([file, folder]);
        Assert.Equal(new DeleteCount(2, true, 301, 1, 301 * 5, true), count);
        var pidls = await StaWorkerPool.General.Run(() => new[] { ShellNative.Parse(file), ShellNative.Parse(folder) });
        var log = new FileOpLog();
        var progress = new List<double>();
        log.Progress += p => { lock (progress) progress.Add(p); };

        Assert.Equal(FileOpResult.Succeeded, await FileOperations.DeleteAsync(pidls, IntPtr.Zero, permanent: true, confirm: false, log: log, expected: count.Entries));

        Assert.False(File.Exists(file));
        Assert.False(Directory.Exists(folder));
        Assert.Equal([file, folder], log.TopLevel(FileOpKind.Delete).Select(e => e.Source));
        Assert.All(log.TopLevel(FileOpKind.Delete), e => Assert.Null(e.RecycledItem));
        lock (progress)
        {
            Assert.True(progress.Count >= 2);
            Assert.Equal(1.0, progress[^1]);
            Assert.True(progress[0] < 1.0);
        }
    }

    [Fact]
    public void The_pace_follows_the_drives_and_a_hard_disk_or_an_unknown_one_wins()
    {
        Assert.True(FastDelete.Ssd.Threads > 1);
        Assert.False(FastDelete.Ssd.InTurn);
        Assert.True(FastDelete.Disk.InTurn);

        Assert.Equal(FastDelete.Ssd, FastDelete.PaceOf([@"C:\"], _ => true));
        Assert.Equal(FastDelete.Disk, FastDelete.PaceOf([@"E:\"], _ => false));
        Assert.Equal(FastDelete.Disk, FastDelete.PaceOf([@"F:\"], _ => null));
        Assert.Equal(FastDelete.Disk, FastDelete.PaceOf([null], _ => true));
        Assert.Equal(FastDelete.Disk, FastDelete.PaceOf([@"C:\", @"E:\"], v => v == @"C:\"));
        Assert.Equal(FastDelete.Disk, FastDelete.PaceOf([@"C:\", @"F:\"], v => v == @"C:\" ? true : null));

        var asked = new List<string>();
        Assert.Equal(FastDelete.Ssd, FastDelete.PaceOf([@"C:\", @"c:\", @"D:\", @"C:\"], v => { asked.Add(v); return true; }));
        Assert.Equal([@"C:\", @"D:\"], asked);
    }

    [Fact]
    public void A_delete_asks_each_drive_once()
    {
        var files = Enumerable.Range(0, 3).Select(i => File1(_root, $"f{i}.txt")).Append(Folder("sub")).ToList();
        var asked = new List<string>();

        var result = FastDelete.Run(files, new FileOpLog(), isSsd: v => { asked.Add(v); return false; });

        Assert.Equal([0, 1, 2, 3], result.Deleted);
        Assert.Equal([Path.GetPathRoot(_root)!], asked, StringComparer.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DeleteTree_removes_a_tree_at_either_pace(bool ssd)
    {
        var tree = Folder("bin-item");
        File.SetAttributes(File1(Folder("bin-item", "a", "b"), "ro.txt"), FileAttributes.ReadOnly);
        for (var f = 0; f < 600; f++) File1(tree, $"many{f}.txt", 1);
        var keep = File1(_outside, "keep.txt");
        Junction(Path.Combine(tree, "a", "junction"), _outside);

        Assert.True(FastDelete.DeleteTree(tree, _ => ssd));
        Assert.False(Directory.Exists(tree));
        Assert.True(File.Exists(keep));
    }

    [Fact]
    public void Count_doesnt_follow_links()
    {
        var tree = Folder("tree");
        File1(tree, "a.txt", 10);
        File1(Folder("tree", "sub"), "b.txt", 20);
        File1(_outside, "far.txt", 1000);
        Junction(Path.Combine(tree, "sub", "junction"), _outside);

        Assert.Equal(new DeleteCount(1, true, 2, 3, 30, true), FastDelete.Count([tree]));
        Assert.Equal(new DeleteCount(1, false, 1, 0, 10, true), FastDelete.Count([Path.Combine(tree, "a.txt")]));
    }

    [Fact]
    public void The_question_has_the_decided_wording()
    {
        string[] three = [@"C:\x\a.txt", @"C:\x\b.txt", @"C:\x\c.txt"];
        var gb = 1288490189L; // 1.2 GB
        Assert.Equal("Permanently delete 3 items (1.20 GB)? This can't be undone.",
            FastDelete.PromptText(three, new DeleteCount(3, false, 3, 0, gb, true)));
        Assert.Equal("Permanently delete 3 items (1.20 GB, 48,213 files in all)? This can't be undone.",
            FastDelete.PromptText(three, new DeleteCount(3, true, 48213, 900, gb, true)));
        Assert.Equal("Permanently delete \u201cnode_modules\u201d (1.20 GB, 48,213 files inside)? This can't be undone.",
            FastDelete.PromptText([@"C:\src\app\node_modules\"], new DeleteCount(1, true, 48213, 900, gb, true)));
        Assert.Equal("Permanently delete \u201cempty\u201d (0 bytes, 0 files inside)? This can't be undone.",
            FastDelete.PromptText([@"C:\empty"], new DeleteCount(1, true, 0, 1, 0, true)));
        Assert.Equal("Permanently delete \u201cone\u201d (12 bytes, 1 file inside)? This can't be undone.",
            FastDelete.PromptText([@"C:\one"], new DeleteCount(1, true, 1, 1, 12, true)));
        Assert.Equal("Permanently delete \u201creport.txt\u201d (740 KB)? This can't be undone.",
            FastDelete.PromptText([@"C:\report.txt"], new DeleteCount(1, false, 1, 0, 740 * 1024, true)));
        Assert.Equal("Permanently delete \u201cnode_modules\u201d (counting\u2026 812 KB, 3,120 files inside so far)? This can't be undone.",
            FastDelete.PromptText([@"C:\node_modules"], new DeleteCount(1, true, 3120, 90, 812 * 1024, false)));
    }

    [Fact]
    public void A_watcher_hears_each_delete_and_a_bigger_batch_as_a_folder_update()
    {
        var file = File1(_root, "watched.txt");
        var folder = Folder("watched");
        File1(folder, "inner.txt");
        var batch = Folder("batch");
        var many = Enumerable.Range(0, 12).Select(i => File1(batch, $"m{i}.txt")).ToList();
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var watcher = (ShellChangeWatcher)Activator.CreateInstance(typeof(ShellChangeWatcher), nonPublic: true)!;
                var seen = new List<ShellChange>();
                using var watch = watcher.Watch(ShellNative.Parse(_root), false, SHCNE.ALLEVENTS, c => { lock (seen) seen.Add(c); });
                using var batchWatch = watcher.Watch(ShellNative.Parse(batch), false, SHCNE.ALLEVENTS, c => { lock (seen) seen.Add(c); });

                Assert.Equal(2, FastDelete.Run([file, folder], new FileOpLog()).Deleted.Count);
                Assert.Equal(12, FastDelete.Run(many, new FileOpLog()).Deleted.Count);

                bool Has(SHCNE kind, string path) { lock (seen) return seen.Any(c => c.Event == kind && string.Equals(c.Path1, path, StringComparison.OrdinalIgnoreCase)); }
                bool All() => Has(SHCNE.DELETE, file) && Has(SHCNE.RMDIR, folder) && Has(SHCNE.UPDATEDIR, batch);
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
