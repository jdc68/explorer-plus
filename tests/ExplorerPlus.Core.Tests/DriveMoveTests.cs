using ExplorerPlus.App.Services;
using ExplorerPlus.Core.Shell;
using ExplorerPlus.Core.Threading;

namespace ExplorerPlus.Core.Tests;

// from the temp folder to a fresh folder on a second fixed drive; does nothing on a PC with one drive
public class DriveMoveTests : IDisposable
{
    private static readonly Func<string, bool?> Ssd = _ => true;
    private readonly string _root = Directory.CreateTempSubdirectory("epp-drivemove-").FullName;
    private readonly string? _dest;

    public DriveMoveTests()
    {
        var mine = FastMove.VolumeOf(_root);
        foreach (var drive in DriveInfo.GetDrives().Where(d => d is { DriveType: DriveType.Fixed, IsReady: true, DriveFormat: "NTFS", AvailableFreeSpace: > 500_000_000 }))
        {
            if (string.Equals(FastMove.VolumeOf(drive.Name), mine, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                _dest = Directory.CreateDirectory(Path.Combine(drive.Name, "epp-drivemove-" + Guid.NewGuid().ToString("N")[..8])).FullName;
                return;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
        }
    }

    public void Dispose()
    {
        foreach (var folder in new[] { _root, _dest }.OfType<string>())
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(folder, true);
        }
    }

    private sealed class Sync(Action<CopyProgress> report) : IProgress<CopyProgress>
    {
        public void Report(CopyProgress value) { lock (this) report(value); }
    }

    private string Tree(int files = 60, int size = 3000)
    {
        var top = Path.Combine(_root, "from", "Tree");
        for (var i = 0; i < files; i++)
        {
            var bytes = new byte[size + i];
            new Random(i).NextBytes(bytes);
            File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(Path.Combine(top, $"d{i % 4}")).FullName, $"f{i}.bin"), bytes);
        }
        Directory.CreateDirectory(Path.Combine(top, "empty"));
        return top;
    }

    private static Dictionary<string, string> Contents(string folder) => !Directory.Exists(folder) ? [] :
        Directory.GetFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(folder, f), f => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f))));

    private static void AssertEachInOnePlace(Dictionary<string, string> before, string source, string target)
    {
        var (left, moved) = (Contents(source), Contents(target));
        Assert.Empty(left.Keys.Intersect(moved.Keys));
        Assert.Equal(before.OrderBy(p => p.Key), left.Concat(moved).OrderBy(p => p.Key));
    }

    private static Task<Pidl> ParseAsync(string path) => StaWorkerPool.General.Run(() => ShellNative.Parse(path));

    [Fact]
    public async Task A_tree_moves_with_its_content_dates_and_attributes_and_undo_brings_it_back()
    {
        if (_dest is null) return;
        var tree = Tree();
        var old = new DateTime(2019, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        var file = Path.Combine(tree, "d1", "f1.bin");
        File.SetCreationTimeUtc(file, old);
        File.SetLastWriteTimeUtc(file, old);
        File.SetAttributes(file, FileAttributes.ReadOnly | FileAttributes.Hidden);
        Directory.SetCreationTimeUtc(Path.Combine(tree, "d1"), old);
        var before = Contents(tree);
        var log = new FileOpLog();
        var reports = new List<CopyProgress>();

        var result = FastCopy.Move([tree], _dest, log, new Sync(reports.Add), isSsd: Ssd);

        Assert.Equal((0, false, 0), (result.ForShell.Count, result.Cancelled, result.Changed));
        Assert.False(Directory.Exists(tree));
        var target = Path.Combine(_dest, "Tree");
        Assert.Equal(before, Contents(target));
        Assert.True(Directory.Exists(Path.Combine(target, "empty")));
        var moved = new FileInfo(Path.Combine(target, "d1", "f1.bin"));
        Assert.Equal((old, old), (moved.CreationTimeUtc, moved.LastWriteTimeUtc));
        Assert.True(moved.Attributes.HasFlag(FileAttributes.ReadOnly | FileAttributes.Hidden));
        Assert.Equal(old, Directory.GetCreationTimeUtc(Path.Combine(target, "d1")));
        Assert.Equal((tree, target), (Assert.Single(log.Entries).Source, log.Entries[0].Result));
        Assert.True(reports[^1] is { Finished: true, All: true });
        Assert.Single(reports, r => r.Finished);

        Assert.NotNull(await UndoService.RecordOf(log, FileOpKind.Move, "Move")!.RevertAsync(IntPtr.Zero));
        Assert.Equal(before, Contents(tree));
        Assert.Empty(Directory.GetFileSystemEntries(_dest));
    }

    [Fact]
    public async Task The_whole_operation_reports_progress_and_succeeds()
    {
        if (_dest is null) return;
        var tree = Tree();
        var before = Contents(tree);
        var log = new FileOpLog();
        Assert.Equal(FileOpResult.Succeeded, await FileOperations.MoveAsync([await ParseAsync(tree)], await ParseAsync(_dest), IntPtr.Zero, log));
        Assert.False(Directory.Exists(tree));
        Assert.Equal(before, Contents(Path.Combine(_dest, "Tree")));
        Assert.Equal(Path.Combine(_dest, "Tree"), Assert.Single(log.Created(FileOpKind.Move)).Result, ignoreCase: true);
    }

    [Fact]
    public void A_cancel_while_copying_leaves_everything_at_the_source()
    {
        if (_dest is null) return;
        var tree = Tree(1500, 20_000);
        var before = Contents(tree);
        using var cts = new CancellationTokenSource();
        var log = new FileOpLog();

        var result = FastCopy.Move([tree], _dest, log, new Sync(p => { if (p.Stage == CopyStage.Moving) cts.Cancel(); }), cts.Token, Ssd);

        Assert.True(result.Cancelled);
        Assert.Empty(result.ForShell);
        Assert.Equal(before, Contents(tree));
        Assert.Empty(Directory.GetFileSystemEntries(_dest));
        Assert.Empty(log.Entries);
    }

    [Fact]
    public async Task A_cancel_halfway_keeps_each_file_in_one_place_and_undo_brings_the_moved_ones_back()
    {
        if (_dest is null) return;
        var tree = Tree(3000, 20_000);
        var before = Contents(tree);
        using var cts = new CancellationTokenSource();
        var log = new FileOpLog();

        // the first report with something checked comes from the 100 ms timer, or the test cancels too late and says so
        var result = FastCopy.Move([tree], _dest, log, new Sync(p => { if (p is { Stage: CopyStage.Checking, Files: > 0, Finished: false }) cts.Cancel(); }), cts.Token, Ssd);

        Assert.True(result.Cancelled);
        var target = Path.Combine(_dest, "Tree");
        AssertEachInOnePlace(before, tree, target);
        Assert.InRange(Contents(target).Count, 1, 2999);
        Assert.Equal(Contents(target).Count, log.Created(FileOpKind.Move).Count);

        await UndoService.RecordOf(log, FileOpKind.Move, "Move")!.RevertAsync(IntPtr.Zero);
        Assert.Equal(before, Contents(tree));
    }

    [Fact]
    public void A_file_in_use_stays_at_the_source_and_the_rest_moves()
    {
        if (_dest is null) return;
        var tree = Tree();
        var before = Contents(tree);
        var log = new FileOpLog();
        DriveMoveResult result;
        // can be read, so the copy works, but not deleted
        using (new FileStream(Path.Combine(tree, "d2", "f2.bin"), FileMode.Open, FileAccess.Read, FileShare.Read))
            result = FastCopy.Move([tree], _dest, log, isSsd: Ssd);

        Assert.Equal([0], result.ForShell);
        Assert.Equal(@"d2\f2.bin", Assert.Single(Contents(tree)).Key);
        AssertEachInOnePlace(before, tree, Path.Combine(_dest, "Tree"));
        Assert.Equal(59, log.Created(FileOpKind.Move).Count);
    }

    // the shell merges the rest into the folder that is there by now, without asking
    [Fact]
    public async Task What_was_in_use_is_moved_by_the_shell_once_it_is_free()
    {
        if (_dest is null) return;
        var tree = Tree();
        var before = Contents(tree);
        var log = new FileOpLog();
        using var held = new FileStream(Path.Combine(tree, "d2", "f2.bin"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var move = FileOperations.MoveAsync([await ParseAsync(tree)], await ParseAsync(_dest), IntPtr.Zero, log,
            new Sync(p => { if (p.Finished) held.Dispose(); }));

        Assert.Equal(FileOpResult.Succeeded, await move.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(before, Contents(Path.Combine(_dest, "Tree")));
        Assert.False(Directory.Exists(tree));

        await UndoService.RecordOf(log, FileOpKind.Move, "Move")!.RevertAsync(IntPtr.Zero).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(before, Contents(tree));
    }

    [Fact]
    public void A_file_nobody_may_read_sends_the_untouched_item_to_the_shell()
    {
        if (_dest is null) return;
        var tree = Tree();
        var before = Contents(tree);
        DriveMoveResult result;
        using (new FileStream(Path.Combine(tree, "d2", "f2.bin"), FileMode.Open, FileAccess.Read, FileShare.None))
            result = FastCopy.Move([tree], _dest, new FileOpLog(), isSsd: Ssd);

        Assert.Equal([0], result.ForShell);
        Assert.Equal(before, Contents(tree));
        Assert.Empty(Directory.GetFileSystemEntries(_dest));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_file_changed_during_the_move_stays_with_its_new_content(bool sameSizeAndDate)
    {
        if (_dest is null) return;
        var tree = Tree();
        var file = Path.Combine(tree, "d3", "f3.bin");
        var date = File.GetLastWriteTimeUtc(file);
        var changed = File.ReadAllBytes(file);
        changed[7] ^= 1;
        if (!sameSizeAndDate) changed = [.. changed, 1, 2, 3];
        var log = new FileOpLog();
        var done = false;

        var result = FastCopy.Move([tree], _dest, log, new Sync(p =>
        {
            if (done || p.Stage != CopyStage.Checking) return;
            done = true;
            File.WriteAllBytes(file, changed);
            if (sameSizeAndDate) File.SetLastWriteTimeUtc(file, date);
        }), isSsd: Ssd);

        Assert.Equal((0, false, 1), (result.ForShell.Count, result.Cancelled, result.Changed));
        Assert.Equal(changed, File.ReadAllBytes(file));
        Assert.Single(Contents(tree));
        Assert.False(File.Exists(Path.Combine(_dest, "Tree", "d3", "f3.bin")));
        Assert.Equal(59, Contents(Path.Combine(_dest, "Tree")).Count);
        Assert.Equal((file, FileOpLog.ChangedWhileMoving), (Assert.Single(log.Failures).Source, log.Failures[0].HResult));
    }

    [Fact]
    public void A_copy_someone_edited_and_a_file_that_appeared_are_never_deleted()
    {
        if (_dest is null) return;
        var tree = Tree();
        var copy = Path.Combine(_dest, "Tree", "d3", "f3.bin");
        var late = Path.Combine(tree, "d0", "late.txt");
        var done = false;

        var result = FastCopy.Move([tree], _dest, new FileOpLog(), new Sync(p =>
        {
            if (done || p.Stage != CopyStage.Checking) return;
            done = true;
            File.WriteAllText(copy, "edited");
            File.WriteAllText(late, "late");
        }), isSsd: Ssd);

        Assert.Equal(1, result.Changed);
        Assert.Equal("edited", File.ReadAllText(copy));
        Assert.True(File.Exists(Path.Combine(tree, "d3", "f3.bin")));
        Assert.Equal("late", File.ReadAllText(late));
    }

    [Fact]
    public void One_volume_big_files_a_name_clash_and_system_folders_go_to_the_shell()
    {
        if (_dest is null) return;
        var tree = Tree(4);
        Assert.Equal([0], FastCopy.Move([tree], Directory.CreateDirectory(Path.Combine(_root, "to")).FullName, null, isSsd: Ssd).ForShell);

        var big = Path.Combine(_root, "big.bin");
        File.WriteAllBytes(big, new byte[(1 << 20) + 1]);
        Assert.Equal([0], FastCopy.Move([big], _dest, null, isSsd: Ssd).ForShell);

        var special = Directory.CreateDirectory(Path.Combine(_root, "Special"));
        special.Attributes |= FileAttributes.ReadOnly;
        Assert.Equal([0], FastCopy.Move([special.FullName], _dest, null, isSsd: Ssd).ForShell);
        special.Attributes = FileAttributes.Directory;
        Assert.Empty(Directory.GetFileSystemEntries(_dest));

        File.WriteAllText(Path.Combine(_dest, "Tree"), "taken");
        Assert.Equal([0], FastCopy.Move([tree], _dest, null, isSsd: Ssd).ForShell);
        Assert.Equal(4, Contents(tree).Count);
    }
}
