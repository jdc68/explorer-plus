using System.ComponentModel;
using System.Runtime.InteropServices;
using ExplorerPlus.Core.Threading;
using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Shell;

public enum TerminalKind { Default, Cmd, PowerShell, Pwsh, WindowsTerminal }

public static class ShellLauncher
{
    private const int SW_SHOWNORMAL = 1;

    public static Task OpenAsync(FolderEntry entry, IntPtr owner, string? verb = null) =>
        StaWorkerPool.General.Run(() => Execute(entry.GetPidl(), owner, verb, null));

    public static Task OpenAsync(Pidl pidl, IntPtr owner, string? verb = null) =>
        StaWorkerPool.General.Run(() => Execute(pidl, owner, verb, null));

    // files of one folder and type go to their default verb in one call, the rest one by one (I54)
    public static Task OpenFilesAsync(IReadOnlyList<FolderEntry> files, IntPtr owner) =>
        StaWorkerPool.General.Run(() =>
        {
            Exception? failed = null;
            foreach (var group in OpenTogether.Group(files, Associations.ProgIdOf))
            {
                if (group.Count > 1)
                {
                    var opened = DefaultOpen.NotJoined;
                    try { opened = ShellContextMenu.InvokeDefault([.. group.Select(f => f.GetPidl())], owner, Path.GetDirectoryName(group[0].Path)); }
                    catch { }
                    if (opened != DefaultOpen.NotJoined) continue;
                }
                foreach (var file in group)
                {
                    try { Execute(file.GetPidl(), owner, null, null); }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { failed ??= ex; }
                }
            }
            if (failed is not null) throw failed;
        });

    public static Task RunAsync(string file, string? arguments, string? workingDirectory, IntPtr owner, string? verb = null) =>
        StaWorkerPool.General.Run(() =>
        {
            var info = new SHELLEXECUTEINFO
            {
                cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(),
                fMask = SEE.MASK_UNICODE,
                hwnd = owner,
                lpVerb = verb,
                lpFile = file,
                lpParameters = arguments,
                lpDirectory = workingDirectory,
                nShow = SW_SHOWNORMAL,
            };
            if (!Shell32.ShellExecuteEx(ref info)) ThrowLast(file);
        });

    public static Task OpenTerminalAsync(string directory, TerminalKind kind, IntPtr owner, bool elevated = false)
    {
        if (kind == TerminalKind.Default) kind = IsOnPath("wt.exe") ? TerminalKind.WindowsTerminal : TerminalKind.PowerShell;
        var verb = elevated ? "runas" : null;
        return kind switch
        {
            TerminalKind.WindowsTerminal => RunAsync("wt.exe", $"-d {WtFolderArgument(directory)}", directory, owner, verb),
            TerminalKind.Cmd => RunAsync("cmd.exe", null, directory, owner, verb),
            TerminalKind.Pwsh => RunAsync("pwsh.exe", "-NoLogo", directory, owner, verb),
            _ => RunAsync("powershell.exe", "-NoLogo", directory, owner, verb),
        };
    }

    // Claude runs in PowerShell, in Windows Terminal when it is there; the shell stays open after /exit
    public static Task OpenClaudeAsync(string directory, string? claude, IntPtr owner, bool remoteControl = false)
    {
        if (claude is null) throw new InvalidOperationException("Claude Code isn't installed.");
        // claude goes by its full path: the PATH of a window started at sign-in is stale
        return IsOnPath("wt.exe")
            ? RunAsync("wt.exe", ClaudeWtArguments(directory, claude, remoteControl), directory, owner)
            : RunAsync("powershell.exe", ClaudePowerShellArguments(claude, remoteControl), directory, owner);
    }

    // The trailing \. keeps the closing quote from being eaten, and wt splits on ; even inside quotes
    internal static string WtFolderArgument(string directory) =>
        $"\"{directory.TrimEnd('\\').Replace(";", "\\;")}\\.\"";

    internal static string ClaudeWtArguments(string directory, string claude, bool remoteControl = false) =>
        $"-d {WtFolderArgument(directory)} powershell.exe {ClaudePowerShellArguments(claude, remoteControl).Replace(";", "\\;")}";

    // An npm claude.cmd runs from PowerShell too: only .ps1 files are held back by its execution policy
    internal static string ClaudePowerShellArguments(string claude, bool remoteControl = false) =>
        $"-NoLogo -NoExit -Command \"& '{claude.Replace("'", "''")}'{(remoteControl ? " remote-control" : "")}\"";

    // The PATH is read fresh from the registry, not from the process: a claude installed after sign-in isn't on the process PATH yet
    public static string? FindClaude() => FindClaudeIn(RegistryPathDirs());

    internal static string? FindClaudeIn(IEnumerable<string> dirs)
    {
        var list = dirs.ToList();
        foreach (var name in new[] { "claude.exe", "claude.cmd" })
            foreach (var dir in list)
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim().Trim('"'), name);
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
        return null;
    }

    // Machine entries first, like the PATH a new process gets
    internal static IReadOnlyList<string> RegistryPathDirs()
    {
        var dirs = new List<string>();
        foreach (var path in new[]
        {
            RegistryPath(Microsoft.Win32.Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment"),
            RegistryPath(Microsoft.Win32.Registry.CurrentUser, "Environment"),
        })
            if (path is not null) dirs.AddRange(path.Split(';', StringSplitOptions.RemoveEmptyEntries));
        return dirs;
    }

    private static string? RegistryPath(Microsoft.Win32.RegistryKey hive, string subKey)
    {
        try
        {
            using var key = hive.OpenSubKey(subKey);
            return key?.GetValue("Path") is string value ? Environment.ExpandEnvironmentVariables(value) : null;
        }
        catch { return null; }
    }

    private static void Execute(Pidl pidl, IntPtr owner, string? verb, string? directory)
    {
        using var native = pidl.ToNative();
        var info = new SHELLEXECUTEINFO
        {
            cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(),
            fMask = SEE.MASK_INVOKEIDLIST | SEE.MASK_UNICODE,
            hwnd = owner,
            lpVerb = verb,
            lpIDList = native.Ptr,
            lpDirectory = directory,
            nShow = SW_SHOWNORMAL,
        };
        if (!Shell32.ShellExecuteEx(ref info)) ThrowLast(null);
    }

    private static void ThrowLast(string? what)
    {
        var err = Marshal.GetLastWin32Error();
        if (err == 1223) throw new OperationCanceledException(); // user cancelled (UAC, Open With)
        var msg = new Win32Exception(err).Message;
        throw new InvalidOperationException(what is null ? msg : $"Windows can't open \"{what}\". {msg}");
    }

    public static bool IsOnPath(string exe)
    {
        var localApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps");
        if (File.Exists(Path.Combine(localApps, exe))) return true;
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        return path.Split(';', StringSplitOptions.RemoveEmptyEntries).Any(p =>
        {
            try { return File.Exists(Path.Combine(p.Trim(), exe)); } catch { return false; }
        });
    }
}
