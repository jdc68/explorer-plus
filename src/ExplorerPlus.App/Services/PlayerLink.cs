using System.IO;
using ExplorerPlus.App.ViewModels;
using ExplorerPlus.App.Views;
using ExplorerPlus.Core.Integration;
using ExplorerPlus.Core.Shell;
using ExplorerPlus.Core.Threading;
using Microsoft.Win32;

namespace ExplorerPlus.App.Services;

// Player+ next to Explorer+: opens what the view shows, looks at files on Space, and reports back
public static class PlayerLink
{
    private static readonly CancellationTokenSource Stopping = new();
    private static readonly WeakReference<TabViewModel?> Shown = new(null);
    private static List<string> _sent = [];

    public static PlayerPlusApp? App { get; private set; }

    // the file on screen in Player+, as far as we were told
    public static string? Current { get; private set; }

    public static void Start()
    {
        _ = RefreshAsync();
        _ = PlayerPlusApp.ListenAsync(PlayerPlusApp.OwnPipeFor(AppPaths.Profile),
            m => System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => OnMessage(m)), Stopping.Token);
    }

    public static void Stop() => Stopping.Cancel();

    // looked up again on every window activation, Player+ may come and go
    public static async Task RefreshAsync()
    {
        var found = await Task.Run(() =>
        {
            try { return PlayerPlusApp.Find(Registry.CurrentUser, AppPaths.Profile); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
        });
        if (found is null || App is null || found.Exe != App.Exe) App = found;
    }

    public static bool CanPlay(ItemViewModel item) => !item.IsFolder && App?.KindOf(item.Entry.Path) is not null;

    // media of the view in the order on screen, search results and tags too
    public static List<string> MediaOf(TabViewModel tab, PlayerMedia? only = null) =>
        MediaOf(tab.Items, only);

    public static List<string> MediaOf(IEnumerable<ItemViewModel> items, PlayerMedia? only = null) =>
        App is not { } app ? [] : items.Where(i => !i.IsFolder && app.KindOf(i.Entry.Path) is { } kind && (only is null || kind == only))
            .Select(i => i.Entry.Path!).ToList();

    // files Windows opens with Player+ go there with the whole view around them; false leaves them to the shell
    public static async Task<bool> TryOpenAsync(TabViewModel? tab, IReadOnlyList<FolderEntry> files)
    {
        if (tab is null || App is not { } app || !AppSettings.Current.OpenInPlayer) return false;
        if (files.Any(f => app.KindOf(f.Path) is null)) return false;
        var types = files.Select(f => f.Extension).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var paths = files.Select(f => f.Path!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var list = MediaOf(tab);
        var selected = list.Where(paths.Contains).ToList();
        if (selected.Count != paths.Count) return false;
        if (!await Task.Run(() => types.TrueForAll(t => PlayerPlusApp.IsPlayerProgId(Associations.ProgIdOf(t))))) return false;
        return await PlayAsync(tab, list, selected[0], selected);
    }

    public static async Task<bool> PlayAsync(TabViewModel tab, List<string> files, string current, IReadOnlyList<string>? selected = null, bool slideshow = false)
    {
        if (App is not { } app || files.Count == 0) return false;
        var request = new PlayerListRequest(files, current)
        {
            Selected = selected is { Count: > 1 } ? selected : [], Title = tab.Title, Slideshow = slideshow, Sync = AppSettings.Current.FollowPlayer,
        };
        Shown.SetTarget(tab);
        Current = current;
        _sent = [];
        var answer = await app.OpenListAsync(request);
        if (answer != PlayerAnswer.NotRunning) return answer == PlayerAnswer.Accepted;
        // the file goes on screen at once, its list a moment later; from here on the shell must not open it again
        return await app.StartAsync("open-list", request, current) != PlayerAnswer.NotRunning || app.Launch(current);
    }

    public static Task PlayFolderAsync(string folder, bool subfolders) =>
        App is { } app ? Task.Run(() => app.Launch(subfolders ? [folder, "--subfolders"] : [folder])) : Task.CompletedTask;

    public static async Task<bool> PreviewAsync(TabViewModel tab, string path, (int, int, int, int) bounds)
    {
        if (App is not { } app) return false;
        var files = MediaOf(tab);
        // the same list isn't sent for every arrow key
        var known = Shown.TryGetTarget(out var last) && last == tab && files.SequenceEqual(_sent);
        var request = new PlayerListRequest(known ? null : files, path) { Title = tab.Title, Bounds = bounds };
        var answer = await app.PreviewAsync(request);
        if (answer == PlayerAnswer.Declined && known) answer = await app.PreviewAsync(request with { Files = files });
        if (answer == PlayerAnswer.NotRunning) answer = await app.StartAsync("preview", request with { Files = files }, "--background");
        var shown = answer == PlayerAnswer.Accepted;
        _sent = shown ? files : [];
        if (!shown) return false;
        Shown.SetTarget(tab);
        Current = path;
        return true;
    }

    public static async Task ClosePreviewAsync()
    {
        _sent = [];
        Current = null;
        if (App is { } app) await app.ClosePreviewAsync();
    }

    private static void OnMessage(PlayerMessage message)
    {
        switch (message.Command)
        {
            case "select-sync" when message.Path is { } path && Shown.TryGetTarget(out var tab) && tab is not null:
                Current = path;
                foreach (var window in ExplorerPlus.App.App.MainWindows)
                    if (window.SelectFromPlayer(tab, path)) break;
                break;
            case "preview-closed":
                _sent = [];
                foreach (var window in ExplorerPlus.App.App.MainWindows) window.OnPlayerPreviewClosed();
                break;
            case "deleted":
                _ = OnDeletedAsync(message.Deleted);
                break;
        }
    }

    // Player+ sent them to the Recycle Bin itself; Ctrl+Z here brings them back
    private static async Task OnDeletedAsync(IReadOnlyList<PlayerDeleted> items)
    {
        DeletedPaths.Report(items.Select(i => i.Path));
        if (await RecordOfAsync(items) is { } record) UndoService.Push(record);
    }

    public static async Task<UndoRecord?> RecordOfAsync(IReadOnlyList<PlayerDeleted> items)
    {
        var found = await StaWorkerPool.General.Run(() => items
            .Where(i => i.Bin is { } bin && Path.GetFileName(bin).StartsWith("$R", StringComparison.OrdinalIgnoreCase))
            .Select(i => (Item: ShellNative.TryParse(i.Bin!), i.Path)).Where(i => i.Item is not null).ToList());
        return found.Count == 0 ? null : new RecycledRecord(found.Select(i => i.Item!).ToList(), found.Select(i => i.Path).ToList(), "Delete");
    }
}
