using System.IO;
using System.IO.Compression;
using ExplorerPlus.Core.Navigation;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.Core.Tests;

public class TakeoverRulesTests
{
    private static ShellLocation Resolve(string name) => ShellLocation.FromParsingNameAsync(name).GetAwaiter().GetResult()!;

    [Fact]
    public void Folders_are_taken_with_their_selection()
    {
        var dir = Directory.CreateTempSubdirectory("ep-takeover, ").FullName;
        try
        {
            var file = Path.Combine(dir, "a, b.txt");
            File.WriteAllText(file, "x");
            var folder = Resolve(dir);
            Assert.Equal([dir], TakeoverRules.ArgumentsFor(folder, null)!);

            var args = TakeoverRules.ArgumentsFor(folder, file)!;
            var parsed = ExplorerCommandLine.Parse(args);
            Assert.Equal(file, parsed.SelectPath);
            Assert.Empty(parsed.Paths);

            Assert.Equal([dir], TakeoverRules.ArgumentsFor(folder, @"C:\Windows\notepad.exe")!);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_drive_is_taken_and_so_is_a_folder_selected_in_it()
    {
        Assert.Equal([@"C:\"], TakeoverRules.ArgumentsFor(Resolve(@"C:\"), null)!);
        Assert.Equal([@"/select,C:\Windows"], TakeoverRules.ArgumentsFor(Resolve(@"C:\"), @"C:\Windows")!);
    }

    [Theory]
    [InlineData(@"E:\folder", @"E:\", true)]
    [InlineData(@"E:\folder\", @"E:\", true)]
    [InlineData(@"E:\a\b", @"E:\A\", true)]
    [InlineData(@"\\server\share\folder", @"\\server\share\", true)]
    [InlineData(@"E:\a\b", @"E:\", false)]
    [InlineData(@"E:\", @"E:\", false)]
    public void An_item_is_directly_in_its_folder_even_at_a_root(string item, string folder, bool expected) =>
        Assert.Equal(expected, TakeoverRules.IsDirectlyIn(item, folder));

    [Theory]
    [InlineData(ShellLocation.Known.ThisPC, ShellLocation.Known.ThisPC)]
    [InlineData(ShellLocation.Known.RecycleBin, ShellLocation.Known.RecycleBin)]
    [InlineData(ShellLocation.Known.Home, ShellLocation.Known.Home)]
    public void This_PC_Home_and_the_Recycle_Bin_are_taken(string opened, string expected) =>
        Assert.Equal([expected], TakeoverRules.ArgumentsFor(Resolve(opened), null)!);

    [Fact]
    public void Quick_access_opens_Home()
    {
        var quickAccess = new ShellLocation { Pidl = Pidl.Desktop, DisplayName = "Quick access", ParsingName = ShellLocation.Known.QuickAccess };
        Assert.Equal([ShellLocation.Known.Home], TakeoverRules.ArgumentsFor(quickAccess, null)!);
    }

    [Theory]
    [InlineData(ShellLocation.Known.ControlPanel)]
    [InlineData(ShellLocation.Known.Network)]
    [InlineData("shell:Libraries")]
    [InlineData("shell:DocumentsLibrary")]
    public void Other_virtual_folders_stay_with_File_Explorer(string opened) =>
        Assert.Null(TakeoverRules.ArgumentsFor(Resolve(opened), null));

    [Fact]
    public void Zip_files_stay_with_File_Explorer()
    {
        var dir = Directory.CreateTempSubdirectory("ep-takeover-").FullName;
        try
        {
            var zip = Path.Combine(dir, "z.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create)) archive.CreateEntry("a.txt");
            Assert.Null(TakeoverRules.ArgumentsFor(Resolve(zip), null));
        }
        finally { Directory.Delete(dir, true); }
    }
}
