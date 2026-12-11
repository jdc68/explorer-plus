using ExplorerPlus.App.Services;
using ExplorerPlus.Core.Shell;
using ExplorerPlus.Core.Threading;

namespace ExplorerPlus.Core.Tests;

public class FastMoveTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("epp-fastmove-").FullName;
    private string? _other;

    public void Dispose()
    {
        Directory.Delete(_root, true);
        if (_other is not null) Directory.Delete(_other, true);
    }

    private static Task<Pidl> ParseAsync(string path) => StaWorkerPool.General.Run(() => ShellNative.Parse(path));

    private string Folder(params string[] parts) => Directory.CreateDirectory(Path.Combine([_root, .. parts])).FullName;

    private string File1(string folder, string name, string text = "x")
    {
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, text);
        return path;
    }

    private string? OtherVolumeFolder()
    {
        var mine = FastMove.VolumeOf(_root);
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady && d.AvailableFreeSpace > 100_000_000))
        {
            if (string.Equals(FastMove.VolumeOf(drive.RootDirectory.FullName), mine, StringComparison.OrdinalIgnoreCase)) continue;
            try { return _other = Directory.CreateDirectory(Path.Combine(drive.RootDirectory.FullName, "epp-fastmove-" + Guid.NewGuid().ToString("N")[..8])).FullName; }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
        }
        return null;
    }

    [Fact]
    public void Files_and_folders_in_one_volume_are_renamed_into_the_folder()
    {
        var from = Folder("from");
        var dest = Folder("dest");
        var file = File1(from, "a.txt", "alpha");
        var dir = Folder("from", "Photos", "inner");
        File1(dir, "b.txt", "beta");

        var log = new FileOpLog();
        var moved = FastMove.Run([file, Path.Combine(from, "Photos")], dest, log);

        Assert.Equal([0, 1], moved);
        Assert.False(File.Exists(file));
        Assert.False(Directory.Exists(Path.Combine(from, "Photos")));
        Assert.Equal("alpha", File.ReadAllText(Path.Combine(dest, "a.txt")));
        Assert.Equal("beta", File.ReadAllText(Path.Combine(dest, "Photos", "inner", "b.txt")));
        Assert.Equal(2, log.TopLevel(FileOpKind.Move).Count);
    }

    [Fact]
    public void A_name_that_exists_sends_the_whole_batch_to_the_shell()
    {
        var from = Folder("from");
        var dest = Folder("dest");
        var a = File1(from, "a.txt");
        var b = File1(from, "b.txt", "new");
        File1(dest, "b.txt", "old");

        Assert.Empty(FastMove.Run([a, b], dest, new FileOpLog()));

        Assert.True(File.Exists(a));
        Assert.Equal("new", File.ReadAllText(b));
        Assert.Equal("old", File.ReadAllText(Path.Combine(dest, "b.txt")));
        Assert.False(File.Exists(Path.Combine(dest, "a.txt")));
    }

    [Fact]
    public void Two_sources_with_one_name_and_a_missing_source_are_not_taken()
    {
        var dest = Folder("dest");
        var a = File1(Folder("one"), "same.txt");
        var b = File1(Folder("two"), "same.txt");

        Assert.Empty(FastMove.Run([a, b], dest, null));
        Assert.Empty(FastMove.Run([a, Path.Combine(_root, "none.txt")], dest, null));
        Assert.True(File.Exists(a));
        Assert.True(File.Exists(b));
    }

    [Fact]
    public void A_folder_is_not_moved_into_itself_or_below_itself()
    {
        var folder = Folder("top");
        var below = Folder("top", "below");

        Assert.Empty(FastMove.Run([folder], folder, null));
        Assert.Empty(FastMove.Run([folder], below, null));
        Assert.True(Directory.Exists(below));
    }

    [Fact]
    public void Another_volume_is_not_taken()
    {
        var other = OtherVolumeFolder();
        if (other is null) return;
        var file = File1(Folder("from"), "a.txt");

        Assert.Empty(FastMove.Run([file], other, null));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task Another_volume_still_moves_through_the_shell()
    {
        var other = OtherVolumeFolder();
        if (other is null) return;
        var file = File1(Folder("from"), "a.txt", "far");

        var result = await FileOperations.MoveAsync([await ParseAsync(file)], await ParseAsync(other), IntPtr.Zero, new FileOpLog());

        Assert.Equal(FileOpResult.Succeeded, result);
        Assert.Equal("far", File.ReadAllText(Path.Combine(other, "a.txt")));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void A_failure_part_way_puts_back_what_was_moved()
    {
        var from = Folder("from");
        var dest = Folder("dest");
        var a = File1(from, "a.txt");
        var b = File1(from, "b.txt");
        var c = File1(from, "c.txt");
        var log = new FileOpLog();

        using (new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Empty(FastMove.Run([a, b, c], dest, log));

        Assert.True(File.Exists(a));
        Assert.True(File.Exists(b));
        Assert.True(File.Exists(c));
        Assert.Empty(Directory.GetFileSystemEntries(dest));
        Assert.Empty(log.TopLevel(FileOpKind.Move));
    }

    [Fact]
    public async Task Move_through_the_operation_logs_it_and_undo_and_redo_work()
    {
        var from = Folder("from");
        var dest = Folder("dest");
        var file = File1(from, "a.txt", "alpha");
        var dir = Folder("from", "Docs");
        File1(dir, "b.txt", "beta");
        var log = new FileOpLog();
        var progress = new List<double>();
        log.Progress += progress.Add;

        var result = await FileOperations.MoveAsync([await ParseAsync(file), await ParseAsync(dir)], await ParseAsync(dest), IntPtr.Zero, log);

        Assert.Equal(FileOpResult.Succeeded, result);
        Assert.Equal("alpha", File.ReadAllText(Path.Combine(dest, "a.txt")));
        Assert.True(File.Exists(Path.Combine(dest, "Docs", "b.txt")));
        Assert.Equal([0.5, 1.0], progress);

        UndoService.PushFrom(log, FileOpKind.Move, "Move");
        Assert.True(await UndoService.UndoAsync(IntPtr.Zero));
        Assert.Equal("alpha", File.ReadAllText(file));
        Assert.True(File.Exists(Path.Combine(dir, "b.txt")));
        Assert.Empty(Directory.GetFileSystemEntries(dest));

        Assert.True(await UndoService.RedoAsync(IntPtr.Zero));
        Assert.Equal("alpha", File.ReadAllText(Path.Combine(dest, "a.txt")));
        Assert.True(File.Exists(Path.Combine(dest, "Docs", "b.txt")));
        Assert.False(File.Exists(file));

        Assert.True(await UndoService.UndoAsync(IntPtr.Zero));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void Volume_of_a_path_is_the_same_inside_one_volume_and_unknown_for_nothing()
    {
        Assert.NotNull(FastMove.VolumeOf(_root));
        Assert.Equal(FastMove.VolumeOf(_root), FastMove.VolumeOf(Folder("a", "b")));
        Assert.Null(FastMove.VolumeOf(@"\\no-such-host-epp\share\x"));
    }
}
