using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Shell;

public static class ShellNotify
{
    public static void Created(string path, bool isFolder) => Send(isFolder ? SHCNE.MKDIR : SHCNE.CREATE, path);

    public static void Deleted(string path, bool isFolder) => Send(isFolder ? SHCNE.RMDIR : SHCNE.DELETE, path);

    public static void Renamed(string from, string to, bool isFolder) => Send(isFolder ? SHCNE.RENAMEFOLDER : SHCNE.RENAMEITEM, from, to);

    public static void UpdateDir(string folder) => Send(SHCNE.UPDATEDIR, folder);

    // the bin is virtual, so it is told by PIDL; STA only
    public static void RecycleBinChanged()
    {
        if (ShellNative.TryParse(ShellLocation.Known.RecycleBin) is { } bin)
        {
            using var native = bin.ToNative();
            Shell32.SHChangeNotify((int)SHCNE.UPDATEDIR, SHCNF.IDLIST | SHCNF.FLUSHNOWAIT, native.Ptr, IntPtr.Zero);
        }
        Shell32.SHUpdateRecycleBinIcon();
    }

    private static void Send(SHCNE kind, string path1, string? path2 = null) =>
        Shell32.SHChangeNotifyPath((int)kind, SHCNF.PATHW | SHCNF.FLUSHNOWAIT, path1, path2);
}
