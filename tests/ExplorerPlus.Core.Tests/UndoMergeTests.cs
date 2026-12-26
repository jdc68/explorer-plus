using ExplorerPlus.App.Services;
using ExplorerPlus.Core.Shell;
using ExplorerPlus.Core.Threading;
using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Tests;

public class UndoMergeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("epp-undomerge-").FullName;
    private readonly string _from, _dest;
    private readonly List<Pidl> _bin = [];

    public UndoMergeTests()
    {
        _from = Path.Combine(_root, "from");
        _dest = Path.Combine(_root, "dest");
        Write(@"from\Docs\new.txt", "new");
        Write(@"from\Docs\sub\deep.txt", "deep");
        Write(@"from\Docs\fresh\inner.txt", "inner");
        Write(@"dest\Docs\mine.txt", "mine");
        Write(@"dest\Docs\sub\mine too.txt", "mine too");
    }

    public void Dispose()
    {
        // only the items these tests recycled
        foreach (var item in _bin)
        {
            using var native = item.ToNative();
            if (ShellNative.GetName(native.Ptr, SIGDN.FILESYSPATH) is not { } path || !Path.GetFileName(path).StartsWith("$R", StringComparison.OrdinalIgnoreCase)) continue;
            if (Directory.Exists(path)) Directory.Delete(path, true);
            else File.Delete(path);
            File.Delete(Path.Combine(Path.GetDirectoryName(path)!, "$I" + Path.GetFileName(path)[2..]));
        }
        Directory.Delete(_root, true);
    }

    private void Write(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private string Read(string relative) => File.ReadAllText(Path.Combine(_root, relative));

    private string[] Files(string folder) =>
        Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f)).Order(StringComparer.Ordinal).ToArray();

    private static Task<Pidl> ParseAsync(string path) => StaWorkerPool.General.Run(() => ShellNative.Parse(path));

    // as the app does it, but without the shell's questions
    private async Task<FileOpLog> RunAsync(bool move, params string[] names)
    {
        var items = await Task.WhenAll(names.Select(n => ParseAsync(Path.Combine(_from, n))));
        var folder = await ParseAsync(_dest);
        var log = new FileOpLog();
        Assert.Equal(FileOpResult.Succeeded, await FileOperations.Run(IntPtr.Zero, log, FOF.NOCONFIRMATION | FOF.NOCONFIRMMKDIR, (op, keep) =>
        {
            var dest = keep.Add(ShellNative.CreateItem(folder));
            var array = keep.Add(ShellItemArray.Create(items));
            Assert.Equal(0, move ? op.MoveItems(array.Ptr, dest) : op.CopyItems(array.Ptr, dest));
        }));
        return log;
    }

    private async Task<UndoRecord?> UndoAsync(FileOpLog log, FileOpKind kind)
    {
        if (UndoService.RecordOf(log, kind, "Test") is not { } record) return null;
        var redo = await record.RevertAsync(IntPtr.Zero);
        if (redo is RecycledRecord r) _bin.AddRange(r.BinItems);
        return redo;
    }

    [Fact]
    public async Task Undo_of_a_copy_that_merged_keeps_what_was_there()
    {
        var log = await RunAsync(false, "Docs");
        Assert.Equal([@"Docs\fresh\inner.txt", @"Docs\mine.txt", @"Docs\new.txt", @"Docs\sub\deep.txt", @"Docs\sub\mine too.txt"], Files(_dest));

        Assert.NotNull(await UndoAsync(log, FileOpKind.Copy));

        Assert.Equal([@"Docs\mine.txt", @"Docs\sub\mine too.txt"], Files(_dest));
        Assert.False(Directory.Exists(Path.Combine(_dest, "Docs", "fresh")));
        Assert.Equal(3, Files(_from).Length);
    }

    [Fact]
    public async Task Undo_of_a_copy_that_replaced_a_file_leaves_the_file_there()
    {
        Write(@"from\a.txt", "new a");
        Write(@"dest\a.txt", "old a");
        Write(@"from\b.txt", "b");
        var log = await RunAsync(false, "a.txt", "b.txt");
        Assert.Equal("new a", Read(@"dest\a.txt"));

        await UndoAsync(log, FileOpKind.Copy);

        Assert.Equal("new a", Read(@"dest\a.txt"));
        Assert.False(File.Exists(Path.Combine(_dest, "b.txt")));
    }

    [Fact]
    public async Task Undo_of_a_copy_that_only_replaced_does_nothing()
    {
        Write(@"from\a.txt", "new a");
        Write(@"dest\a.txt", "old a");
        Assert.Null(await UndoAsync(await RunAsync(false, "a.txt"), FileOpKind.Copy));
        Assert.True(File.Exists(Path.Combine(_dest, "a.txt")));
    }

    [Fact]
    public async Task Undo_of_a_merge_keeps_a_file_replaced_deep_inside()
    {
        Write(@"dest\Docs\sub\deep.txt", "old deep");
        var log = await RunAsync(false, "Docs");

        await UndoAsync(log, FileOpKind.Copy);

        Assert.Equal([@"Docs\mine.txt", @"Docs\sub\deep.txt", @"Docs\sub\mine too.txt"], Files(_dest));
    }

    [Fact]
    public async Task Undo_of_a_move_that_merged_takes_back_only_what_was_moved()
    {
        var before = Files(_from);
        var log = await RunAsync(true, "Docs");
        Assert.False(Directory.Exists(Path.Combine(_from, "Docs")));

        var redo = await UndoAsync(log, FileOpKind.Move);

        Assert.NotNull(redo);
        Assert.Equal([@"Docs\mine.txt", @"Docs\sub\mine too.txt"], Files(_dest));
        Assert.Equal(before, Files(_from));

        Assert.NotNull(await redo.RevertAsync(IntPtr.Zero));
        Assert.Equal(5, Files(_dest).Length);
        Assert.Empty(Files(_from));
    }

    [Fact]
    public async Task Undo_of_a_move_that_replaced_leaves_the_file_there()
    {
        Write(@"dest\Docs\new.txt", "old");
        var log = await RunAsync(true, "Docs");

        await UndoAsync(log, FileOpKind.Move);

        Assert.Equal("new", Read(@"dest\Docs\new.txt"));
        Assert.Equal([@"Docs\fresh\inner.txt", @"Docs\sub\deep.txt"], Files(_from));
    }

    [Fact]
    public async Task Two_sources_with_one_name_are_both_undone()
    {
        Write(@"from\one\Same\x.txt", "1");
        Write(@"from\two\Same\x.txt", "2");
        var log = await RunAsync(false, @"one\Same", @"two\Same");
        Assert.True(File.Exists(Path.Combine(_dest, "Same", "x.txt")));

        await UndoAsync(log, FileOpKind.Copy);

        Assert.False(Directory.Exists(Path.Combine(_dest, "Same")));
        Assert.True(File.Exists(Path.Combine(_dest, "Docs", "mine.txt")));
    }

    [Fact]
    public async Task Undo_of_a_copy_out_of_a_zip_keeps_the_file_it_replaced()
    {
        Write(@"zipped\a.txt", "zip a");
        Write(@"zipped\c.txt", "zip c");
        Write(@"dest\a.txt", "old a");
        System.IO.Compression.ZipFile.CreateFromDirectory(Path.Combine(_root, "zipped"), Path.Combine(_from, "files.zip"));

        var log = await RunAsync(false, @"files.zip\a.txt", @"files.zip\c.txt");
        Assert.Equal("zip a", Read(@"dest\a.txt"));
        await UndoAsync(log, FileOpKind.Copy);

        Assert.True(File.Exists(Path.Combine(_dest, "a.txt")));
        Assert.False(File.Exists(Path.Combine(_dest, "c.txt")));
    }
}
