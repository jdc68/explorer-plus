using System.ComponentModel;
using System.IO;
using System.Windows.Threading;
using ExplorerPlus.App.Services;
using ExplorerPlus.App.ViewModels;
using ExplorerPlus.Core.Integration;
using ExplorerPlus.Interop;

namespace ExplorerPlus.App.Views;

// Quick Look: Player+ shows photos, video and music, our own window everything else
public partial class MainWindow
{
    private QuickLookWindow? _quickLook;
    private TabViewModel? _lookTab;
    private bool _playerLook, _playerBusy, _lookRunning, _lookAgain;
    private int _awayTicks;
    private DispatcherTimer? _lookTimer, _awayTimer;

    private bool IsLooking => _lookTab is not null;

    private void ToggleQuickLook()
    {
        if (IsLooking) { CloseQuickLook(); return; }
        if (Tab is not { } tab || tab.SelectedItems.Count == 0) return;
        _lookTab = tab;
        _playerBusy = false;
        tab.PropertyChanged += OnLookTabChanged;
        UpdateLook();
    }

    private void CloseQuickLook() => _ = CloseQuickLookAsync();

    // done once Player+ has let go of the file
    private Task CloseQuickLookAsync()
    {
        var player = _playerLook;
        EndLook();
        return player ? PlayerLink.ClosePreviewAsync() : Task.CompletedTask;
    }

    private void EndLook()
    {
        if (_lookTab is { } tab) tab.PropertyChanged -= OnLookTabChanged;
        _lookTab = null;
        _playerLook = false;
        _lookTimer?.Stop();
        _awayTimer?.Stop();
        CloseOwnLook();
    }

    private void CloseOwnLook()
    {
        if (_quickLook is not { } window) return;
        _quickLook = null;
        window.Close();
    }

    private void OnLookTabChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TabViewModel.Location)) CloseQuickLook();
        else if (e.PropertyName == nameof(TabViewModel.SelectedItems))
        {
            // a held arrow key opens only the file it stops on
            if (_lookTimer is null)
            {
                _lookTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
                _lookTimer.Tick += (_, _) => { _lookTimer.Stop(); UpdateLook(); };
            }
            _lookTimer.Stop();
            _lookTimer.Start();
        }
    }

    private async void UpdateLook()
    {
        if (_lookRunning) { _lookAgain = true; return; }
        _lookRunning = true;
        try
        {
            do
            {
                _lookAgain = false;
                await ShowLookAsync();
            } while (_lookAgain && IsLooking);
        }
        finally { _lookRunning = false; }
    }

    private async Task ShowLookAsync()
    {
        // an empty selection is a list being refreshed
        if (_lookTab is not { SelectedItems: { Count: > 0 } selection } tab) return;
        if (selection.Count == 1 && !_playerBusy && AppSettings.Current.PlayerQuickLook && PlayerLink.CanPlay(selection[0]))
        {
            var path = selection[0].Entry.Path!;
            if (_playerLook && string.Equals(path, PlayerLink.Current, StringComparison.OrdinalIgnoreCase)) return;
            var shown = await PlayerLink.PreviewAsync(tab, path, LookBounds());
            if (_lookTab != tab)
            {
                // closed while Player+ was on its way
                if (shown && !_playerLook) await PlayerLink.ClosePreviewAsync();
                return;
            }
            if (shown)
            {
                _playerLook = true;
                CloseOwnLook();
                WatchForeground();
                return;
            }
            // it is playing something for the user, or is too old for this
            _playerBusy = true;
        }
        if (_playerLook)
        {
            _playerLook = false;
            _awayTimer?.Stop();
            _ = PlayerLink.ClosePreviewAsync();
        }
        if (_quickLook is not null) return;
        var window = _quickLook = new QuickLookWindow(this, tab);
        window.Closed += (_, _) =>
        {
            if (_quickLook != window) return;
            _quickLook = null;
            CloseQuickLook();
        };
        window.Show();
    }

    // where our own Quick Look would be, in pixels
    private (int, int, int, int) LookBounds()
    {
        User32.GetWindowRect(_hwnd, out var r);
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        int width = (int)(w * 0.72), height = (int)(h * 0.78);
        return (r.Left + (w - width) / 2, r.Top + (h - height) / 2, width, height);
    }

    // Player+ stays above every window, so the look ends when the user goes to another app
    private void WatchForeground()
    {
        if (_awayTimer is null)
        {
            _awayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _awayTimer.Tick += (_, _) =>
            {
                var window = User32.GetForegroundWindow();
                User32.GetWindowThreadProcessId(window, out int pid);
                var here = window == IntPtr.Zero || pid == Environment.ProcessId || pid == PlayerLink.App?.ProcessId;
                _awayTicks = here ? 0 : _awayTicks + 1;
                if (_awayTicks >= 2) CloseQuickLook();
            };
        }
        _awayTicks = 0;
        _awayTimer.Start();
    }

    internal void OnPlayerPreviewClosed()
    {
        if (!_playerLook) return;
        EndLook();
        Activate();
        FocusList();
    }

    // false when the tab isn't in this window
    internal bool SelectFromPlayer(TabViewModel tab, string path)
    {
        if (!ViewModel.Tabs.Any(t => t == tab || t.Partner == tab)) return false;
        if (tab.Items.FirstOrDefault(i => string.Equals(i.Entry.Path, path, StringComparison.OrdinalIgnoreCase)) is not { } item) return true;
        if (new[] { _left, _right }.FirstOrDefault(p => p.Tab == tab) is { } pane) SelectItems(pane, [item], scroll: true);
        else tab.SavedSelection = [item];
        return true;
    }

    private void AddPlayerCommands(List<PaletteEntry> list, TabViewModel? tab, IReadOnlyList<ItemViewModel> selection)
    {
        if (PlayerLink.App is null || tab is null) return;
        void Add(string title, string detail, Func<Task> run) => list.Add(new PaletteEntry(title, async () =>
        {
            try { await run(); }
            catch (Exception ex) { ViewModel.ShowNotice(ex.Message); }
        }, null, detail, "\uE768"));
        async Task Play(List<string> files, string current, bool slideshow = false)
        {
            if (!await PlayerLink.PlayAsync(tab, files, current, slideshow: slideshow)) ViewModel.ShowNotice("Player+ didn't take the files. It may need an update.");
        }

        var folder = selection.Count == 1 && selection[0].IsFolder ? selection[0].Entry.Path : null;
        var all = PlayerLink.MediaOf(tab);
        if (folder is not null) Add("Play folder", $"Player+ · {folder}", () => PlayerLink.PlayFolderAsync(folder, subfolders: false));
        else if (all.Count > 0) Add("Play folder", $"Player+ · {tab.Title}, in the order shown", () => Play(all, all[0]));

        var ordered = tab.Items.Where(selection.ToHashSet().Contains).ToList();
        var chosen = PlayerLink.MediaOf(ordered);
        if (chosen.Count > 0) Add("Play selection", $"Player+ · {(chosen.Count == 1 ? Path.GetFileName(chosen[0]) : $"{chosen.Count} files")}", () => Play(chosen, chosen[0]));

        var photos = PlayerLink.MediaOf(tab, PlayerMedia.Photo);
        var picked = PlayerLink.MediaOf(ordered, PlayerMedia.Photo);
        if (photos.Count > 1)
            Add("Slideshow", picked.Count > 1 ? $"Player+ · {picked.Count} photos" : $"Player+ · {tab.Title}",
                () => picked.Count > 1 ? Play(picked, picked[0], slideshow: true) : Play(photos, picked.FirstOrDefault() ?? photos[0], slideshow: true));

        if ((folder ?? (tab.Location is { IsFileSystemFolder: true } here ? here.FileSystemPath : null)) is { } root)
            Add("Play recursively", $"Player+ · {root} and its subfolders", () => PlayerLink.PlayFolderAsync(root, subfolders: true));
    }
}
