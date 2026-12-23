using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using ExplorerPlus.App.Services;
using ExplorerPlus.App.Views;
using ExplorerPlus.Core.Integration;
using ExplorerPlus.Core.Navigation;
using ExplorerPlus.Core.Shell;
using ExplorerPlus.Indexing;
using ExplorerPlus.Interop;

namespace ExplorerPlus.App;

public partial class App : Application
{
    private readonly SingleInstance? _instance;
    private static bool _exiting;

    // what a stop may take before the process ends anyway; --quit waits 10 s in Program.Main
    private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan SessionLimit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan EndSessionLimit = TimeSpan.FromSeconds(4);
    private static TaskCompletionSource _quitNow = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static int _quits, _quitting, _sessionHolds, _sessionHeld; // numbers, so an old wait can tell it was overtaken
    private static QuitWaitWindow? _waitWindow;

    /// <param name="instance">The single-instance lock, already taken by <see cref="Program.Main"/>; null for the registration switches.</param>
    public App(SingleInstance? instance) => _instance = instance;

    public static IEnumerable<MainWindow> MainWindows => Current.Windows.OfType<MainWindow>();

    public static bool IsRegistrationSwitch(string[] args) =>
        args is [var only] && only.ToLowerInvariant() is "--register-default" or "--unregister-default" or "--uninstall";

    protected override void OnStartup(StartupEventArgs e)
    {
        // Run by the installer (and usable from a script): switch the default file manager without opening a window.
        // --uninstall also removes the sign-in entry.
        if (_instance is null) // Program.Main takes no lock only for these switches
        {
            var only = e.Args[0].ToLowerInvariant();
            var code = 0;
            try
            {
                var manager = DefaultFileManager.ForCurrentUser();
                if (only == "--register-default") manager.Register(Environment.ProcessPath!);
                else manager.Unregister();
                if (only == "--uninstall")
                {
                    Background.RemoveStartupEntry();
                    IndexServiceSetup.RemoveOnUninstall();
                }
            }
            catch { code = 1; }
            Shutdown(code);
            return;
        }

        // Before any window: groups the taskbar button and the jump list with the Start menu shortcut.
        Shell32.SetCurrentProcessExplicitAppUserModelID(JumpLists.AppId);

        base.OnStartup(e);
        EventManager.RegisterClassHandler(typeof(ScrollViewer), UIElement.MouseWheelEvent, new MouseWheelEventHandler(OnShiftWheel));
        EventManager.RegisterClassHandler(typeof(System.Windows.Controls.ComboBox), FrameworkElement.LoadedEvent, new RoutedEventHandler(OnComboBoxLoaded));

        // Never show "There is no disk in the drive" style system dialogs while enumerating.
        Kernel32.SetErrorMode(Kernel32.SEM_FAILCRITICALERRORS | Kernel32.SEM_NOOPENFILEERRORBOX);
        try
        {
            UxTheme.SetPreferredAppMode(UxTheme.AllowDark);
            UxTheme.FlushMenuThemes();
        }
        catch { /* dark native menus are cosmetic */ }

        Shell32.FileIconInit(true);
        AppSettings.FinishLoading();
        ApplyTheme();
        FolderLoader.HomeOptions = QuickAccess.HomeOptions;
        TagView.Paths = tag => Current.Dispatcher.Invoke(() => Tags.PathsWith(tag));
        IndexSearch.Options = () => new IndexSearchOptions(AppSettings.Current.ShowHiddenFiles, AppSettings.Current.ShowProtectedOsFiles);
        FilterHost.Executable = Environment.ProcessPath;
        FlatView.KindExtensions = kind => AppSettings.Current.ViewRules
            .FirstOrDefault(r => r.Content.ToString().Equals(kind, StringComparison.OrdinalIgnoreCase) && r.Extensions.Count > 0)?.Extensions;
        _ = ShellNewTemplates.GetAsync(); // read the New ▸ list in the background so the menu opens instantly
        FolderSizeWatcher.Start();
        ThumbnailService.Start();
        FolderIcon.Start();
        FrequentFolders.Start();
        OpenedFiles.Start();
        QuickAccessSync.Start();
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            try
            {
                Directory.CreateDirectory(AppPaths.DataFolder);
                File.AppendAllText(Path.Combine(AppPaths.DataFolder, "errors.log"), $"{DateTime.Now:O} {args.Exception}{Environment.NewLine}");
            }
            catch (IOException) { }
            foreach (var w in MainWindows) w.ViewModel?.ShowNotice("Something went wrong: " + args.Exception.Message);
        };

        _instance.Listen(args =>
        {
            Background.Efficiency.Leave(); // here, not on a UI thread that EcoQoS slows down
            Dispatcher.BeginInvoke(() => HandleCommandLine(args, fromOtherInstance: true));
        });
        Background.Listen(ExitAll, HoldSession, OnEndSession);
        BusyOperations.Shared.Changed += () =>
        {
            Background.Efficiency.BusyChanged();
            Current.Dispatcher.BeginInvoke(OnBusyChanged);
        };
        CutItems.Start();
        PlayerLink.Start();
        HandleCommandLine(e.Args, fromOtherInstance: false);
        RenderWarmUp.Stop();
        ExplorerTakeover.Start(args =>
        {
            Background.Efficiency.Leave();
            return Dispatcher.InvokeAsync(() =>
            {
                User32.AllowOwnForeground();
                HandleCommandLine(args, fromOtherInstance: true);
            }, DispatcherPriority.Send).Task;
        });
        JumpLists.Schedule();
        Task.Run(Background.SyncStartupEntry); // keeps the sign-in entry pointing at this copy
    }

    // the drop-down is scaled before it first opens and again after a theme reload has rebuilt the template
    private static void OnComboBoxLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.ComboBox box) return;
        box.DropDownOpened -= OnDropDownOpened;
        box.DropDownOpened += OnDropDownOpened;
        ScaleDropDown(box);
    }

    private static void OnDropDownOpened(object? sender, EventArgs e) => ScaleDropDown((System.Windows.Controls.ComboBox)sender!);

    private static void ScaleDropDown(System.Windows.Controls.ComboBox box)
    {
        if (box.Template?.FindName("PART_Popup", box) is System.Windows.Controls.Primitives.Popup popup) UiScale.ScalePopup(popup);
    }

    // Shift+wheel scrolls sideways; runs before the scroll viewer's own vertical scroll
    private static void OnShiftWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || Keyboard.Modifiers != ModifierKeys.Shift || sender is not ScrollViewer { ScrollableWidth: > 0 } sv) return;
        sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta / 120.0 * 48);
        e.Handled = true;
    }

    public static void ExitAll() => ExitAll(stopFirst: false);

    /// <summary>Closes every window and ends the process, also when Explorer+ would otherwise stay in the background.</summary>
    public static void ExitAll(bool stopFirst)
    {
        // running file operations are waited for; stopFirst (--quit, WM_CLOSE) asks them to stop cleanly instead
        _exiting = true;
        if (stopFirst) _quitNow.TrySetResult();
        var windows = MainWindows.ToList();
        if (windows.Count == 0) QuitWhenDone();
        foreach (var w in windows) w.Close(); // the last one to close saves the session and quits
    }

    private static async void QuitWhenDone()
    {
        if (_quitting != 0) return;
        var quit = _quitting = ++_quits;
        var busy = BusyOperations.Shared;
        if (busy.Count > 0)
        {
            if (!_quitNow.Task.IsCompleted) ShowWaitWindow();
            await busy.FinishAsync(_quitNow.Task, StopLimit);
            if (_quitting != quit) return;
        }
        _waitWindow?.Done();
        Current.Shutdown();
    }

    // a window asked for while a quit waits keeps Explorer+ running
    private static void StayRunning()
    {
        if (_quitting == 0) return;
        _quitting = 0;
        _exiting = false;
        _quitNow = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _waitWindow?.Done();
    }

    private static void ShowWaitWindow()
    {
        if (_waitWindow is not null) return;
        var window = _waitWindow = new QuitWaitWindow(BusyOperations.Shared, () => ExitAll(stopFirst: true));
        window.Closed += (_, _) => _waitWindow = null;
        window.Show();
    }

    // WM_QUERYENDSESSION: true keeps sign-out or shutdown waiting while file operations run
    private static bool HoldSession()
    {
        var busy = BusyOperations.Shared;
        if (busy.Count == 0) return false;
        var reason = BusyOperations.Describe(busy.Running);
        Background.BlockShutdown(Background.Handle, reason);
        if (_sessionHeld != 0) return true;
        var hold = _sessionHeld = ++_sessionHolds;
        ShowWaitWindow();
        // the hidden listener may not be listed by Windows, the visible wait window is
        if (_waitWindow is { } window) Background.BlockShutdown(new WindowInteropHelper(window).Handle, reason);
        _ = QuitAfterSessionWaitAsync(hold);
        return true;
    }

    private static async Task QuitAfterSessionWaitAsync(int hold)
    {
        var idle = await BusyOperations.Shared.WaitAsync(SessionLimit);
        if (_sessionHeld == hold) ExitAll(stopFirst: !idle);
    }

    private static void OnEndSession(bool ending)
    {
        if (!ending)
        {
            // sign-out or shutdown was cancelled: the operations go on and Explorer+ stays
            _sessionHeld = 0;
            if (_quitting == 0) _waitWindow?.Done();
            return;
        }
        ExitAll(stopFirst: true);
        if (BusyOperations.Shared.Count == 0) return;
        // Windows may end the process once this returns, so the clean stop is awaited here
        var frame = new DispatcherFrame();
        BusyOperations.Shared.WaitAsync(EndSessionLimit).ContinueWith(_ => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void OnBusyChanged()
    {
        var busy = BusyOperations.Shared;
        if (busy.Count == 0) Background.UnblockShutdown();
        else Background.UpdateShutdownReason(BusyOperations.Describe(busy.Running));
    }

    // WPF's own window answers WM_QUERYENDSESSION too and would shut down at once
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        if (HoldSession()) e.Cancel = true;
        base.OnSessionEnding(e);
    }

    /// <summary>No window left, staying in the background: stop timers and give memory back.</summary>
    private static void GoIdle()
    {
        FolderSizeWatcher.SetActive(false);
        ShellContextMenu.ReleaseKept(); // lets the menus' own processes exit, so updates to those apps aren't held up
        Current.Dispatcher.BeginInvoke(() =>
        {
            Background.Trim();
            // a disk usage or shelf window left open still wants full speed
            if (!Current.Windows.Cast<Window>().Any(w => w.IsVisible && w is not CopyProgressWindow and not QuitWaitWindow))
                Background.Efficiency.Enter();
        }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    private static string _accentApplied = AccentColors.Default;

    public static void ApplyTheme()
    {
        var mode = AppSettings.Current.Theme switch
        {
            "Light" => ThemeMode.Light,
            "Dark" => ThemeMode.Dark,
            _ => ThemeMode.System,
        };
        var accent = AppSettings.Current.Accent;
        AccentColors.Apply(Current.Resources, accent);
        // the theme reads the accent while it loads, so a new accent needs the theme loaded again
        if (accent != _accentApplied) Current.ThemeMode = ThemeMode.None;
        _accentApplied = accent;
        Current.ThemeMode = mode;
        UiScale.Publish();
        FolderIcon.Check();
        UseTextFontInPopups();
        // menus open at once, as the native item menu does
        Current.Resources[SystemParameters.MenuPopupAnimationKey] = System.Windows.Controls.Primitives.PopupAnimation.None;
    }

    // Menus and tooltips of icon buttons would inherit the icon font and show boxes. Built here, not in App.xaml:
    // there BasedOn finds the classic style, because the Fluent theme isn't loaded yet
    private static void UseTextFontInPopups()
    {
        foreach (var type in new[] { typeof(System.Windows.Controls.ContextMenu), typeof(System.Windows.Controls.ToolTip) })
        {
            Current.Resources.Remove(type);
            var style = new Style(type, Current.TryFindResource(type) as Style);
            style.Setters.Add(new Setter(System.Windows.Controls.Control.FontFamilyProperty, SystemFonts.MessageFontFamily));
            style.Setters.Add(new Setter(FrameworkElement.LayoutTransformProperty, new DynamicResourceExtension(UiScale.TransformKey)));
            style.Setters.Add(new Setter(System.Windows.Media.TextOptions.TextFormattingModeProperty, new DynamicResourceExtension(UiScale.TextModeKey)));
            Current.Resources[type] = style;
        }
    }

    private static void HandleCommandLine(string[] args, bool fromOtherInstance)
    {
        Background.Efficiency.Leave();
        if (Program.IsOnly(args, Program.QuitArg))
        {
            ExitAll(stopFirst: true);
            return;
        }
        if (Program.IsOnly(args, Program.BackgroundArg))
        {
            if (MainWindows.Any()) return;
            if (!fromOtherInstance && !AppSettings.Current.KeepRunningInBackground)
            {
                Current.Shutdown(); // started by the installer or a stale sign-in entry, but turned off in Settings
                return;
            }
            if (!fromOtherInstance)
                Current.Dispatcher.BeginInvoke(Views.MainWindow.Prewarm, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            GoIdle();
            return;
        }

        StayRunning();
        var cmd = ExplorerCommandLine.Parse(args);
        var settings = AppSettings.Current;
        var targets = cmd.Paths.ToList();
        string? select = null;
        if (cmd.SelectPath is { } sel)
        {
            var parent = System.IO.Path.GetDirectoryName(sel.TrimEnd('\\'));
            if (parent is not null) { targets.Insert(0, parent); select = sel; }
        }

        if (fromOtherInstance && !cmd.NewWindow)
        {
            var revealed = targets.Where(t => RevealOpenTab(t, t == targets[0] ? select : null)).ToList();
            if (revealed.Count > 0 && revealed[0] == targets[0]) select = null;
            targets.RemoveAll(revealed.Contains);
            if (revealed.Count > 0 && targets.Count == 0) return;
        }

        var existing = MainWindows.LastOrDefault();
        // "Show in folder" from another app gets its own window, so it never takes over the tab you're in
        if (fromOtherInstance && existing is not null && !cmd.NewWindow && settings.OpenFoldersInNewTab && select is null)
        {
            existing.BringToFront();
            if (targets.Count == 0) targets.Add(settings.StartLocation);
            foreach (var t in targets) _ = existing.ViewModel.OpenTabAsync(t, activate: true, selectPath: t == targets[0] ? select : null);
            return;
        }

        // With "Reopen the tabs from last time" on (off by default), a plain start reopens them, also when it wakes up
        // Explorer+ running in the background. Otherwise a closed window's tabs stay closed.
        var freshStart = !fromOtherInstance || existing is null && !cmd.NewWindow;
        if (targets.Count == 0 && freshStart && settings.RestoreSession && settings.LastSession.Count > 0)
            targets.AddRange(settings.LastSession);
        if (targets.Count == 0) targets.Add(settings.StartLocation);

        var window = new MainWindow(targets, select);
        window.Show();
        window.BringToFront();
    }

    // a folder already open in a tab or pane is shown there, not opened again (#29)
    internal static bool RevealOpenTab(string target, string? select)
    {
        var path = target.TrimEnd('\\');
        bool Same(string? s) => s is not null && string.Equals(s.TrimEnd('\\'), path, StringComparison.OrdinalIgnoreCase);
        foreach (var window in MainWindows.Reverse())
        {
            var vm = window.ViewModel;
            var match = vm.Tabs.SelectMany(t => t.Partner is { } right ? [t, right] : new[] { t })
                .Where(v => !v.IsSearch && v.Location is { } l && (Same(l.FileSystemPath) || Same(l.ParsingName)))
                .OrderBy(v => v == vm.SelectedTab ? 0 : 1)
                .FirstOrDefault();
            if (match is null) continue;
            vm.SelectedTab = match;
            window.BringToFront();
            if (select is not null) match.SelectFromShell(null, select, add: false, rename: false);
            return true;
        }
        return false;
    }

    public static void OpenWorkspace(Workspace workspace)
    {
        var w = new MainWindow(workspace);
        w.Show();
        w.BringToFront();
    }

    public static void OpenWindow(string parsingName)
    {
        var w = new MainWindow([parsingName], null);
        w.Show();
        w.BringToFront();
    }

    /// <summary>Called by a window when it closes; the last one saves the session and exits or goes idle.</summary>
    public static void OnWindowClosed(MainWindow window)
    {
        if (MainWindows.Any(w => w != window && w.IsLoaded)) return;
        var settings = AppSettings.Current;
        settings.LastSession = window.ViewModel.SessionTabs.ToList();
        settings.Save();
        ShellClipboard.OleFlushClipboard(); // keep copied files pasteable after we exit
        if (_exiting || !settings.KeepRunningInBackground) QuitWhenDone();
        else GoIdle();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ExplorerTakeover.Stop();
        PlayerLink.Stop();
        ShellWindowRegistration.Flush(TimeSpan.FromSeconds(1));
        _instance?.Dispose();
        base.OnExit(e);
    }
}
