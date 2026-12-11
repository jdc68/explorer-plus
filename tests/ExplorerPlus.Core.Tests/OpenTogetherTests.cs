using ExplorerPlus.Core.Shell;
using ExplorerPlus.Core.Threading;
using Microsoft.Win32;

namespace ExplorerPlus.Core.Tests;

public class OpenTogetherTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("epp-open-").FullName;
    private readonly string _ext = ".eppi54" + Guid.NewGuid().ToString("N")[..8];
    private string ProgId => "ExplorerPlusTests" + _ext;
    private bool _registered;

    public void Dispose()
    {
        if (_registered)
        {
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\" + _ext, false);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\" + ProgId, false);
        }
        // a script host may still be closing its script
        for (var i = 0; ; i++)
        {
            try { Directory.Delete(_root, true); return; }
            catch (IOException) when (i < 50) { Thread.Sleep(100); }
            catch (UnauthorizedAccessException) when (i < 50) { Thread.Sleep(100); }
        }
    }

    private static FolderEntry Entry(string? path, bool folder = false, string? name = null) => new()
    {
        Name = name ?? Path.GetFileName(path!),
        DisplayName = name ?? Path.GetFileName(path!),
        Path = path,
        IsFolder = folder,
        TypeName = "",
    };

    private static string? Types(string ext) => ext.ToLowerInvariant() switch
    {
        ".jpg" or ".png" => "Photos",
        ".txt" => "Text",
        _ => null,
    };

    private static string[][] Paths(IReadOnlyList<IReadOnlyList<FolderEntry>> groups) =>
        [.. groups.Select(g => g.Select(e => e.Path ?? e.Name).ToArray())];

    [Fact]
    public void Files_of_one_folder_and_type_go_together_in_their_order()
    {
        var groups = OpenTogether.Group(
            [Entry(@"C:\a\1.jpg"), Entry(@"C:\a\2.txt"), Entry(@"C:\a\3.jpg"), Entry(@"C:\a\4.txt"), Entry(@"C:\a\5.jpg")], Types);

        Assert.Equal([[@"C:\a\1.jpg", @"C:\a\3.jpg", @"C:\a\5.jpg"], [@"C:\a\2.txt", @"C:\a\4.txt"]], Paths(groups));
    }

    [Fact]
    public void Types_with_one_program_join_and_types_without_one_go_by_extension()
    {
        var groups = OpenTogether.Group(
        [
            Entry(@"C:\a\1.jpg"), Entry(@"C:\a\2.PNG"), Entry(@"C:\a\x.aaa"), Entry(@"C:\a\y.bbb"), Entry(@"C:\a\z.AAA"),
            Entry(@"C:\a\noext"), Entry(@"C:\a\other"),
        ], Types);

        Assert.Equal(
            [[@"C:\a\1.jpg", @"C:\a\2.PNG"], [@"C:\a\x.aaa", @"C:\a\z.AAA"], [@"C:\a\y.bbb"], [@"C:\a\noext", @"C:\a\other"]],
            Paths(groups));
    }

    [Fact]
    public void Files_of_different_folders_never_join()
    {
        var groups = OpenTogether.Group(
            [Entry(@"C:\a\1.txt"), Entry(@"C:\b\1.txt"), Entry(@"C:\A\2.txt"), Entry(@"C:\a\sub\3.txt"), Entry(@"D:\a\4.txt")], Types);

        Assert.Equal([[@"C:\a\1.txt", @"C:\A\2.txt"], [@"C:\b\1.txt"], [@"C:\a\sub\3.txt"], [@"D:\a\4.txt"]], Paths(groups));
    }

    [Fact]
    public void Folders_shortcuts_and_virtual_items_open_one_by_one()
    {
        var groups = OpenTogether.Group(
        [
            Entry(@"C:\a\f1", folder: true), Entry(@"C:\a\f2", folder: true),
            Entry(@"C:\a\1.lnk"), Entry(@"C:\a\2.LNK"), Entry(@"C:\a\3.url"), Entry(@"C:\a\4.url"),
            Entry(null, name: "in.txt"), Entry(null, name: "zip.txt"),
            Entry(@"C:\x.txt"), Entry(@"C:\y.txt"),
        ], Types);

        Assert.Equal(
        [
            [@"C:\a\f1"], [@"C:\a\f2"], [@"C:\a\1.lnk"], [@"C:\a\2.LNK"], [@"C:\a\3.url"], [@"C:\a\4.url"],
            ["in.txt"], ["zip.txt"], [@"C:\x.txt", @"C:\y.txt"],
        ], Paths(groups));
    }

    [Fact]
    public void A_lone_file_is_a_group_of_one()
    {
        Assert.Equal([[@"C:\a\1.txt"]], Paths(OpenTogether.Group([Entry(@"C:\a\1.txt")], Types)));
        Assert.Empty(OpenTogether.Group([], Types));
    }

    [Fact]
    public async Task Text_files_get_one_default_verb_for_one_and_for_several()
    {
        var files = MakeFiles(".txt", 3);

        var (one, several) = await StaWorkerPool.General.Run(() =>
            (ShellContextMenu.DefaultVerbOf([ShellNative.Parse(files[0])], _root),
             ShellContextMenu.DefaultVerbOf([.. files.Select(ShellNative.Parse)], _root)));

        Assert.NotNull(one);
        Assert.Equal(one, several, StringComparer.OrdinalIgnoreCase);
        Assert.NotNull(Associations.ProgIdOf(".txt"));
    }

    [Fact]
    public async Task A_type_without_a_program_offers_no_default_for_several()
    {
        var files = MakeFiles(".eppi54none", 2);

        var several = await StaWorkerPool.General.Run(() =>
            ShellContextMenu.DefaultVerbOf([.. files.Select(ShellNative.Parse)], _root));

        Assert.Null(several);
        Assert.Null(Associations.ProgIdOf(".eppi54none"));
        Assert.Null(Associations.ProgIdOf(""));
    }

    [Fact]
    public async Task Three_files_of_a_type_open_in_one_call()
    {
        Register();
        var files = MakeFiles(_ext, 3);

        var opened = await StaWorkerPool.General.Run(() =>
            ShellContextMenu.InvokeDefault([.. files.Select(ShellNative.Parse)], IntPtr.Zero, _root));

        Assert.Equal(DefaultOpen.Opened, opened);
        Assert.Equal(files, await OpenedAsync(files));
        Assert.Equal(ProgId, Associations.ProgIdOf(_ext));
    }

    [Fact]
    public async Task A_document_verb_is_offered_for_at_most_15_files()
    {
        Register();
        var files = MakeFiles(_ext, 16);

        var (fifteen, sixteen, opened) = await StaWorkerPool.General.Run(() =>
        (
            ShellContextMenu.DefaultVerbOf([.. files.Take(15).Select(ShellNative.Parse)], _root),
            ShellContextMenu.DefaultVerbOf([.. files.Select(ShellNative.Parse)], _root),
            ShellContextMenu.InvokeDefault([.. files.Select(ShellNative.Parse)], IntPtr.Zero, _root)
        ));

        Assert.Equal("open", fifteen);
        Assert.Null(sixteen);
        Assert.Equal(DefaultOpen.NotJoined, opened);
        await Task.Delay(500);
        Assert.Empty(Directory.GetFiles(_root, "*.opened"));
    }

    [Fact]
    public async Task A_player_verb_is_offered_for_many_files_and_a_single_verb_for_one()
    {
        Register("Player");
        var files = MakeFiles(_ext, 20);
        var player = await StaWorkerPool.General.Run(() => ShellContextMenu.DefaultVerbOf([.. files.Select(ShellNative.Parse)], _root));

        using (var verb = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + ProgId + @"\shell\open")) verb.SetValue("MultiSelectModel", "Single");
        var other = MakeFiles(_ext, 2, Directory.CreateDirectory(Path.Combine(_root, "single")).FullName);
        var (one, two) = await StaWorkerPool.General.Run(() =>
            (ShellContextMenu.DefaultVerbOf([ShellNative.Parse(other[0])], _root),
             ShellContextMenu.DefaultVerbOf([.. other.Select(ShellNative.Parse)], _root)));

        Assert.Equal("open", player);
        Assert.Equal("open", one);
        Assert.Null(two);
    }

    [Fact]
    public async Task Opening_files_joins_what_it_can_and_opens_the_rest_one_by_one()
    {
        Register();
        var together = MakeFiles(_ext, 3);
        var elsewhere = MakeFiles(_ext, 1, Directory.CreateDirectory(Path.Combine(_root, "b")).FullName);
        var many = MakeFiles(_ext, 16, Directory.CreateDirectory(Path.Combine(_root, "many")).FullName);
        List<string> all = [.. together, .. elsewhere, .. many];

        await ShellLauncher.OpenFilesAsync([.. all.Select(p => Entry(p))], IntPtr.Zero);

        Assert.Equal(all.Order(), (await OpenedAsync(all)).Order());
    }

    // a type of the test's own whose verb runs a windowless script that marks the file it got
    private void Register(string? multiSelectModel = null)
    {
        var script = Path.Combine(_root, "mark.js");
        File.WriteAllText(script,
            "try { var fso = new ActiveXObject('Scripting.FileSystemObject');" +
            " for (var i = 0; i < WScript.Arguments.length; i++) fso.CreateTextFile(WScript.Arguments(i) + '.opened', true).Close(); } catch (e) {}");
        _registered = true;
        using (var ext = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + _ext)) ext.SetValue("", ProgId);
        using var verb = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + ProgId + @"\shell\open");
        if (multiSelectModel is not null) verb.SetValue("MultiSelectModel", multiSelectModel);
        using var command = verb.CreateSubKey("command");
        var wscript = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "wscript.exe");
        command.SetValue("", $"\"{wscript}\" //B //Nologo \"{script}\" \"%1\"");
    }

    private static async Task<List<string>> OpenedAsync(List<string> files)
    {
        for (var i = 0; i < 150 && !files.All(f => File.Exists(f + ".opened")); i++) await Task.Delay(100);
        return [.. files.Where(f => File.Exists(f + ".opened"))];
    }

    private List<string> MakeFiles(string ext, int count, string? folder = null)
    {
        folder ??= _root;
        var files = Enumerable.Range(1, count).Select(i => Path.Combine(folder, $"f{i}{ext}")).ToList();
        foreach (var f in files) File.WriteAllText(f, "x");
        return files;
    }
}
