using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ExplorerPlus.Core.Shell;
using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Tests;

// the bin folders here are temp folders; the real bin is only read
public class BinUsageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("epp-binusage-").FullName;
    private readonly List<BinUsage> _usages = [];

    public void Dispose()
    {
        foreach (var usage in _usages) usage.Dispose();
        // a watcher's handle can close a moment after Dispose
        for (var attempt = 0; attempt < 10 && Directory.Exists(_root); attempt++)
            try { Directory.Delete(_root, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(100); }
    }

    private string Bin(string name = "bin") => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private static void Pair(string bin, string id, long size, bool folder = false, int? daysAgo = null)
    {
        var deleted = DateTime.UtcNow.AddDays(-(daysAgo ?? 0)).ToFileTimeUtc();
        File.WriteAllBytes(Path.Combine(bin, "$I" + id), FastRecycle.InfoFile(@"C:\x\" + id, size, deleted));
        var item = Path.Combine(bin, "$R" + id);
        if (folder) Directory.CreateDirectory(Path.Combine(item, "inner"));
        else File.WriteAllText(item, "x");
    }

    private static byte[] Version1(long size)
    {
        var bytes = new byte[544];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, 1);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), size);
        System.Text.Encoding.Unicode.GetBytes(@"C:\old.txt", bytes.AsSpan(24));
        return bytes;
    }

    private async Task<BinUsage> Started(string bin)
    {
        var usage = new BinUsage(bin);
        _usages.Add(usage);
        usage.Start();
        await usage.Ready.WaitAsync(TimeSpan.FromSeconds(20));
        return usage;
    }

    private static BinTotal? WaitFor(BinUsage usage, Func<BinTotal?, bool> done)
    {
        var total = usage.Total;
        for (var wait = Stopwatch.StartNew(); !done(total) && wait.Elapsed < TimeSpan.FromSeconds(10); total = usage.Total) Thread.Sleep(50);
        return total;
    }

    [Fact]
    public void Version_1_and_2_info_files_give_their_size_and_anything_else_is_unknown()
    {
        var v2 = FastRecycle.InfoFile(@"C:\folder\report.txt", 12345, 0);
        Assert.Equal(12345, BinUsage.SizeIn(v2, v2.Length));
        Assert.Equal(777, BinUsage.SizeIn(Version1(777), 544));

        Assert.Equal(-1, BinUsage.SizeIn(v2, v2.Length - 2));
        Assert.Equal(-1, BinUsage.SizeIn(Version1(777), 540));
        Assert.Equal(-1, BinUsage.SizeIn(v2.AsSpan(0, 20), 20));
        Assert.Equal(-1, BinUsage.SizeIn([], 0));
        var v3 = (byte[])v2.Clone();
        v3[0] = 3;
        Assert.Equal(-1, BinUsage.SizeIn(v3, v3.Length));
        var negative = FastRecycle.InfoFile(@"C:\a.txt", -5, 0);
        Assert.Equal(-1, BinUsage.SizeIn(negative, negative.Length));
    }

    [Fact]
    public async Task The_first_sum_counts_items_with_both_files_like_the_shell()
    {
        var bin = Bin();
        for (var i = 0; i < 40; i++) Pair(bin, $"A{i:D5}.txt", 1000 + i, folder: i % 10 == 0);
        File.WriteAllBytes(Path.Combine(bin, "$IOLD001.doc"), Version1(5000));
        File.WriteAllText(Path.Combine(bin, "$ROLD001.doc"), "x");
        // orphans and other files don't count
        File.WriteAllBytes(Path.Combine(bin, "$IORPHAN.txt"), FastRecycle.InfoFile(@"C:\o.txt", 1_000_000, 0));
        File.WriteAllText(Path.Combine(bin, "$RLONELY.txt"), "x");
        File.WriteAllText(Path.Combine(bin, "desktop.ini"), "x");

        var usage = await Started(bin);

        Assert.Equal(new BinTotal(Enumerable.Range(0, 40).Sum(i => 1000L + i) + 5000, 41), usage.Total);
    }

    [Fact]
    public async Task Items_added_removed_and_moved_out_are_followed()
    {
        var bin = Bin();
        Pair(bin, "KEEP01.txt", 100);
        var usage = await Started(bin);
        Assert.Equal(new BinTotal(100, 1), usage.Total);

        Pair(bin, "NEW001.txt", 50);
        Pair(bin, "NEW002", 25, folder: true);
        Assert.Equal(new BinTotal(175, 3), WaitFor(usage, t => t?.Items == 3));

        File.Delete(Path.Combine(bin, "$RNEW001.txt"));
        File.Delete(Path.Combine(bin, "$INEW001.txt"));
        Assert.Equal(new BinTotal(125, 2), WaitFor(usage, t => t?.Items == 2));

        // a restore moves the item out and leaves the $I behind
        Directory.Move(Path.Combine(bin, "$RNEW002"), Path.Combine(_root, "restored"));
        Assert.Equal(new BinTotal(100, 1), WaitFor(usage, t => t?.Items == 1));

        // the $I written after its item, as a slow writer would
        File.WriteAllText(Path.Combine(bin, "$RLATE01.txt"), "x");
        Assert.Equal(new BinTotal(100, 1), usage.Total);
        File.WriteAllBytes(Path.Combine(bin, "$ILATE01.txt"), FastRecycle.InfoFile(@"C:\late.txt", 8, 0));
        Assert.Equal(new BinTotal(108, 2), WaitFor(usage, t => t?.Items == 2));
    }

    [Fact]
    public async Task An_unknown_info_file_makes_the_number_unknown_until_it_goes()
    {
        var bin = Bin();
        Pair(bin, "GOOD01.txt", 10);
        var usage = await Started(bin);

        var odd = FastRecycle.InfoFile(@"C:\odd.txt", 10, 0);
        odd[0] = 3;
        File.WriteAllBytes(Path.Combine(bin, "$IODD001.txt"), odd);
        File.WriteAllText(Path.Combine(bin, "$RODD001.txt"), "x");
        Assert.Null(WaitFor(usage, t => t is null));

        File.Delete(Path.Combine(bin, "$IODD001.txt"));
        Assert.Equal(new BinTotal(10, 1), WaitFor(usage, t => t is not null));
    }

    [Fact]
    public async Task Our_own_delete_counts_at_once_and_nothing_is_known_before_the_first_sum()
    {
        var bin = Bin();
        Pair(bin, "OLD001.txt", 10);
        var usage = new BinUsage(bin);
        _usages.Add(usage);
        Assert.Null(usage.Total);

        usage.Start();
        await usage.Ready.WaitAsync(TimeSpan.FromSeconds(20));
        // no files for it, so only Added can have counted it
        usage.Added(Path.Combine(bin, "$RMINE01.txt"), 500);
        Assert.Equal(new BinTotal(510, 2), usage.Total);
    }

    [Fact]
    public async Task A_missing_folder_gives_no_number()
    {
        var usage = new BinUsage(Path.Combine(_root, "missing"));
        _usages.Add(usage);
        usage.Start();
        await usage.Ready.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Null(usage.Total);
    }

    [Fact]
    public void A_junction_a_folder_under_a_junction_and_a_folder_owned_by_someone_else_are_not_safe()
    {
        var mine = Bin("bin");
        Assert.True(BinUsage.IsSafe(mine));

        var linked = Path.Combine(_root, "linked");
        Junction(linked, mine);
        Assert.False(BinUsage.IsSafe(linked));

        var parent = Path.Combine(_root, "parent");
        Junction(parent, _root);
        Assert.False(BinUsage.IsSafe(Path.Combine(parent, "bin")));

        // owned by TrustedInstaller
        Assert.False(BinUsage.IsSafe(Environment.GetFolderPath(Environment.SpecialFolder.Windows)));
        Assert.False(BinUsage.IsSafe(Path.Combine(_root, "missing")));
        Assert.True(BinUsage.IsSafe(BinUsage.FolderOf(Path.GetPathRoot(_root)!)!));
    }

    [Fact]
    public async Task This_PC_and_the_Empty_check_read_the_same_number_as_the_shell()
    {
        var root = Path.GetPathRoot(_root)!;
        var usage = BinUsage.ForRoot(root)!;
        Assert.NotNull(usage);
        await usage.Ready.WaitAsync(TimeSpan.FromSeconds(60));

        // other tests may be using the bin at the same time, so retry until a quiet moment
        (BinTotal? Ours, BinTotal Shell, DriveFacts Facts) read;
        for (var attempt = 0; ; attempt++)
        {
            var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
            Assert.True(Shell32.SHQueryRecycleBinW(root, ref info) >= 0);
            read = (usage.Total, new BinTotal(info.i64Size, info.i64NumItems), DriveService.QueryFacts(root, DriveKind.Fixed));
            if (attempt == 19) break;
            if (read.Ours == read.Shell && read.Facts.RecycleBinBytes == read.Shell.Bytes && read.Facts.RecycleBinItems == read.Shell.Items) break;
            Thread.Sleep(300);
        }
        Assert.Equal(read.Shell, read.Ours);
        Assert.Equal(read.Shell.Bytes, read.Facts.RecycleBinBytes);
        Assert.Equal(read.Shell.Items, read.Facts.RecycleBinItems);
        Assert.Equal(read.Shell, DriveService.BinOf(root));
        Assert.True(RecycleBin.Query().Items >= read.Shell.Items);
    }

    private static (bool Info, bool Item) Has(string bin, string id) =>
        (File.Exists(Path.Combine(bin, "$I" + id)), Path.Exists(Path.Combine(bin, "$R" + id)));

    [Fact]
    public async Task Room_is_made_from_the_oldest_items_first_folders_and_all_and_stops_once_the_batch_fits()
    {
        var bin = Bin();
        var outside = Bin("outside");
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "x");
        Pair(bin, "NEWER1.txt", 100, daysAgo: 3);
        Pair(bin, "OLDEST.txt", 100, daysAgo: 9);
        Pair(bin, "NEWEST.txt", 100, daysAgo: 1);
        Pair(bin, "OLDER1", 100, folder: true, daysAgo: 5);
        var tree = Path.Combine(bin, "$ROLDER1", "inner");
        var readOnly = Path.Combine(tree, "deep", "ro.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(readOnly)!);
        File.WriteAllText(readOnly, "x");
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        Junction(Path.Combine(tree, "link"), outside);
        var usage = await Started(bin);
        Assert.Equal(new BinTotal(400, 4), usage.Total);

        // 400 held, 150 coming, 400 allowed: the two oldest go, 200 bytes
        Assert.True(usage.MakeRoom(150, 400));

        Assert.Equal((false, false), Has(bin, "OLDEST.txt"));
        Assert.Equal((false, false), Has(bin, "OLDER1"));
        Assert.Equal((true, true), Has(bin, "NEWER1.txt"));
        Assert.Equal((true, true), Has(bin, "NEWEST.txt"));
        Assert.True(File.Exists(Path.Combine(outside, "keep.txt")));
        Assert.Equal(new BinTotal(200, 2), usage.Total);

        // already fits: nothing goes
        Assert.True(usage.MakeRoom(150, 400));
        Assert.Equal(new BinTotal(200, 2), usage.Total);
    }

    [Fact]
    public async Task An_item_that_cant_be_removed_stops_room_making_and_keeps_its_info_file()
    {
        var bin = Bin();
        Pair(bin, "LOCKED.txt", 100, daysAgo: 9);
        Pair(bin, "BUSY01", 100, folder: true, daysAgo: 7);
        File.WriteAllText(Path.Combine(bin, "$RBUSY01", "inner", "open.txt"), "x");
        File.WriteAllText(Path.Combine(bin, "$RBUSY01", "inner", "free.txt"), "x");
        Pair(bin, "NEWER1.txt", 100, daysAgo: 1);
        var usage = await Started(bin);

        using (new FileStream(Path.Combine(bin, "$RLOCKED.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.False(usage.MakeRoom(100, 300));
        Assert.Equal((true, true), Has(bin, "LOCKED.txt"));
        Assert.Equal((true, true), Has(bin, "BUSY01"));
        Assert.Equal((true, true), Has(bin, "NEWER1.txt"));
        Assert.Equal(new BinTotal(300, 3), usage.Total);

        // a folder with an open file inside: what could go went, the $I stays
        File.Delete(Path.Combine(bin, "$RLOCKED.txt"));
        File.Delete(Path.Combine(bin, "$ILOCKED.txt"));
        Assert.Equal(new BinTotal(200, 2), WaitFor(usage, t => t?.Items == 2));
        using (new FileStream(Path.Combine(bin, "$RBUSY01", "inner", "open.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.False(usage.MakeRoom(100, 200));
        Assert.Equal((true, true), Has(bin, "BUSY01"));
        Assert.True(File.Exists(Path.Combine(bin, "$RBUSY01", "inner", "open.txt")));
        Assert.Equal((true, true), Has(bin, "NEWER1.txt"));
    }

    [Fact]
    public async Task No_room_is_made_with_an_unknown_info_file_too_big_a_batch_or_before_the_first_sum()
    {
        var bin = Bin();
        Pair(bin, "OLDEST.txt", 100, daysAgo: 9);
        var waiting = new BinUsage(bin);
        _usages.Add(waiting);
        Assert.False(waiting.MakeRoom(50, 100));

        var usage = await Started(bin);
        Assert.False(usage.MakeRoom(101, 100));
        Assert.Equal((true, true), Has(bin, "OLDEST.txt"));

        var odd = FastRecycle.InfoFile(@"C:\odd.txt", 10, 0);
        odd[0] = 3;
        File.WriteAllBytes(Path.Combine(bin, "$IODD001.txt"), odd);
        File.WriteAllText(Path.Combine(bin, "$RODD001.txt"), "x");
        Assert.Null(WaitFor(usage, t => t is null));
        Assert.False(usage.MakeRoom(50, 100));
        Assert.Equal((true, true), Has(bin, "OLDEST.txt"));
    }

    [Fact]
    public async Task A_delete_into_a_full_bin_removes_old_items_but_never_its_own()
    {
        var bin = Bin();
        for (var i = 0; i < 3; i++) Pair(bin, $"OLD00{i}.txt", 100, daysAgo: 10 - i);
        var sources = Bin("sources");
        var files = new[] { "a.txt", "b.txt" }.Select(name =>
        {
            var path = Path.Combine(sources, name);
            File.WriteAllText(path, new string('x', 100));
            return path;
        }).ToList();
        var usage = BinUsage.For(bin);
        _usages.Add(usage);
        await usage.Ready.WaitAsync(TimeSpan.FromSeconds(20));

        // 300 held, 200 coming, 200 allowed: every old item has to go
        var done = FastRecycle.Run(files, confirm: false, null, _ => new BinSettings(false, 200), _ => bin);

        Assert.Equal([0, 1], done.Select(d => d.Index));
        Assert.All(done, d => Assert.StartsWith(bin, d.BinPath));
        Assert.All(done, d => Assert.True(File.Exists(d.BinPath)));
        for (var i = 0; i < 3; i++) Assert.Equal((false, false), Has(bin, $"OLD00{i}.txt"));
        Assert.Equal(new BinTotal(200, 2), usage.Total);

        // a batch bigger than the bin is the shell's, as Windows asks about deleting it for good
        var big = Path.Combine(sources, "big.txt");
        File.WriteAllText(big, new string('x', 300));
        Assert.Empty(FastRecycle.Run([big], confirm: false, null, _ => new BinSettings(false, 200), _ => bin));
        Assert.True(File.Exists(big));
        Assert.Equal(new BinTotal(200, 2), usage.Total);
    }

    private static void Junction(string link, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        p.WaitForExit();
        Assert.NotNull(new DirectoryInfo(link).LinkTarget);
    }
}
