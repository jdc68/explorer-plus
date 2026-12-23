using System.Windows.Input;
using ExplorerPlus.App.Services;
using ExplorerPlus.App.ViewModels;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.App.Views;

public partial class MainWindow
{
    private static readonly TimeSpan ShellEjectTime = TimeSpan.FromSeconds(10);
    private static readonly HashSet<string> Ejecting = new(StringComparer.OrdinalIgnoreCase);

    private bool CanEject(IReadOnlyList<ItemViewModel> items) => items is [{ Entry.Path: { } path }] && ViewModel.Sidebar.CanEject(path);

    // our own Eject takes the place of the shell's; Shift shows both
    private static Func<string?, string, bool> MenuFilterFor(bool ejects)
    {
        var filter = MenuFilter;
        if (!ejects || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return filter;
        return (verb, text) => "eject".Equals(verb, StringComparison.OrdinalIgnoreCase) || filter(verb, text);
    }

    private async void EjectDrive(string root)
    {
        if (!Ejecting.Add(root)) return;
        try { await EjectAsync(root); }
        catch (Exception ex) { ViewModel.ShowNotice(ex.Message); }
        finally { Ejecting.Remove(root); }
    }

    private async Task EjectAsync(string root)
    {
        var letter = root.TrimEnd('\\');
        if (await Task.Run(() => DriveEject.RootsWith(root)) is not { } roots)
        {
            ViewModel.ShowNotice($"{letter} can't be ejected from Explorer+.", [ThroughWindows(root)], InUseNoticeTime);
            return;
        }
        if (RunningOn(roots) is { } job)
        {
            ViewModel.ShowNotice($"{letter} can't be ejected yet: \u201c{job.Title}\u201d is still running.",
                [new NoticeAction("Try again", () => EjectDrive(root)), new NoticeAction("Close", ViewModel.ClearNotice)], InUseNoticeTime);
            return;
        }

        ViewModel.ShowNotice($"Ejecting {letter}…", [], TimeSpan.FromMinutes(1));
        var tabs = TabsOn(roots);
        var watched = await ReleaseDrivesAsync(roots, tabs);
        EjectResult? result = null;
        try { result = await Task.Factory.StartNew(() => DriveEject.Eject(root), TaskCreationOptions.LongRunning); }
        finally { if (result?.Status != EjectStatus.Ejected) WatchDrivesAgain(watched, tabs); }

        if (result.Status == EjectStatus.Ejected)
        {
            if (await ShellLocation.ResolveAsync(ShellLocation.Known.ThisPC) is { } thisPC)
                foreach (var tab in tabs.Where(t => IsOn(t, roots))) await tab.NavigateAsync(thisPC);
            foreach (var window in App.MainWindows) _ = window.ViewModel.Sidebar.RefreshDrivesAsync();
            ViewModel.ShowNotice($"You can remove {string.Join(" and ", roots.Select(r => r.TrimEnd('\\')))} now.");
            return;
        }

        var why = result.Who is { } who ? $"{who} is using it."
            : result.Holders.Count > 0 ? $"it's open in {InUseReport.Names(result.Holders)}."
            : "something is using it, and Windows doesn't say what.";
        var actions = new List<NoticeAction>();
        if (result.Holders.Count > 0)
            actions.Add(new NoticeAction("Show who", () => InUseWindow.Ask(this, roots, null), "Which apps have it open, with a way to close them"));
        actions.Add(new NoticeAction("Try again", () => EjectDrive(root)));
        actions.Add(ThroughWindows(root));
        actions.Add(new NoticeAction("Close", ViewModel.ClearNotice));
        ViewModel.ShowNotice($"{letter} can't be ejected: {why}", actions, InUseNoticeTime);
    }

    private NoticeAction ThroughWindows(string root) =>
        new("Eject through Windows", () => EjectThroughWindows(root), "Windows' own Eject, as in File Explorer");

    private async void EjectThroughWindows(string root)
    {
        ViewModel.ClearNotice();
        try
        {
            string[] roots = [root];
            var tabs = TabsOn(roots);
            var watched = await ReleaseDrivesAsync(roots, tabs);
            try
            {
                if (ShellNative.TryParse(root) is { } pidl)
                {
                    using var menu = ShellContextMenu.ForItems([pidl], _hwnd, null);
                    menu?.InvokeVerb("eject", _hwnd);
                }
                await Task.Delay(ShellEjectTime);
            }
            finally
            {
                if (await Task.Run(() => System.IO.Directory.Exists(root))) WatchDrivesAgain(watched, tabs);
            }
        }
        catch (Exception ex) { ViewModel.ShowNotice(ex.Message); }
    }

    internal static TransferJob? RunningOn(IReadOnlyList<string> roots) =>
        TransferQueue.Jobs.FirstOrDefault(j => j.Paths.OfType<string>().Any(p => roots.Any(r => FileLocks.IsSameOrUnder(p, r))));

    private static bool IsOn(TabViewModel tab, IReadOnlyList<string> roots) =>
        tab.Location?.FileSystemPath is { } path && roots.Any(r => FileLocks.IsSameOrUnder(path, r));

    private static List<TabViewModel> TabsOn(IReadOnlyList<string> roots) =>
        App.MainWindows.SelectMany(w => w.ViewModel.Tabs).SelectMany(t => new[] { t, t.Partner }).OfType<TabViewModel>()
            .Where(t => IsOn(t, roots)).ToList();

    // an open folder handle of ours would refuse the eject
    private static async Task<IReadOnlyList<string>> ReleaseDrivesAsync(IReadOnlyList<string> roots, List<TabViewModel> tabs)
    {
        foreach (var window in App.MainWindows.ToList()) await window.ReleaseOwnHoldsAsync(roots);
        foreach (var tab in tabs) tab.ReleaseWatches();
        return await FolderSizeWatcher.ReleaseAsync(roots);
    }

    private static void WatchDrivesAgain(IReadOnlyList<string> watched, List<TabViewModel> tabs)
    {
        FolderSizeWatcher.WatchAgain(watched);
        foreach (var tab in tabs) tab.RestoreWatches();
    }
}
