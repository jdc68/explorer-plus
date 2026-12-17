using ExplorerPlus.Core.Navigation;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.Core.Tests;

public class AddressTextTests
{
    private static ShellLocation Resolve(string name) => ShellLocation.ResolveAsync(name).GetAwaiter().GetResult()!;

    [Fact]
    public void Home_shows_its_name_and_the_name_goes_back_to_it()
    {
        var home = Resolve(ShellLocation.Known.Home);
        Assert.Equal("Home", AddressText.For(home, [home]));
        Assert.Same(home, AddressText.Match("home ", home, [home]));
    }

    [Fact]
    public void Folders_keep_their_path()
    {
        var windows = Resolve(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        var thisPc = Resolve(ShellLocation.Known.ThisPC);
        Assert.Equal(windows.FileSystemPath, AddressText.For(windows, [thisPc, windows]));
        Assert.Null(AddressText.Match(windows.FileSystemPath!, windows, [thisPc, windows]));
    }

    [Fact]
    public void Shell_places_join_the_breadcrumb_and_match_each_part()
    {
        var thisPc = Resolve(ShellLocation.Known.ThisPC);
        var bin = Resolve(ShellLocation.Known.RecycleBin);
        var text = AddressText.For(bin, [thisPc, bin]);
        Assert.Equal($@"{thisPc.DisplayName}\{bin.DisplayName}", text);
        Assert.Same(bin, AddressText.Match(text, bin, [thisPc, bin]));
        Assert.Same(thisPc, AddressText.Match(thisPc.DisplayName + "\\", bin, [thisPc, bin]));
        Assert.Null(AddressText.Match("Elsewhere", bin, [thisPc, bin]));
    }

    [Fact]
    public void A_breadcrumb_of_the_last_folder_is_ignored()
    {
        var thisPc = Resolve(ShellLocation.Known.ThisPC);
        var bin = Resolve(ShellLocation.Known.RecycleBin);
        Assert.Equal(bin.DisplayName, AddressText.For(bin, [thisPc]));
        Assert.Null(AddressText.Match(thisPc.DisplayName, bin, [thisPc]));
    }
}
