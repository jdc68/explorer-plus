using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using ExplorerPlus.Core.Shell;
using ContentViewRules = ExplorerPlus.App.ViewModels.ContentViewRules;
using ViewRule = ExplorerPlus.App.ViewModels.ViewRule;

namespace ExplorerPlus.App.Services;

public sealed class WindowPlacementSettings
{
    public double Left { get; set; } = double.NaN;
    public double Top { get; set; } = double.NaN;
    public double Width { get; set; } = 1200;
    public double Height { get; set; } = 760;
    public bool Maximized { get; set; }
}

public enum PaneMode { None, Preview, Details }

public sealed class AppSettings
{
    public bool ShowHiddenFiles { get; set; } = true;
    public bool ShowFileExtensions { get; set; } = true;
    public bool ShowProtectedOsFiles { get; set; }
    public bool ShowFolderSizes { get; set; } = true;
    public bool ShowCheckboxes { get; set; }

    // the Git status column by default inside repositories
    public bool ShowGitStatus { get; set; } = true;
    public bool ExpandFolders { get; set; }

    // Bloat review defaults (user can flip any of these).
    public bool ShowGallery { get; set; }
    public bool ShowLibraries { get; set; }
    public bool ShowNetwork { get; set; } = true;
    public bool ShowLinux { get; set; } = true;
    public bool ShowRecentFiles { get; set; } = true;

    // Context-menu entries hidden by default (bloat review). Matched against the entry's text or canonical verb,
    // case-insensitively. Shift+right-click always shows the full, unfiltered menu.
    public List<string> HiddenMenuItems { get; set; } =
    [
        "Copilot", "Designer", "Clipchamp", "Edit with Photos", "Edit with Paint", "Create a new video", "Visual search",
        "Give access to", "Cast to Device", "Include in library", "Nearby", "Quick Share",
        "OneDrive", "Always keep on this device", "Free up space", "View online", "Version history",
    ];

    public bool OpenFoldersInNewTab { get; set; } = true;

    // only while Explorer+ is the default file manager
    public bool TakeOverExplorer { get; set; } = true;

    // Treemap or Sunburst, the last chart picked in the disk usage window
    public string DiskUsageChart { get; set; } = "Treemap";

    // the last age and size picked for Clean up's old files
    public int CleanupYears { get; set; } = CleanupList.DefaultYears;
    public int CleanupMinMegabytes { get; set; } = CleanupList.DefaultMegabytes;

    /// <summary>Reopen last time's tabs. Off by default: closing the last window closes its tabs, like File Explorer.</summary>
    public bool RestoreSession { get; set; }

    // paths on the drop shelf
    public List<string> Shelf { get; set; } = [];

    public bool ShelfOnDrag { get; set; } = true;

    /// <summary>Stay running with no window after the last one closes, so folders open instantly.</summary>
    public bool KeepRunningInBackground { get; set; } = true;

    /// <summary>Start in the background at sign-in (only while <see cref="KeepRunningInBackground"/> is on).</summary>
    public bool StartWithWindows { get; set; } = true;
    public string StartLocation { get; set; } = ShellLocation.Known.Home;

    public List<string> LastSession { get; set; } = [];

    // named tab sets (More ▸ Workspaces, or the command palette)
    public List<Workspace> Workspaces { get; set; } = [];

    // Explorer+ tags: path -> tag names
    public Dictionary<string, List<string>> Tags { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> PinnedFolders { get; set; } = [];

    // standard folders (Desktop, Downloads…) the user unpinned from Quick access
    public List<string> HiddenQuickAccess { get; set; } = [];

    /// <summary>Folders opened lately, newest first, for the taskbar jump list.</summary>
    public List<string> RecentFolders { get; set; } = [];

    /// <summary>Frequently opened folders under the pins in Quick access, and on Home.</summary>
    public bool ShowFrequentFolders { get; set; } = true;

    /// <summary>Keep Windows' Quick access (File Explorer and the Open/Save dialogs) equal to the pins and standard folders here.</summary>
    public bool SyncQuickAccess { get; set; } = true;

    // Windows' own pins were taken over once, before Explorer+ started to push its list
    public bool QuickAccessImported { get; set; }

    public List<FolderVisit> FolderHistory { get; set; } = [];

    // File Explorer's frequent folders were taken over once
    public bool FolderHistorySeeded { get; set; }

    /// <summary>Pick a view from what a folder holds (pictures as large icons…) unless one was set by hand.</summary>
    public bool ContentAwareViews { get; set; } = true;

    // which view each kind of folder gets, and the extensions that make a folder that kind
    public List<ViewRule> ViewRules { get; set; } = ContentViewRules.Defaults();

    /// <summary>Run copies and moves one after another (the transfer queue) instead of all at once.</summary>
    public bool QueueTransfers { get; set; } = true;

    public bool VerifyCopies { get; set; }

    // Player+, when it is installed
    public bool OpenInPlayer { get; set; } = true;
    public bool PlayerQuickLook { get; set; } = true;
    public bool FollowPlayer { get; set; }

    public bool SmoothScrolling { get; set; } = true;
    public bool Animations { get; set; } = true;

    // percent, 0 is off
    public int DragScrollSpeed { get; set; } = 100;

    // rest the mouse on a photo, video, song or text file to see it next to the cursor
    public bool HoverPreview { get; set; } = true;
    public int HoverDelayMs { get; set; } = 300;
    public int HoverSize { get; set; } = 600;
    public bool HoverSound { get; set; } = true;

    /// <summary>System, Light or Dark.</summary>
    public string Theme { get; set; } = "System";

    private int _interfaceScale = 100;

    /// <summary>Size of the whole interface in percent, 80 to 150.</summary>
    public int InterfaceScale { get => _interfaceScale; set => _interfaceScale = UiScale.Clamp(value); }

    private string _accent = AccentColors.Default;

    /// <summary>"System" (Windows' accent) or a colour as #RRGGBB.</summary>
    public string Accent { get => _accent; set => _accent = AccentColors.Normalize(value); }

    /// <summary>Plain folders drawn like the app icon in the accent colour, instead of Windows' yellow ones.</summary>
    public bool AccentFolderIcons { get; set; } = true;

    /// <summary>Starred files and folders (Ctrl+D), in the order they were starred. Local only.</summary>
    public List<string> Starred { get; set; } = [];

    public double SidebarWidth { get; set; } = 250;
    public PaneMode Pane { get; set; }
    public double PaneWidth { get; set; } = 340;
    public WindowPlacementSettings Window { get; set; } = new();

    public static AppSettings Current { get; private set; } = new();

    public event Action? Changed;

    public void NotifyChanged()
    {
        ApplyToCore();
        Changed?.Invoke();
        Save();
    }

    private static string FilePath =>
        Path.Combine(AppPaths.DataFolder, "settings.json");

    // the window position is NaN until the first window closes
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        // built at compile time: reflection took about 50 ms of every start
        TypeInfoResolver = AppSettingsJson.Default,
    };

    private const int CurrentFormat = 2;

    /// <summary>Settings format, for one-time changes to files written by older versions (0 = before it existed).</summary>
    public int Format { get; set; }

    private void Upgrade()
    {
        if (Format >= CurrentFormat) return;
        // Format 1: session restore became opt-in, so turn off the old default.
        if (Format < 1) RestoreSession = false;
        // Format 2: Home became the start page for everyone, files from before M3 still had This PC
        if (Format < 2) StartLocation = ShellLocation.Known.Home;
        Format = CurrentFormat;
        Save();
    }

    private static Task? _loading;

    // runs while WPF loads App.xaml and the theme, which doesn't need the settings
    public static void StartLoading() => _loading = Task.Run(Load);

    public static void FinishLoading()
    {
        if (_loading is null) Load();
        else _loading.GetAwaiter().GetResult();
    }

    public static void Load()
    {
        try
        {
            if (File.Exists(FilePath))
                Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new AppSettings();
        }
        catch
        {
            Current = new AppSettings();
        }
        Current.ViewRules = ContentViewRules.Complete(Current.ViewRules);
        Current.Upgrade();
        Current.ApplyToCore();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch { /* settings are best-effort */ }
    }

    public bool IsMenuItemHidden(string? verb, string text) =>
        HiddenMenuItems.Any(p => p.Length > 0 && (text.Contains(p, StringComparison.OrdinalIgnoreCase) ||
                                                 verb is not null && verb.Contains(p.Replace(" ", ""), StringComparison.OrdinalIgnoreCase)));

    private void ApplyToCore()
    {
        ShellFilter.Default.HideGallery = !ShowGallery;
        ShellFilter.Default.HideLibraries = !ShowLibraries;
    }
}

[JsonSerializable(typeof(AppSettings))]
internal sealed partial class AppSettingsJson : JsonSerializerContext;
