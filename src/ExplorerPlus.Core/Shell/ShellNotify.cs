using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Shell;

public static class ShellNotify
{
    public static void Created(string path, bool isFolder) => Send(isFolder ? SHCNE.MKDIR : SHCNE.CREATE, path);

    public static void Deleted(string path, bool isFolder) => Send(isFolder ? SHCNE.RMDIR : SHCNE.DELETE, path);

    public static void Renamed(string from, string to, bool isFolder) => Send(isFolder ? SHCNE.RENAMEFOLDER : SHCNE.RENAMEITEM, from, to);

    public static void UpdateDir(string folder) => Send(SHCNE.UPDATEDIR, folder);

    private static void Send(SHCNE kind, string path1, string? path2 = null) =>
        Shell32.SHChangeNotifyPath((int)kind, SHCNF.PATHW | SHCNF.FLUSHNOWAIT, path1, path2);
}
