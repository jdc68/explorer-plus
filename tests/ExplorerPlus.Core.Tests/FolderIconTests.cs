using System.IO;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.Core.Tests;

public class FolderIconTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ep-foldericon-" + Guid.NewGuid().ToString("N"));

    public FolderIconTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var d in Directory.EnumerateDirectories(_root)) File.SetAttributes(d, FileAttributes.Directory);
        foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_root, true);
    }

    // the app draws only what has the plain folder's index, so plain folders must share it and custom ones must not
    [Fact]
    public void Plain_folders_share_the_cached_folder_index_and_custom_ones_do_not()
    {
        var folder = ShellInfoCache.Get("", true).IconIndex;
        Assert.Equal(folder, ShellInfoCache.CachedFolderIconIndex);

        var plain = Directory.CreateDirectory(Path.Combine(_root, "Plain")).FullName;
        var readOnly = Directory.CreateDirectory(Path.Combine(_root, "Read only")).FullName;
        File.SetAttributes(readOnly, FileAttributes.Directory | FileAttributes.ReadOnly);
        var custom = Directory.CreateDirectory(Path.Combine(_root, "Custom")).FullName;
        var ini = Path.Combine(custom, "desktop.ini");
        File.WriteAllText(ini, "[.ShellClassInfo]\r\nIconResource=C:\\Windows\\System32\\shell32.dll,43\r\n");
        File.SetAttributes(ini, FileAttributes.Hidden | FileAttributes.System);
        File.SetAttributes(custom, FileAttributes.Directory | FileAttributes.ReadOnly);
        var zip = Path.Combine(_root, "a.zip");
        File.WriteAllBytes(zip, [0x50, 0x4B, 0x05, 0x06, .. new byte[18]]);

        Assert.Equal(folder, ShellInfoCache.GetIconIndexForPath(plain));
        Assert.Equal(folder, ShellInfoCache.GetIconIndexForPath(readOnly));
        Assert.NotEqual(folder, ShellInfoCache.GetIconIndexForPath(custom));
        Assert.NotEqual(folder, ShellInfoCache.GetIconIndexForPath(zip));
    }
}
