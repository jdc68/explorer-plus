using System.Runtime.InteropServices;
using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Shell;

public sealed record ExplorerWindow(IWebBrowser2 Browser, IntPtr Tab, int TabCount, ShellLocation Folder, string? Selected, bool Ready)
{
    private const uint SVGIO_SELECTION = 1;

    // STA only; null while the window isn't in the shell's list or has no view yet
    public static ExplorerWindow? TryRead(IntPtr hwnd)
    {
        var windows = (IShellWindows)Activator.CreateInstance(Type.GetTypeFromCLSID(ShellWindowClass.CLSID_ShellWindows, true)!)!;
        var tabs = new List<IWebBrowser2>();
        for (int i = 0, n = windows.Count; i < n; i++)
        {
            // an entry can go away while we look
            object? entry;
            try { entry = windows.Item(i); }
            catch (Exception ex) when (ex is COMException or ArgumentException) { continue; }
            if (entry is IWebBrowser2 b && b.get_HWND(out var h) == 0 && h == hwnd) tabs.Add(b);
        }
        if (tabs.Count == 0) return null;

        var browser = tabs[0];
        if (browser is not IComServiceProvider provider) return null;
        var service = ShellWindowClass.SID_STopLevelBrowser;
        var iid = ShellWindowClass.IID_IShellBrowser;
        if (provider.QueryService(ref service, ref iid, out var ptr) != 0 || Take<IShellBrowser>(ptr) is not { } shell) return null;
        if (shell.GetWindow(out var tab) != 0 || shell.QueryActiveShellView(out ptr) != 0 || Take<IFolderView>(ptr) is not { } view) return null;
        iid = typeof(IPersistFolder2).GUID;
        if (view.GetFolder(ref iid, out ptr) != 0 || Take<IPersistFolder2>(ptr) is not { } persist) return null;
        if (persist.GetCurFolder(out var pidl) != 0 || pidl == IntPtr.Zero) return null;

        var folder = Pidl.TakeNative(pidl);
        var ready = browser.get_ReadyState(out var state) == 0 && state == 4 && browser.get_Busy(out var busy) == 0 && busy == 0;
        return new ExplorerWindow(browser, tab, tabs.Count, ShellLocation.FromPidl(folder), ready ? SelectedPath(view, folder) : null, ready);
    }

    private static string? SelectedPath(IFolderView view, Pidl folder)
    {
        var iid = typeof(IEnumIDList).GUID;
        if (view.Items(SVGIO_SELECTION, ref iid, out var ptr) != 0 || Take<IEnumIDList>(ptr) is not { } items) return null;
        if (items.Next(1, out var child, out var got) != 0 || got == 0) return null;
        try
        {
            using var item = folder.Combine(child).ToNative();
            return ShellNative.GetName(item.Ptr, SIGDN.FILESYSPATH);
        }
        finally { Shell32.ILFree(child); }
    }

    private static T? Take<T>(IntPtr ptr) where T : class
    {
        if (ptr == IntPtr.Zero) return null;
        try { return Marshal.GetObjectForIUnknown(ptr) as T; }
        finally { Marshal.Release(ptr); }
    }
}
