using ExplorerPlus.Core.Shell;
using ExplorerPlus.Indexing;
using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Tests;

public class CrumbDropTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("epp-crumb-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private static ShellLocation Folder(string path) => new()
    {
        Pidl = Pidl.Desktop,
        DisplayName = Path.GetFileName(path.TrimEnd('\\')),
        ParsingName = path,
        FileSystemPath = path,
        Attributes = SFGAO.FOLDER | SFGAO.FILESYSTEM,
    };

    private string Child(string relative) => Path.Combine(_root, relative);

    [Fact]
    public async Task A_parent_segment_takes_items_from_below_it()
    {
        var copy = Directory.CreateDirectory(Child("New folder - Copy")).FullName;
        var file = Path.Combine(copy, "a.txt");
        File.WriteAllText(file, "a");
        var parent = await ShellLocation.ResolveAsync(_root);

        Assert.NotNull(parent);
        Assert.True(ShellDragDrop.CrumbAcceptsDrop(parent, [file]));
    }

    [Fact]
    public async Task The_items_own_folder_refuses()
    {
        var copy = Directory.CreateDirectory(Child("New folder - Copy")).FullName;
        var file = Path.Combine(copy, "a.txt");
        File.WriteAllText(file, "a");
        var own = await ShellLocation.ResolveAsync(copy);

        Assert.NotNull(own);
        Assert.False(ShellDragDrop.CrumbAcceptsDrop(own, [file]));
        Assert.False(ShellDragDrop.CrumbAcceptsDrop(Folder(copy.ToUpperInvariant() + "\\"), [file]));
        // one of them already there is enough
        Assert.False(ShellDragDrop.CrumbAcceptsDrop(own, [Child("b.txt"), file]));
    }

    [Fact]
    public void A_folder_refuses_itself_and_the_segments_below_it()
    {
        var dragged = Child("Projects");
        Assert.False(ShellDragDrop.CrumbAcceptsDrop(Folder(dragged), [dragged]));
        Assert.False(ShellDragDrop.CrumbAcceptsDrop(Folder(Path.Combine(dragged, "Inner")), [dragged + "\\"]));
        Assert.True(ShellDragDrop.CrumbAcceptsDrop(Folder(Child("Projects2")), [dragged]));
    }

    [Fact]
    public void A_drive_root_refuses_its_own_files_only()
    {
        Assert.False(ShellDragDrop.CrumbAcceptsDrop(Folder(@"C:\"), [@"C:\a.txt"]));
        Assert.True(ShellDragDrop.CrumbAcceptsDrop(Folder(@"C:\"), [@"C:\Users\a.txt"]));
        Assert.True(ShellDragDrop.CrumbAcceptsDrop(Folder(@"C:\Users"), [@"C:\a.txt"]));
    }

    [Fact]
    public void Drags_from_other_apps_are_left_to_the_shell()
    {
        Assert.True(ShellDragDrop.CrumbAcceptsDrop(Folder(_root), null));
    }

    [Fact]
    public async Task Virtual_folders_are_left_to_the_shell()
    {
        var thisPc = await ShellLocation.ResolveAsync(ShellLocation.Known.ThisPC);
        var bin = await ShellLocation.ResolveAsync(ShellLocation.Known.RecycleBin);

        Assert.NotNull(thisPc);
        Assert.NotNull(bin);
        Assert.True(ShellDragDrop.CrumbAcceptsDrop(thisPc, [Child("a.txt")]));
        Assert.True(ShellDragDrop.CrumbAcceptsDrop(bin, [Child("a.txt")]));
    }

    [Fact]
    public void Non_folders_and_app_made_lists_refuse()
    {
        var refused = new[]
        {
            new ShellLocation { Pidl = Pidl.Desktop, DisplayName = "a.zip", ParsingName = Child("a.zip"), FileSystemPath = Child("a.zip"), Attributes = SFGAO.FILESYSTEM | SFGAO.STREAM },
            new ShellLocation { Pidl = Pidl.Desktop, DisplayName = "s", ParsingName = "search-ms:", Attributes = SFGAO.FOLDER, SearchQuery = "a", SearchScope = Folder(_root) },
            new ShellLocation { Pidl = Pidl.Desktop, DisplayName = "s", ParsingName = "explorerplus-search:", Attributes = SFGAO.FOLDER, IndexResults = new IndexSearchInfo() },
            new ShellLocation { Pidl = Pidl.Desktop, DisplayName = "t", ParsingName = "explorerplus-tag:", Attributes = SFGAO.FOLDER, Tag = "red" },
            new ShellLocation { Pidl = Pidl.Desktop, DisplayName = "d", ParsingName = "explorerplus-dupes:", Attributes = SFGAO.FOLDER, DuplicatesIn = _root },
            new ShellLocation { Pidl = Pidl.Desktop, DisplayName = "r", ParsingName = "explorerplus-recent:", Attributes = SFGAO.FOLDER, RecentSpan = RecentSpan.Today },
            new ShellLocation { Pidl = Pidl.Desktop, DisplayName = "f", ParsingName = "explorerplus-flat:", Attributes = SFGAO.FOLDER, FlatKind = "", FileSystemPath = _root },
            new ShellLocation { Pidl = Pidl.Desktop, DisplayName = "c", ParsingName = "explorerplus-cleanup:", Attributes = SFGAO.FOLDER, Cleanup = new CleanupQuery(CleanupKind.Largest) },
        };

        foreach (var segment in refused)
        {
            Assert.False(ShellDragDrop.CrumbAcceptsDrop(segment, [Path.Combine(Path.GetTempPath(), "elsewhere", "a.txt")]));
            Assert.False(ShellDragDrop.CrumbAcceptsDrop(segment, null));
        }
    }
}
