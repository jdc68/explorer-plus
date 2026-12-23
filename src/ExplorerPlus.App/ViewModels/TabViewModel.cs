using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Threading;
using ExplorerPlus.App.Infrastructure;
using ExplorerPlus.App.Services;
using ExplorerPlus.Core.Shell;
using ExplorerPlus.Core.Threading;
using ExplorerPlus.Indexing;
using ExplorerPlus.Interop;

namespace ExplorerPlus.App.ViewModels;

public sealed class BreadcrumbSegment(ShellLocation location) : ObservableObject
{
    private bool _isDropTarget;

    public ShellLocation Location { get; } = location;
    public string Name => Location.DisplayName;

    public bool IsDropTarget
    {
        get => _isDropTarget;
        set => Set(ref _isDropTarget, value);
    }
}

public sealed partial class TabViewModel : ObservableObject, IDisposable
{
    private readonly List<ShellLocation> _back = [];
    private readonly List<ShellLocation> _forward = [];
    private List<ItemViewModel> _all = [];
    private readonly Dictionary<string, ItemViewModel> _byName = new(StringComparer.OrdinalIgnoreCase);

    private ShellLocation? _location;
    private CancellationTokenSource? _loadCts;
    private IDisposable? _watch;
    private IDisposable? _sizeTracking;
    private int _viewVersion;
    private ItemViewModel[]? _sorted;
    private SortedKey? _sortedKey;
    private int _allVersion;
    private bool _isLoading;
    private bool _dirtyDuringLoad;
    private List<string>? _goneDuringLoad;
    private HashSet<string>? _recheckIn;
    private bool _recheckAll;
    private CancellationTokenSource? _recheckDebounce;
    private string? _error;
    private string _filterText = "";
    private SortColumn _sortColumn = SortColumn.Name;
    private bool _sortAscending = true;
    private IReadOnlyList<BreadcrumbSegment> _breadcrumb = [];
    private IReadOnlyList<ItemViewModel> _selectedItems = [];
    private int _iconIndex = -1;
    private string? _renameWhenCreated;
    private DateTime _renameNextCreatedUntil;
    private CancellationTokenSource? _refreshDebounce;
    private CancellationTokenSource? _sizesCts;
    private long? _folderTotal;
    private bool _folderTotalPending;
    private readonly HashSet<ItemViewModel> _sizesPending = [];
    private ViewMode _viewMode = ViewMode.Details;
    private bool _viewIsRemembered;
    private bool _modeIsRemembered;
    private FolderContent _content;
    private List<string> _columns = [ColumnCatalog.Name, ColumnCatalog.Modified, ColumnCatalog.Type, ColumnCatalog.Size];
    private readonly Dictionary<string, double> _columnWidths = new(StringComparer.OrdinalIgnoreCase);
    private bool _columnsRemembered;
    private string? _groupBy;
    private string? _sortProperty;
    private TabViewModel? _partner;
    private bool _gitColumn;
    private IDisposable? _gitWatch;
    private int _gitVersion;
    private bool _isDropTarget;

    public TabViewModel()
    {
        FolderSizeWatcher.Changed += OnFolderSizesInvalidated;
        Stars.Changed += OnStarsChanged;
        FrequentFolders.Changed += OnFrequentChanged;
        Tags.Changed += OnTagsChanged;
        CutItems.Changed += OnCutChanged;
        DeletedPaths.Reported += OnPathsDeleted;
    }

    public RangeObservableCollection<ItemViewModel> Items { get; } = new();

    /// <summary>
    /// The right-hand pane when this tab is split (dual pane). It is a view of its own, with its own history,
    /// layout and selection, and it goes wherever the tab goes (another window, closing).
    /// </summary>
    public TabViewModel? Partner
    {
        get => _partner;
        set
        {
            if (Set(ref _partner, value)) OnPropertyChanged(nameof(IsSplit));
        }
    }

    public bool IsSplit => _partner is not null;

    public bool IsDropTarget
    {
        get => _isDropTarget;
        set => Set(ref _isDropTarget, value);
    }

    public ShellLocation? Location
    {
        get => _location;
        private set
        {
            if (!Set(ref _location, value)) return;
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(ToolTip));
            OnPropertyChanged(nameof(CanGoUp));
            OnPropertyChanged(nameof(SearchPlaceholder));
            OnPropertyChanged(nameof(Kind));
            OnPropertyChanged(nameof(IsHome));
            OnPropertyChanged(nameof(IsRecycleBin));
            OnPropertyChanged(nameof(IsSearch));
            OnPropertyChanged(nameof(IsLiveSearch));
            OnPropertyChanged(nameof(IsTypedSearch));
            OnPropertyChanged(nameof(ShowNetworkActions));
            OnPropertyChanged(nameof(CanSearch));
            OnPropertyChanged(nameof(EmptyMessage));
            OnPropertyChanged(nameof(IsRecentChanges));
            OnPropertyChanged(nameof(RecentSpan));
            OnPropertyChanged(nameof(RecentIncludesAppData));
            OnPropertyChanged(nameof(IsFlat));
            OnPropertyChanged(nameof(CanFlat));
            OnPropertyChanged(nameof(FlatKind));
            OnPropertyChanged(nameof(CanOpenTerminal));
            OnPropertyChanged(nameof(IsCleanup));
            OnPropertyChanged(nameof(Cleanup));
            OnPropertyChanged(nameof(IsOldCleanup));
        }
    }

    public string Title => _location?.DisplayName ?? "Loading…";

    /// <summary>The tab's tooltip: the folder's path, or its name for virtual folders (not a CLSID).</summary>
    public string? ToolTip => _location is null ? null : _location.FileSystemPath ?? _location.DisplayName;
    public string SearchPlaceholder => IsLiveSearch
        ? $"Search {_location!.SearchScope?.DisplayName}"
        : _location?.IsTagView == true
        ? $"Filter items tagged “{_location.Tag}”"
        : _location?.IsDuplicates == true
        ? $"Filter {_location.DisplayName}"
        : _location?.IsRecentChanges == true
        ? "Filter recent changes"
        : _location?.IsFlat == true
        ? $"Filter files in {_location.SearchScope!.DisplayName}"
        : _location?.IsCleanup == true
        ? $"Filter {CleanupList.Title(_location.Cleanup!.Kind).ToLowerInvariant()}"
        : Kind == LocationKind.Search
        ? $"Filter results for “{_location!.SearchQuery}”"
        : CanSearch ? $"Search {_location!.DisplayName}" : $"Filter {_location?.DisplayName ?? ""}";

    public LocationKind Kind => _location switch
    {
        null => LocationKind.Folder,
        { IsSearch: true } or { IsTagView: true } or { IsDuplicates: true } or { IsRecentChanges: true } or { IsFlat: true } or { IsCleanup: true }
            => LocationKind.Search,
        { IsHome: true } => LocationKind.Home,
        { IsThisPC: true } => LocationKind.ThisPC,
        { IsNetwork: true } => LocationKind.Network,
        { IsRecycleBin: true } => LocationKind.RecycleBin,
        _ => LocationKind.Folder,
    };

    public bool IsHome => Kind == LocationKind.Home;
    public bool IsRecycleBin => Kind == LocationKind.RecycleBin;
    public bool IsSearch => Kind == LocationKind.Search;
    public bool ShowNetworkActions => Kind is LocationKind.ThisPC or LocationKind.Network;

    /// <summary>What Enter in the search box searches: this folder, or for search results the folder they came from.</summary>
    public ShellLocation? SearchScope => _location?.SearchScope ?? _location;

    public bool CanSearch => SearchLocation.CanSearch(SearchScope);

    /// <summary>Lists that aren't one folder's own content: no content-based layout.</summary>
    private bool IsCollection => Kind is LocationKind.Home or LocationKind.Search or LocationKind.RecycleBin;
    public ImageSource? Icon => IconCache.Get(_iconIndex);

    public bool CanGoBack => _back.Count > 0 || _typedFrom is not null;
    public bool CanGoForward => _forward.Count > 0;
    public bool CanGoUp => _location is { Pidl.IsDesktop: false };

    public IReadOnlyList<ShellLocation> BackHistory => _back;
    public IReadOnlyList<ShellLocation> ForwardHistory => _forward;

    public bool IsLoading
    {
        get => _isLoading;
        private set { if (Set(ref _isLoading, value)) UpdateStatus(); }
    }

    public string? Error
    {
        get => _error;
        private set { if (Set(ref _error, value)) OnPropertyChanged(nameof(ShowEmptyMessage)); }
    }

    public bool ShowEmptyMessage => !_isLoading && _error is null && Items.Count == 0;

    /// <summary>
    /// Instant-search results, or results opened by typing: the search box holds the query rather than a filter.
    /// </summary>
    public bool IsLiveSearch => _location?.IsIndexSearch == true || _typedFrom is not null;

    /// <summary>Results opened by typing in a folder's search box; Esc or clearing the box returns to that folder.</summary>
    public bool IsTypedSearch => _typedFrom is not null;

    /// <summary>What the list is filtered by (nothing on instant-search results, whose box holds the query).</summary>
    private string ListFilter => IsLiveSearch || IsContentQuery(_filterText) ? "" : _filterText;

    private NameHighlight? _highlight;

    /// <summary>What to mark in the names, in step with the rows shown.</summary>
    public NameHighlight? Highlight
    {
        get => _highlight;
        private set => Set(ref _highlight, value);
    }

    // looks inside the files, so it never filters the names
    private bool IsContentQuery(string text) => ContentSearch.IsQuery(text) && ContentSearch.CanSearch(SearchScope);

    public string EmptyMessage => ListFilter.Length > 0 ? "No items match your filter." : Kind switch
    {
        LocationKind.Search when IsLiveSearch && string.IsNullOrWhiteSpace(_location!.SearchQuery) =>
            $"Type a name to search {_location.SearchScope?.DisplayName}. Words: all must match · *.pdf: whole name · folder\\name: path · !word: exclude.",
        LocationKind.Search when _location!.IsDuplicates => $"No two files in {_location.DuplicatesIn} have the same content.",
        LocationKind.Search when _location!.IsTagView => $"Nothing is tagged “{_location.Tag}” any more.",
        LocationKind.Search when _location!.RecentSpan is { } span => span switch
        {
            Core.Shell.RecentSpan.FifteenMinutes => "Nothing changed in the last 15 minutes.",
            Core.Shell.RecentSpan.Hour => "Nothing changed in the last hour.",
            Core.Shell.RecentSpan.Today => "Nothing changed today.",
            _ => "Nothing changed in the last 7 days.",
        } + (_location.RecentIncludesAppData ? "" : " AppData isn't included."),
        LocationKind.Search when _location!.Cleanup is { } cleanup => cleanup.Kind switch
        {
            CleanupKind.Largest => "No files here.",
            CleanupKind.Old => $"No files of {(cleanup.MinMegabytes > 0 ? $"{cleanup.MinMegabytes} MB or more" : "any size")} that haven't changed in {Years(cleanup.Years)}.",
            _ => "No empty folders.",
        } + (cleanup.IncludeSystem ? "" : " Windows, program and hidden folders aren't included."),
        LocationKind.Search when _location!.IsFlat => _location.FlatKind is { Length: > 0 } kind
            ? $"No {kind.ToLowerInvariant()} below {_location.SearchScope!.DisplayName}." : $"No files below {_location.SearchScope!.DisplayName}.",
        LocationKind.Search when _location!.IsContentSearch => $"No file in {_location.SearchScope!.DisplayName} contains “{ContentSearch.TextOf(_location.SearchQuery!)}”.",
        LocationKind.Search => "No items match your search.",
        LocationKind.Home => "Pin folders and star files (Ctrl+D) to see them here.",
        LocationKind.RecycleBin => "The Recycle Bin is empty.",
        _ => "This folder is empty.",
    };

    public bool IsRecentChanges => _location?.IsRecentChanges == true;
    public RecentSpan? RecentSpan => _location?.RecentSpan;
    public bool RecentIncludesAppData => _location?.RecentIncludesAppData == true;

    /// <summary>Recent changes over another span, or with or without AppData, in the same tab.</summary>
    public Task ShowRecentAsync(RecentSpan span, bool includeAppData)
    {
        if (_location is not { IsRecentChanges: true, SearchScope: { } scope }) return Task.CompletedTask;
        return NavigateAsync(RecentChanges.Create(span, scope, includeAppData), NavMode.Replace);
    }

    public bool IsCleanup => _location?.IsCleanup == true;
    public CleanupQuery? Cleanup => _location?.Cleanup;
    public bool IsOldCleanup => Cleanup?.Kind == CleanupKind.Old;

    private static string Years(int years) => years == 1 ? "a year" : $"{years} years";

    /// <summary>Another clean-up list, age, size or system switch, in the same tab.</summary>
    public Task ShowCleanupAsync(CleanupQuery query)
    {
        if (_location is not { IsCleanup: true, SearchScope: { } scope } || query == _location.Cleanup) return Task.CompletedTask;
        return NavigateAsync(CleanupList.Create(query, scope), NavMode.Replace);
    }

    // Where a terminal or Claude Code opens: this folder, or for app-made views the folder they searched
    public string? WorkDirectory => _location switch
    {
        { IsFileSystemFolder: true } => _location.FileSystemPath,
        { SearchScope: { IsFileSystemFolder: true } scope } => scope.FileSystemPath,
        _ => null,
    };

    public bool CanOpenTerminal => WorkDirectory is not null;

    public bool IsFlat => _location?.IsFlat == true;
    public bool CanFlat => IsFlat || Kind == LocationKind.Folder && _location is { IsFileSystemFolder: true };
    public string? FlatKind => _location?.FlatKind is { } kind ? kind.Length > 0 ? kind : AllKinds : null;
    public const string AllKinds = "All";

    /// <summary>Flat view on or off in place: every file below this folder, or the folder again.</summary>
    public Task ToggleFlatAsync() =>
        _location is { IsFlat: true, SearchScope: { } folder } ? NavigateAsync(folder, NavMode.Replace)
        : CanFlat ? NavigateAsync(FlatView.Create(_location!), NavMode.Replace) : Task.CompletedTask;

    public Task ShowFlatKindAsync(string kind) =>
        _location is { IsFlat: true, SearchScope: { } folder } && kind != FlatKind
            ? NavigateAsync(FlatView.Create(folder, kind == AllKinds ? "" : kind), NavMode.Replace) : Task.CompletedTask;

    public IReadOnlyList<BreadcrumbSegment> Breadcrumb
    {
        get => _breadcrumb;
        private set => Set(ref _breadcrumb, value);
    }

    public string FilterText
    {
        get => _filterText;
        set
        {
            var wasEmpty = _filterText.Length == 0;
            if (!Set(ref _filterText, value ?? "")) return;
            OnPropertyChanged(nameof(EmptyMessage));
            if (!IsLiveSearch)
            {
                // Where the folder was before its first letter filtered it, for coming back from typed results
                if (wasEmpty && _location is not null) CaptureTypedFrom();
                UpdateTree();
                _ = ApplyViewAsync(keepSelection: true, filterOnly: true);
            }
            ScheduleTypedSearch();
        }
    }

    /// <summary>Asks the pane showing this tab how far its list is scrolled.</summary>
    public Func<double>? ReadScrollOffset { get; set; }

    /// <summary>Raised to put the list back at a scroll offset (after leaving typed results).</summary>
    public event Action<double>? ScrollToOffsetRequested;

    public ViewMode ViewMode => _viewMode;

    /// <summary>True when the user picked this folder's view; false when it was chosen from the folder's content.</summary>
    public bool ViewIsRemembered => _viewIsRemembered;

    public FolderContent Content => _content;

    public SortColumn SortColumn => _sortColumn;
    public bool SortAscending => _sortAscending;

    public IReadOnlyList<ItemViewModel> SelectedItems
    {
        get => _selectedItems;
        set
        {
            _selectedItems = value;
            OnPropertyChanged();
            UpdateStatus();
        }
    }

    public string ItemCountText { get; private set; } = "";
    public string SelectionText { get; private set; } = "";

    /// <summary>Raised after Items was replaced; the view selects these items (if any) and scrolls to the first.</summary>
    public event Action<IReadOnlyList<ItemViewModel>>? SelectionRequested;
    public event Action? ScrollToTopRequested;

    public enum Arrival { None, Deeper, Back, Up }

    /// <summary>The first items of a folder are in the list, not drawn yet.</summary>
    public event Action<Arrival>? Arrived;

    private Arrival _arrival;
    private bool _opening;
    private string _shownFilter = "";
    private long _navigatedAt;

    /// <summary>Raised when an item should enter inline rename (new folder, F2).</summary>
    public event Action<ItemViewModel>? RenameRequested;

    /// <summary>Raised when the current folder disappeared or could not be opened and the tab moved elsewhere.</summary>
    public event Action<string>? Notice;

    // Per-tab view state kept while another tab is active.
    public double SavedScrollOffset { get; set; }
    public List<ItemViewModel> SavedSelection { get; set; } = [];

    // ---------- Navigation ----------

    /// <summary>Replace: show another location in place of this one, without a history step (instant search while typing).</summary>
    public enum NavMode { New, Back, Forward, Refresh, Replace }

    public async Task NavigateAsync(ShellLocation location, NavMode mode = NavMode.New, string? selectPath = null,
        HashSet<string>? selectNames = null, bool up = false)
    {
        if (mode != NavMode.Replace) _requeryCts?.Cancel();
        if (mode == NavMode.New) CommitTypedSearch();
        var previous = _location;
        if (mode == NavMode.New && previous is not null && !previous.IsSameAs(location))
        {
            _back.Add(previous);
            _forward.Clear();
        }
        if (mode == NavMode.Refresh && previous is not null && previous.IsSameAs(location))
        {
            await RefreshAsync();
            return;
        }

        _arrival = ArrivalOf(previous, location, mode, up);
        Location = location;
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        // On instant-search results the box holds the query, and typing searches again; while typing (Replace) the
        // box keeps exactly what was typed.
        if (mode != NavMode.Replace)
        {
            _filterText = location.IsIndexSearch ? location.SearchQuery ?? "" : "";
            OnPropertyChanged(nameof(FilterText));
        }

        ForgetExpanded();
        _watch?.Dispose();
        _watch = WatchFor(location);
        _sizeTracking?.Dispose();
        _sizeTracking = location.IsFileSystemFolder && location.FileSystemPath is { } path ? FolderSizeWatcher.Track(path) : null;
        WatchDrives();
        ForgetRepository();

        ApplyRememberedView();
        UpdateTree();
        _ = FindRepositoryAsync(location);
        _ = LoadBreadcrumbAsync(location);
        _ = LoadIconAsync(location);
        await LoadAsync(clearFirst: true, selectPath: selectPath, keepNames: selectNames);
    }

    private Arrival ArrivalOf(ShellLocation? from, ShellLocation to, NavMode mode, bool up)
    {
        var now = Environment.TickCount64;
        var rushing = now - _navigatedAt < 300;
        _navigatedAt = now;
        if (from is null || rushing || from.IsSameAs(to)) return Arrival.None;
        return mode switch
        {
            NavMode.Back => Arrival.Back,
            NavMode.Forward => Arrival.Deeper,
            NavMode.New when to.IsSearch => Arrival.None,
            NavMode.New => up || Breadcrumb.Any(s => s.Location.IsSameAs(to)) ? Arrival.Up : Arrival.Deeper,
            _ => Arrival.None,
        };
    }

    private IDisposable? WatchFor(ShellLocation location)
    {
        // A search would restart on every change anywhere below it; F5 runs it again instead.
        if (location.IsSearch || location.IsTagView || location.IsDuplicates || location.IsRecentChanges || location.IsFlat || location.IsCleanup)
        {
            var gone = ShellChangeWatcher.Instance.Watch(Pidl.Desktop, true,
                SHCNE.DELETE | SHCNE.RMDIR | SHCNE.RENAMEITEM | SHCNE.RENAMEFOLDER | SHCNE.UPDATEDIR, c =>
                {
                    // many deletes at once come as one "everything changed" (the root) instead
                    if (c.Event != SHCNE.UPDATEDIR) RemoveGone(c.Path1);
                    else if (c.IsRoot) Recheck(null);
                    else if (c.Path1 is { } folder) Recheck(folder);
                });
            if (!location.IsRecentChanges) return gone;
            // the list's own churn (AppData) would run it again and again for nothing (I32)
            var appData = location.RecentIncludesAppData;
            var live = FolderSizeWatcher.WatchChanges(location.SearchScope?.FileSystemPath, p => appData || !IsInAppData(p), () =>
            {
                if (!ReferenceEquals(_location, location)) return;
                if (IsLoading) _dirtyDuringLoad = true;
                else _ = RefreshAsync();
            });
            return new Both(gone, live);
        }
        if (location.IsHome)
        {
            // Stars and settings raise their own events; opening a file anywhere updates the Recent folder.
            return ShellChangeWatcher.Instance.Watch(Environment.GetFolderPath(Environment.SpecialFolder.Recent), SHCNE.ALLEVENTS, _ => ScheduleRefresh(1500));
        }
        var watch = ShellChangeWatcher.Instance.Watch(location.Pidl, false, SHCNE.ALLEVENTS, OnShellChange);
        if (!location.IsNetwork) return watch;
        var ui = SynchronizationContext.Current;
        var found = NetworkFolder.Watch(() => ui?.Post(_ => ScheduleRefresh(0), null));
        return new Both(watch, found);
    }

    private static bool IsInAppData(string path) =>
        path.Contains(@"\AppData\", StringComparison.OrdinalIgnoreCase) || path.EndsWith(@"\AppData", StringComparison.OrdinalIgnoreCase);

    private void ForgetRepository()
    {
        _gitVersion++;
        _gitWatch?.Dispose();
        _gitWatch = null;
        _gitColumn = false;
    }

    private async Task FindRepositoryAsync(ShellLocation location)
    {
        if (Kind != LocationKind.Folder || !location.IsFileSystemFolder || location.FileSystemPath is not { } folder) return;
        var version = _gitVersion;
        var ui = SynchronizationContext.Current;
        (string? Root, IDisposable? Watch) found;
        try
        {
            found = await Task.Run(() =>
            {
                var root = GitStatus.RepositoryOf(folder);
                return (root, root is null ? null : GitWatcher.Watch(root, () => ui?.Post(_ => OnRepositoryChanged(version), null)));
            });
        }
        catch { return; }
        if (version != _gitVersion)
        {
            found.Watch?.Dispose();
            return;
        }
        _gitWatch = found.Watch;
        _gitColumn = GitStatus.ShowsColumnIn(folder, found.Root);
        if (_gitColumn && !_columnsRemembered) SetColumnsQuietly(DefaultColumns(_content));
    }

    // git add, commit or checkout: read the column again for the rows on screen
    private void OnRepositoryChanged(int version)
    {
        if (version != _gitVersion) return;
        foreach (var item in AllRows) item.ForgetCustomColumns(ColumnCatalog.Git);
    }

    private List<string> DefaultColumns(FolderContent content) =>
        ColumnCatalog.DefaultFor(content, Kind, git: _gitColumn && AppSettings.Current.ShowGitStatus, inside: _location?.IsContentSearch == true);

    /// <summary>
    /// Searches for <paramref name="query"/> in this tab's folder (or the folder of the current results): instantly
    /// through the index service when it runs and covers the folder, otherwise (and for Windows Search's own
    /// <c>kind:</c>, <c>date:</c> syntax) with Windows Search.
    /// </summary>
    public async Task<bool> SearchAsync(string query)
    {
        var scope = SearchScope;
        if (string.IsNullOrWhiteSpace(query) || !SearchLocation.CanSearch(scope)) return false;
        query = query.Trim();
        _requeryCts?.Cancel();
        // Enter on typed results keeps them: they become a step in the history, and Back returns to the folder
        var replace = IsLiveSearch;
        if (IsTypedSearch) { CommitTypedSearch(); _forward.Clear(); OnPropertyChanged(nameof(CanGoForward)); }
        if (replace && string.Equals(query, _location!.SearchQuery, StringComparison.Ordinal)) return true;
        if (!IndexSearch.IsWindowsSearchQuery(query) && await IndexSearch.CanSearchAsync(scope))
        {
            await NavigateAsync(IndexSearch.Create(query, scope!), replace ? NavMode.Replace : NavMode.New);
            return true;
        }
        var search = await CreateSearchAsync(query, scope!);
        if (search is null) return false;
        if (replace) ClearFilterText();
        await NavigateAsync(search, replace ? NavMode.Replace : NavMode.New);
        return true;
    }

    private const int MinTypedQuery = 2;
    private const int MinTypedWindowsQuery = 3;

    private CancellationTokenSource? _requeryCts;
    private ShellLocation? _typedFrom;
    private HashSet<string>? _typedFromSelection;
    private double _typedFromScroll;

    private bool CanSearchWhileTyping => Kind != LocationKind.Search && CanSearch;

    /// <summary>
    /// Typing in the search box: once typing pauses, open results for what was typed (instant search after 300 ms,
    /// Windows Search after 800 ms and from three letters), or search again on results already open. Going below
    /// the minimum length, or clearing the box, returns to the folder the typed results came from.
    /// </summary>
    private async void ScheduleTypedSearch()
    {
        _requeryCts?.Cancel();
        var cts = _requeryCts = new CancellationTokenSource();
        var query = _filterText.Trim();
        var inside = IsContentQuery(query);
        try
        {
            if (!inside && _location is { IsIndexSearch: true, SearchScope: { } searched } && _typedFrom is null)
            {
                // Results opened with Enter or the instant-search tab: typing searches again
                await Task.Delay(150, cts.Token);
                if (query.Length == 0 || query == _location?.SearchQuery || IndexSearch.IsWindowsSearchQuery(query)) return;
                await NavigateAsync(IndexSearch.Create(query, searched), NavMode.Replace);
                return;
            }
            // on results of an earlier search, clearing the box goes back to them
            if (_typedFrom is null && !CanSearchWhileTyping && !inside) return;
            var from = _typedFrom ?? _location!;
            var scope = from.SearchScope ?? from;
            var windows = IndexSearch.IsWindowsSearchQuery(query) || !await IndexSearch.CanSearchAsync(scope);
            cts.Token.ThrowIfCancellationRequested();
            if (query.Length < (windows ? MinTypedWindowsQuery : MinTypedQuery))
            {
                if (_typedFrom is not null) await LeaveTypedSearchAsync();
                return;
            }
            await Task.Delay(windows ? 800 : _typedFrom is null ? 300 : 150, cts.Token);
            if ((_typedFrom is not null || inside) && query == _location?.SearchQuery) return;
            var results = windows ? await CreateTypedSearchAsync(query, scope) : IndexSearch.Create(query, scope);
            if (results is null || cts.IsCancellationRequested) return;
            _typedFrom = from;
            await NavigateAsync(results, NavMode.Replace);
        }
        catch (OperationCanceledException) { }
    }

    // inside files for content:words in a folder, otherwise Windows Search
    private static async Task<ShellLocation?> CreateSearchAsync(string query, ShellLocation scope)
    {
        if (!ContentSearch.IsQuery(query) || !ContentSearch.CanSearch(scope))
            return await StaWorkerPool.Enumeration.Run(() => SearchLocation.Create(query, scope));
        return ContentSearch.TextOf(query).Length > 0 ? ContentSearch.Create(query, scope) : null;
    }

    private static async Task<ShellLocation?> CreateTypedSearchAsync(string query, ShellLocation scope)
    {
        if (ContentSearch.IsQuery(query) && ContentSearch.TextOf(query).Length < MinTypedQuery) return null;
        try { return await CreateSearchAsync(query, scope); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    private void CaptureTypedFrom()
    {
        _typedFromSelection = _selectedItems.Select(SelectionKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _typedFromScroll = ReadScrollOffset?.Invoke() ?? 0;
    }

    /// <summary>Back to the folder typed results came from, with its selection and scroll position when the box is empty.</summary>
    private async Task LeaveTypedSearchAsync()
    {
        if (_typedFrom is not { } from) return;
        _typedFrom = null;
        var restore = _filterText.Length == 0;
        await NavigateAsync(from, NavMode.Replace, selectNames: restore ? _typedFromSelection : null);
        if (restore && ReferenceEquals(_location, from)) ScrollToOffsetRequested?.Invoke(_typedFromScroll);
    }

    /// <summary>Typed results become an ordinary history step (Enter, or leaving them for another place).</summary>
    private void CommitTypedSearch()
    {
        if (_typedFrom is not { } from) return;
        _requeryCts?.Cancel();
        _typedFrom = null;
        _back.Add(from);
        // On Windows Search results the box filters them, so the query leaves it
        if (_location is { IsIndexSearch: false }) ClearFilterText();
        OnPropertyChanged(nameof(IsLiveSearch));
        OnPropertyChanged(nameof(IsTypedSearch));
        OnPropertyChanged(nameof(SearchPlaceholder));
        OnPropertyChanged(nameof(EmptyMessage));
        OnPropertyChanged(nameof(CanGoBack));
    }

    private void ClearFilterText()
    {
        _filterText = "";
        OnPropertyChanged(nameof(FilterText));
    }

    public async Task GoBackAsync()
    {
        CommitTypedSearch();
        if (_back.Count == 0 || _location is null) return;
        var target = _back[^1];
        _back.RemoveAt(_back.Count - 1);
        _forward.Add(_location);
        await NavigateAsync(target, NavMode.Back, selectPath: ChildPathToSelect(_location, target));
    }

    /// <summary>Where the tab is, to come back to it as if it had never left.</summary>
    public sealed record Place(ShellLocation Location, ShellLocation[] Back, ShellLocation[] Forward, ShellLocation? TypedFrom,
        string FilterText, HashSet<string> Selection, double Scroll);

    public Place? MarkPlace() => _location is null ? null
        : new Place(_location, [.. _back], [.. _forward], _typedFrom, _filterText,
            _selectedItems.Select(SelectionKey).ToHashSet(StringComparer.OrdinalIgnoreCase), ReadScrollOffset?.Invoke() ?? SavedScrollOffset);

    public async Task ReturnToAsync(Place place)
    {
        _requeryCts?.Cancel();
        _back.Clear();
        _back.AddRange(place.Back);
        _forward.Clear();
        _forward.AddRange(place.Forward);
        _typedFrom = place.TypedFrom;
        _filterText = place.FilterText;
        OnPropertyChanged(nameof(FilterText));
        await NavigateAsync(place.Location, NavMode.Replace, selectNames: place.Selection);
        if (!ReferenceEquals(_location, place.Location)) return;
        SavedSelection = _all.Where(i => place.Selection.Contains(SelectionKey(i))).ToList();
        SavedScrollOffset = place.Scroll;
        ScrollToOffsetRequested?.Invoke(place.Scroll);
    }

    public async Task GoForwardAsync()
    {
        CommitTypedSearch();
        if (_forward.Count == 0 || _location is null) return;
        var target = _forward[^1];
        _forward.RemoveAt(_forward.Count - 1);
        _back.Add(_location);
        await NavigateAsync(target, NavMode.Forward);
    }

    /// <summary>Jumps to an entry in the back (negative) or forward (positive) history list.</summary>
    public async Task GoToHistoryAsync(ShellLocation target)
    {
        CommitTypedSearch();
        if (_location is null) return;
        var bi = _back.IndexOf(target);
        if (bi >= 0)
        {
            _forward.Add(_location);
            for (var i = _back.Count - 1; i > bi; i--) { _forward.Add(_back[i]); _back.RemoveAt(i); }
            _back.RemoveAt(bi);
            await NavigateAsync(target, NavMode.Back);
            return;
        }
        var fi = _forward.IndexOf(target);
        if (fi >= 0)
        {
            _back.Add(_location);
            for (var i = _forward.Count - 1; i > fi; i--) { _back.Add(_forward[i]); _forward.RemoveAt(i); }
            _forward.RemoveAt(fi);
            await NavigateAsync(target, NavMode.Forward);
        }
    }

    public async Task GoUpAsync()
    {
        CommitTypedSearch();
        if (_location is null) return;
        var parent = await _location.GetParentAsync();
        if (parent is null) return;
        await NavigateAsync(parent, NavMode.New, selectPath: _location.FileSystemPath, up: true);
    }

    public Task RefreshAsync() => _location is null ? Task.CompletedTask : LoadAsync(clearFirst: false, keepSelection: true);

    private static string? ChildPathToSelect(ShellLocation from, ShellLocation to)
    {
        if (from.FileSystemPath is null) return null;
        var parent = Path.GetDirectoryName(from.FileSystemPath.TrimEnd('\\'));
        if (to.FileSystemPath is not null && string.Equals(parent?.TrimEnd('\\'), to.FileSystemPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            return from.FileSystemPath;
        // Drive root → This PC: select the drive.
        return from.FileSystemPath.Length <= 3 ? from.FileSystemPath : null;
    }

    private async Task LoadBreadcrumbAsync(ShellLocation location)
    {
        try
        {
            var chain = await location.GetAncestryAsync();
            if (ReferenceEquals(location, _location)) Breadcrumb = chain.Select(l => new BreadcrumbSegment(l)).ToList();
        }
        catch { Breadcrumb = [new BreadcrumbSegment(location)]; }
    }

    private async Task LoadIconAsync(ShellLocation location)
    {
        try
        {
            var index = await StaWorkerPool.Icons.Run(() =>
            {
                using var n = location.Pidl.ToNative();
                return ShellInfoCache.GetForPidl(n.Ptr).IconIndex;
            });
            if (!ReferenceEquals(location, _location)) return;
            _iconIndex = index;
            OnPropertyChanged(nameof(Icon));
        }
        catch { }
    }

    // ---------- Loading ----------

    private async Task LoadAsync(bool clearFirst, string? selectPath = null, bool keepSelection = false, HashSet<string>? keepNames = null)
    {
        var location = _location!;
        _loadCts?.Cancel();
        if (clearFirst) { _sizesCts?.Cancel(); _sizesPending.Clear(); _pendingSelect = null; }
        var cts = _loadCts = new CancellationTokenSource();
        var keep = keepNames ?? (keepSelection ? _selectedItems.Select(SelectionKey).ToHashSet(StringComparer.OrdinalIgnoreCase) : null);

        IsLoading = true;
        Error = null;
        _dirtyDuringLoad = false;
        _opening = clearFirst;
        if (clearFirst)
        {
            ScrollToTopRequested?.Invoke();
            SetAll([]);
            Items.ReplaceAll([]);
            SelectedItems = [];
        }

        var fresh = new List<ItemViewModel>();
        var arrived = !clearFirst;
        void Arrive()
        {
            if (arrived || Items.Count == 0) return;
            arrived = true;
            Arrived?.Invoke(_arrival);
        }
        var shownFirst = !clearFirst; // a refresh keeps showing the old list until the new one is complete
        var sinceApply = Stopwatch.StartNew();
        try
        {
            await foreach (var batch in FolderLoader.LoadAsync(location, cts.Token))
            {
                // a batch read before the cancel can get here after the next load has finished
                if (cts.IsCancellationRequested) return;
                foreach (var e in batch) fresh.Add(NewItem(e));
                if (location.IsContentSearch && (fresh.Count == Items.Count || !clearFirst)) UpdateStatus();
                else if (!shownFirst || (clearFirst && sinceApply.ElapsedMilliseconds > 400))
                {
                    shownFirst = true;
                    SetAll(fresh);
                    if (clearFirst) ChooseViewFromContent();
                    await ApplyViewAsync(keepSelection: false);
                    if (cts.IsCancellationRequested) return;
                    if (clearFirst && !location.IsContentSearch) ScrollToTopRequested?.Invoke();
                    Arrive();
                    sinceApply.Restart();
                }
            }
            if (cts.IsCancellationRequested) return;

            var levels = clearFirst || _expanded.Count == 0 ? null : await RelistAsync(fresh, cts.Token);
            if (cts.IsCancellationRequested) return;
            SetAll(fresh);
            if (levels is not null) AttachLevels(levels);
            if (clearFirst) ChooseViewFromContent();
            var select = ResolveSelection(selectPath, keep) ?? TakeShellSelection();
            await ApplyViewAsync(keepSelection: false, select: select, keepScroll: levels is not null);
            if (clearFirst && !location.IsContentSearch && select is not { Count: > 0 }) ScrollToTopRequested?.Invoke();
            Arrive();
            RequestFolderSizes(AllRows);
            if (IsThisPC) _ = UpdateDrivesAsync(withFacts: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (!cts.IsCancellationRequested)
        {
            ForgetExpanded();
            SetAll([]);
            Items.ReplaceAll([]);
            Error = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                IsLoading = false;
                _opening = false;
                OnPropertyChanged(nameof(ShowEmptyMessage));
                if (_dirtyDuringLoad) ScheduleRefresh();
                if (_goneDuringLoad is { } gone)
                {
                    _goneDuringLoad = null;
                    foreach (var p in gone) RemoveGone(p);
                }
                if (_recheckAll || _recheckIn is not null) ScheduleRecheck();
            }
        }
    }

    private List<ItemViewModel>? ResolveSelection(string? selectPath, HashSet<string>? keepNames)
    {
        if (selectPath is not null)
        {
            var target = selectPath.TrimEnd('\\');
            var match = _all.FirstOrDefault(i => i.Entry.Path is { } p && string.Equals(p.TrimEnd('\\'), target, StringComparison.OrdinalIgnoreCase));
            return match is null ? null : [match];
        }
        if (keepNames is { Count: > 0 }) return AllRows.Where(i => keepNames.Contains(SelectionKey(i))).ToList();
        return null;
    }

    private void SetAll(List<ItemViewModel> items)
    {
        _all = items;
        _allVersion++;
        _byName.Clear();
        _byName.EnsureCapacity(items.Count);
        foreach (var i in items) _byName.TryAdd(i.Name, i);
    }

    /// <summary>Filters, groups and sorts the full list (off the UI thread for big folders) and publishes it.</summary>
    // past this many items coming or going, one reset is cheaper than single changes
    private const int SingleChangeLimit = 2000;

    public async Task ApplyViewAsync(bool keepSelection, IReadOnlyList<ItemViewModel>? select = null, bool filterOnly = false,
        bool keepScroll = false)
    {
        var version = ++_viewVersion;
        var snapshot = _all.ToArray();
        var levels = SnapshotLevels();
        if (!filterOnly) _sortedKey = null;
        var filter = ListFilter;
        var settings = AppSettings.Current;
        var showHidden = settings.ShowHiddenFiles;
        var showProtected = settings.ShowProtectedOsFiles;
        var groupBy = _groupBy;
        var comparer = new ItemComparer(_sortColumn, _sortAscending, _sortProperty, groupBy is not null);
        var key = new SortedKey(_allVersion, _sortColumn, _sortAscending, _sortProperty, groupBy, showHidden, showProtected);
        var sorted = filterOnly && key == _sortedKey ? _sorted : null;
        if (select is not null) _pendingSelect = select;
        else if (keepSelection) select = _pendingSelect; // of a call this one overtakes
        var toSelect = select ?? (keepSelection ? _selectedItems.ToList() : null);

        // Sorting or grouping by a shell property needs that property for every item, not just the visible ones.
        var needed = new List<string>();
        if (_sortColumn == SortColumn.Property && _sortProperty is not null) needed.Add(_sortProperty);
        if (groupBy is not null && !ColumnCatalog.BuiltIn.Contains(groupBy)) needed.Add(groupBy);
        if (needed.Count > 0 && (sorted is null || levels is not null))
        {
            var rows = levels is null ? snapshot : snapshot.Concat(levels.Values.SelectMany(l => l));
            var missing = rows.Where(i => needed.Any(k => !i.HasProperty(k))).ToList();
            if (missing.Count > 0)
            {
                await Task.WhenAll(missing.Select(i => i.LoadPropertiesAsync(needed)));
                if (version != _viewVersion) return;
            }
        }

        // Filtering a sorted list keeps its order, so the whole list is sorted once and each keystroke only filters it
        ItemViewModel[] Compute()
        {
            if (sorted is null)
            {
                var list = new List<ItemViewModel>(snapshot.Length);
                foreach (var i in snapshot)
                    if (PassesFilter(i, "", showHidden, showProtected)) list.Add(i);
                if (groupBy is not null) Grouping.Assign(list, groupBy);
                sorted = list.ToArray();
                Array.Sort(sorted, comparer);
            }
            if (filter.Length == 0) return levels is null ? sorted : WithLevels(sorted, levels, comparer, showHidden, showProtected);
            var shown = new List<ItemViewModel>();
            foreach (var i in sorted)
                if (PassesFilter(i, filter, showHidden, showProtected)) shown.Add(i);
            return shown.ToArray();
        }

        // a thread of its own, so a busy thread pool can't hold the list back (I28)
        var result = snapshot.Length + (levels?.Values.Sum(l => l.Length) ?? 0) < 3000 ? Compute()
            : await Task.Factory.StartNew(Compute, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        if (version != _viewVersion) return;
        _sorted = sorted;
        _sortedKey = key;

        Highlight = NameHighlight.Create(filter, _location);
        var putBack = keepScroll ? HoldScroll?.Invoke() : null;
        var kept = true;
        // rows that didn't move aren't rebuilt; group headers change only through a reset (I29)
        if (groupBy is not null) Items.ReplaceAll(result);
        else if (!Items.SequenceEqual(result))
        {
            if (filter == _shownFilter) BeforeItemsChange();
            kept = Items.Update(result, SingleChangeLimit);
        }
        _shownFilter = filter;
        OnPropertyChanged(nameof(ShowEmptyMessage));
        UpdateStatus();
        putBack?.Invoke();
        _pendingSelect = null;
        // rows that stayed kept their selection too
        if (keepScroll && kept && select is null) return;
        _selectsInPlace = putBack is not null;
        if (toSelect is { Count: > 0 }) SelectionRequested?.Invoke(toSelect);
        _selectsInPlace = false;
    }

    private void BeforeItemsChange()
    {
        if (!_opening) ItemsChanging?.Invoke();
    }

    private sealed record SortedKey(int AllVersion, SortColumn Column, bool Ascending, string? Property, string? GroupBy, bool ShowHidden, bool ShowProtected);

    private static bool PassesFilter(ItemViewModel i, string filter, bool showHidden, bool showProtected)
    {
        if (!showHidden && i.Entry.IsHidden) return false;
        if (!showProtected && i.Entry.IsProtectedSystem) return false;
        return filter.Length == 0 || i.DisplayName.Contains(filter, StringComparison.CurrentCultureIgnoreCase);
    }

    public void SetSort(SortColumn column, bool? ascending = null) =>
        SortBy(column == SortColumn.Property ? _sortProperty ?? ColumnCatalog.Name : column.ToString(), ascending);

    /// <summary>Sorts by a column id: a built-in column ("Name", "Size"…) or a shell property ("System.Music.Artist").</summary>
    public void SortBy(string columnId, bool? ascending = null)
    {
        var column = Enum.TryParse<SortColumn>(columnId, out var builtIn) && builtIn != SortColumn.Property ? builtIn : SortColumn.Property;
        var property = column == SortColumn.Property ? columnId : null;
        var same = column == _sortColumn && property == _sortProperty;
        // Dates, sizes and properties start newest/biggest first, like Explorer; names and types A→Z.
        _sortAscending = ascending ?? (same ? !_sortAscending : column is SortColumn.Name or SortColumn.Type);
        _sortColumn = column;
        _sortProperty = property;
        OnPropertyChanged(nameof(SortColumn));
        OnPropertyChanged(nameof(SortAscending));
        OnPropertyChanged(nameof(SortKey));
        RememberView();
        _ = ApplyViewAsync(keepSelection: true);
    }

    /// <summary>Id of the column the list is sorted by.</summary>
    public string SortKey => _sortColumn == SortColumn.Property ? _sortProperty ?? ColumnCatalog.Name : _sortColumn.ToString();

    // ---------- Columns and groups ----------

    public IReadOnlyList<string> Columns => _columns;

    public string? GroupBy => _groupBy;

    public double ColumnWidth(string id) =>
        _columnWidths.TryGetValue(id, out var w) ? w : ColumnCatalog.Get(id)?.Width ?? 120;

    public void SetColumnWidth(string id, double width)
    {
        if (_columnWidths.TryGetValue(id, out var old) && Math.Abs(old - width) < 1) return;
        _columnWidths[id] = width;
        RememberView();
    }

    public void SetColumns(IEnumerable<string> ids)
    {
        var list = ids.Where(id => ColumnCatalog.Get(id) is not null).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        list.Remove(ColumnCatalog.Name);
        list.Insert(0, ColumnCatalog.Name); // Name always stays, first
        _columns = list;
        _columnsRemembered = true;
        OnPropertyChanged(nameof(Columns));
        RememberView();
    }

    public void ResetColumns()
    {
        _columnsRemembered = false;
        _columnWidths.Clear();
        _columns = DefaultColumns(_content);
        OnPropertyChanged(nameof(Columns));
        RememberView();
    }

    public void SetGroupBy(string? columnId)
    {
        if (_groupBy == columnId) return;
        _groupBy = columnId;
        OnPropertyChanged(nameof(GroupBy));
        UpdateTree();
        RememberView();
        _ = ApplyViewAsync(keepSelection: true);
    }


    // ---------- View mode ----------

    // Every search shares one remembered view (each query has its own URL).
    private string? FolderKey => _location?.IsContentSearch == true ? ContentSearch.Scheme
        : _location?.IsSearch == true ? SearchLocation.Scheme
        : _location?.IsTagView == true ? TagView.Scheme
        : _location?.IsDuplicates == true ? DuplicateFinder.Scheme
        : _location?.IsRecentChanges == true ? RecentChanges.Scheme
        : _location?.IsFlat == true ? FlatView.Scheme
        : _location?.IsCleanup == true ? CleanupList.Scheme
        : _location?.FileSystemPath ?? _location?.ParsingName;

    private bool IsThisPC => Kind == LocationKind.ThisPC;
    private bool IsNetwork => Kind == LocationKind.Network;
    // recent changes come newest first, by the newer of the modified and created times; clean-up lists biggest first
    private bool KeepsOwnOrder => IsHome || IsThisPC || _location?.IsRecentChanges == true || IsCleanup || _location?.IsIndexSearch == true || _location?.IsContentSearch == true;
    private SortColumn DefaultSort => KeepsOwnOrder ? SortColumn.Default : SortColumn.Name;
    private string? DefaultGroup => IsHome || IsThisPC || IsNetwork || _location?.IsDuplicates == true || IsFlat ? ColumnCatalog.Section : null;
    private ViewMode DefaultMode => IsThisPC || IsNetwork ? ViewMode.Tiles : ViewMode.Details;

    private ItemViewModel NewItem(FolderEntry entry, ItemViewModel? parent = null) => new(entry, parent) { ImageSize = ViewModes.ImageSize(_viewMode) };

    /// <summary>The user picked a layout: use it and remember it for this folder.</summary>
    public void SetViewMode(ViewMode mode)
    {
        ApplyViewMode(mode);
        _modeIsRemembered = true;
        RememberView();
    }

    /// <summary>Forget the user's choices for this folder and go back to the automatic, content-based view.</summary>
    public void ResetView()
    {
        if (FolderKey is { } key) FolderViewStore.Remove(key);
        _viewIsRemembered = false;
        _modeIsRemembered = false;
        _columnsRemembered = false;
        _columnWidths.Clear();
        OnPropertyChanged(nameof(ViewIsRemembered));
        _sortColumn = DefaultSort;
        _sortProperty = null;
        _sortAscending = true;
        _groupBy = DefaultGroup;
        OnPropertyChanged(nameof(SortColumn));
        OnPropertyChanged(nameof(SortAscending));
        OnPropertyChanged(nameof(SortKey));
        OnPropertyChanged(nameof(GroupBy));
        ChooseViewFromContent();
        UpdateTree();
        _ = ApplyViewAsync(keepSelection: true);
    }

    public void RefreshImages()
    {
        foreach (var i in AllRows) i.RefreshImage();
    }

    public void RefreshIcons()
    {
        foreach (var i in AllRows) i.RefreshIcon();
        OnPropertyChanged(nameof(Icon));
    }

    private void ApplyViewMode(ViewMode mode)
    {
        if (_viewMode == mode) return;
        _viewMode = mode;
        var size = ViewModes.ImageSize(mode);
        foreach (var i in AllRows) i.ImageSize = size;
        OnPropertyChanged(nameof(ViewMode));
        UpdateTree();
    }

    private void ApplyRememberedView()
    {
        var saved = FolderKey is { } key ? FolderViewStore.Get(key) : null;
        _viewIsRemembered = saved is not null;
        _modeIsRemembered = saved?.ModeSet == true;
        OnPropertyChanged(nameof(ViewIsRemembered));
        _content = FolderContent.General;
        _sortColumn = saved?.Sort ?? DefaultSort;
        _sortProperty = saved?.SortProperty;
        if (_sortColumn == SortColumn.Property && _sortProperty is null) _sortColumn = SortColumn.Name;
        if (_sortColumn == SortColumn.Default && !KeepsOwnOrder) _sortColumn = SortColumn.Name;
        _sortAscending = saved?.Ascending ?? true;
        _groupBy = saved is null ? DefaultGroup : saved.GroupBy;
        if (_groupBy == ColumnCatalog.Section && !IsHome && !IsThisPC && !IsNetwork && _location?.IsDuplicates != true && !IsFlat) _groupBy = null;
        _columnWidths.Clear();
        List<string>? columns = null;
        if (saved?.Columns is { Count: > 0 } stored)
        {
            columns = [];
            foreach (var entry in stored)
            {
                var parts = entry.Split('|');
                if (ColumnCatalog.Get(parts[0]) is null) continue;
                columns.Add(parts[0]);
                if (parts.Length > 1 && double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var w))
                    _columnWidths[parts[0]] = w;
            }
        }
        if (saved?.Widths is { } widths)
            foreach (var (id, w) in widths) _columnWidths[id] = w;
        _columnsRemembered = columns is not null;
        SetColumnsQuietly(columns ?? DefaultColumns(FolderContent.General));
        OnPropertyChanged(nameof(SortColumn));
        OnPropertyChanged(nameof(SortAscending));
        OnPropertyChanged(nameof(SortKey));
        OnPropertyChanged(nameof(GroupBy));
        ApplyViewMode(_modeIsRemembered ? saved!.Mode : DefaultMode);
    }

    private void SetColumnsQuietly(List<string> columns)
    {
        if (_columns.SequenceEqual(columns, StringComparer.OrdinalIgnoreCase)) return;
        _columns = columns;
        OnPropertyChanged(nameof(Columns));
    }

    private void ChooseViewFromContent()
    {
        var settings = AppSettings.Current;
        var auto = Kind == LocationKind.Folder && settings.ContentAwareViews;
        _content = auto ? ContentViewRules.Classify(_all.Select(i => i.Entry), settings.ViewRules) : FolderContent.General;
        OnPropertyChanged(nameof(Content));
        if (!_columnsRemembered) SetColumnsQuietly(DefaultColumns(_content));
        if (!_modeIsRemembered) ApplyViewMode(auto ? ContentViewRules.ModeFor(_content, settings.ViewRules) : DefaultMode);
    }

    private void RememberView()
    {
        if (FolderKey is not { } key) return;
        FolderViewStore.Set(key, new FolderViewState
        {
            Mode = _viewMode,
            ModeSet = _modeIsRemembered,
            Sort = _sortColumn,
            SortProperty = _sortProperty,
            Ascending = _sortAscending,
            GroupBy = _groupBy,
            Columns = _columnsRemembered ? _columns.ToList() : null,
            Widths = _columnWidths.Count > 0 ? new Dictionary<string, double>(_columnWidths, StringComparer.OrdinalIgnoreCase) : null,
        });
        if (_viewIsRemembered) return;
        _viewIsRemembered = true;
        OnPropertyChanged(nameof(ViewIsRemembered));
    }
    public void OnSettingsChanged()
    {
        foreach (var i in AllRows) i.RefreshDisplay();
        if (IsHome) { ScheduleRefresh(); return; } // pins or the Recent files setting may have changed
        if (AppSettings.Current.ShowFolderSizes) RequestFolderSizes(AllRows);
        else
        {
            _sizesCts?.Cancel();
            _sizesPending.Clear();
            foreach (var i in AllRows) i.SetFolderSize(null, false);
        }
        ChooseViewFromContent(); // the view rules may have changed
        UpdateTree();
        _ = ApplyViewAsync(keepSelection: true);
    }

    // ---------- Live updates ----------

    private string? _selectWhenCreated;
    private readonly List<(Pidl? Pidl, string? Path)> _shellSelection = [];
    private bool _shellRename;
    private DateTime _shellSelectionUntil;

    // "Show in folder" from another app; the file may not be listed yet
    public void SelectFromShell(Pidl? item, string? path, bool add, bool rename)
    {
        if (!add || DateTime.UtcNow > _shellSelectionUntil) _shellSelection.Clear();
        _shellSelection.Add((item, path?.TrimEnd('\\')));
        _shellRename = rename && _shellSelection.Count == 1;
        _shellSelectionUntil = DateTime.UtcNow.AddSeconds(10);
        if (IsLoading) return;
        if (TakeShellSelection() is { } items) ShowShellSelection(items);
    }

    // the requested items listed so far; the request stays until all are, or it expires
    private List<ItemViewModel>? TakeShellSelection()
    {
        if (_shellSelection.Count == 0) return null;
        var found = _shellSelection.Select(FindListed).OfType<ItemViewModel>().ToList();
        var expired = DateTime.UtcNow > _shellSelectionUntil;
        if (found.Count < _shellSelection.Count && !expired) return found.Count > 0 ? found : null;
        _shellSelection.Clear();
        return found.Count > 0 ? found : null;
    }

    private ItemViewModel? FindListed((Pidl? Pidl, string? Path) wanted) =>
        _all.FirstOrDefault(i => wanted.Path is not null
            ? i.Entry.Path is { } p && string.Equals(p.TrimEnd('\\'), wanted.Path, StringComparison.OrdinalIgnoreCase)
            : i.Entry.Pidl is { } pidl && pidl.Equals(wanted.Pidl));

    private void ShowShellSelection(List<ItemViewModel> items)
    {
        SavedSelection = []; // a background tab brought forward would restore it over this one
        SelectionRequested?.Invoke(items);
        if (_shellRename && items.Count == 1)
        {
            _shellRename = false;
            RenameRequested?.Invoke(items[0]);
        }
    }

    /// <summary>The next item created with this name (by us) gets selected.</summary>
    public void SelectWhenCreated(string name) => _selectWhenCreated = name;

    /// <summary>The next item created with this name (by us) enters rename mode.</summary>
    public void RenameWhenCreated(string name) => _renameWhenCreated = name;

    /// <summary>The next item created in this folder within a few seconds enters rename mode (shell "New ▸" menu).</summary>
    public void RenameNextCreated() => _renameNextCreatedUntil = DateTime.UtcNow.AddSeconds(4);

    private void OnShellChange(ShellChange c)
    {
        GitStatus.Invalidate();
        var dir = _location?.FileSystemPath;
        if (dir is null || !_location!.IsFileSystemFolder)
        {
            if (c.Event is not (SHCNE.FREESPACE or SHCNE.UPDATEIMAGE)) ScheduleRefresh();
            else if (IsThisPC) _ = UpdateDrivesAsync(withFacts: true);
            return;
        }
        if (IsLoading) { _dirtyDuringLoad = true; return; }

        switch (c.Event)
        {
            case SHCNE.CREATE:
            case SHCNE.MKDIR:
                _ = AddOrUpdateAsync(dir, c.Path1);
                break;
            case SHCNE.DELETE:
            case SHCNE.RMDIR:
                if (SamePath(c.Path1, dir)) { _ = OnCurrentFolderGoneAsync(); return; }
                Remove(dir, c.Path1);
                break;
            case SHCNE.RENAMEITEM:
            case SHCNE.RENAMEFOLDER:
                if (SamePath(c.Path1, dir)) { _ = OnCurrentFolderRenamedAsync(c.Path2); return; }
                _ = OnRenamedAsync(dir, c.Path1, c.Path2);
                break;
            case SHCNE.UPDATEITEM:
            case SHCNE.ATTRIBUTES:
                if (!SamePath(c.Path1, dir)) _ = AddOrUpdateAsync(dir, c.Path1);
                break;
            case SHCNE.UPDATEDIR:
                if (c.Path1 is null || SamePath(c.Path1, dir) || _expanded.ContainsKey(TreeKey(c.Path1))) ScheduleRefresh();
                break;
        }
    }

    private static bool SamePath(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private static bool IsDirectChild(string dir, string? path) =>
        path is not null && SamePath(Path.GetDirectoryName(path.TrimEnd('\\')), dir);

    private async Task AddOrUpdateAsync(string dir, string? path)
    {
        if (!IsDirectChild(dir, path)) { await AddOrUpdateNestedAsync(path); return; }
        var entry = await Task.Run(() => FastFolderEnumerator.Stat(path!));
        if (!SamePath(_location?.FileSystemPath, dir)) return;
        if (entry is null) { Remove(dir, path); return; }

        var comparer = new ItemComparer(_sortColumn, _sortAscending, _sortProperty, _groupBy is not null);
        var settings = AppSettings.Current;
        var tree = _expanded.Count > 0;
        if (_byName.TryGetValue(entry.Name, out var vm))
        {
            if (!tree)
            {
                BeforeItemsChange();
                Items.Remove(vm);
            }
            vm.Update(entry);
            if (!vm.IsFolder) Forget(entry.Path);
            _allVersion++;
        }
        else
        {
            vm = NewItem(entry);
            _all.Add(vm);
            _allVersion++;
            _byName[entry.Name] = vm;
        }

        // Groups are ranked over the whole list, so a grouped view is rebuilt rather than patched.
        if (_groupBy is not null) _ = ApplyViewAsync(keepSelection: true);
        else if (tree)
        {
            await ApplyTreeAsync();
            if (!_all.Contains(vm)) return;
        }
        else if (PassesFilter(vm, ListFilter, settings.ShowHiddenFiles, settings.ShowProtectedOsFiles))
            InsertSorted(vm, comparer);
        if (vm.IsFolder) RequestFolderSizes([vm], restart: false);
        OnPropertyChanged(nameof(ShowEmptyMessage));
        UpdateStatus();

        if (_shellSelection.Count > 0 && TakeShellSelection() is { } requested && requested.Contains(vm)) ShowShellSelection(requested);
        if (_selectWhenCreated is not null && string.Equals(_selectWhenCreated, entry.Name, StringComparison.OrdinalIgnoreCase))
        {
            _selectWhenCreated = null;
            SelectionRequested?.Invoke([vm]);
        }
        var renameByName = _renameWhenCreated is not null && string.Equals(_renameWhenCreated, entry.Name, StringComparison.OrdinalIgnoreCase);
        if (renameByName || DateTime.UtcNow < _renameNextCreatedUntil)
        {
            _renameWhenCreated = null;
            _renameNextCreatedUntil = default;
            SelectionRequested?.Invoke([vm]);
            RenameRequested?.Invoke(vm);
        }
    }

    private void InsertSorted(ItemViewModel vm, ItemComparer comparer)
    {
        int lo = 0, hi = Items.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (comparer.Compare(Items[mid], vm) <= 0) lo = mid + 1; else hi = mid;
        }
        BeforeItemsChange();
        Items.Insert(lo, vm);
    }

    private void Remove(string dir, string? path)
    {
        if (!IsDirectChild(dir, path)) { RemoveNested(path); return; }
        var name = Path.GetFileName(path!.TrimEnd('\\'));
        if (!_byName.Remove(name, out var vm)) return;
        _all.Remove(vm);
        _allVersion++;
        if (_expanded.Count > 0)
        {
            Forget(path);
            _ = ApplyTreeAsync();
        }
        else
        {
            BeforeItemsChange();
            Items.Remove(vm);
        }
        OnPropertyChanged(nameof(ShowEmptyMessage));
        UpdateStatus();
    }

    // reading files can take minutes, so its rows go away while it still runs
    private bool IsListing => _isLoading && _location?.IsContentSearch != true;

    // searches, tag views and duplicates aren't folders, so they hear about deletes from anywhere
    private void RemoveGone(string? path)
    {
        if (path is null) return;
        if (IsListing) { (_goneDuringLoad ??= []).Add(path); return; }
        if (_location?.DuplicatesIn is { } root && !IsSameOrInside(path, root.TrimEnd('\\'))) return;
        var folder = path.TrimEnd('\\');
        Drop(_all.Where(i => i.Entry.Path is { } p && IsSameOrInside(p, folder)).ToList());
    }

    private void Drop(List<ItemViewModel> gone)
    {
        if (gone.Count == 0) return;
        if (_location?.IsDuplicates == true)
        {
            // a copy with no twin left isn't a duplicate any more
            var left = _all.Except(gone).GroupBy(i => i.Entry.Section).Where(g => g.Count() == 1).SelectMany(g => g);
            gone.AddRange(left.ToList());
        }
        var set = gone.ToHashSet();
        _allVersion++;
        _all.RemoveAll(set.Contains);
        foreach (var vm in gone)
            if (_byName.TryGetValue(vm.Name, out var known) && known == vm) _byName.Remove(vm.Name);
        BeforeItemsChange();
        Items.Update(Items.Where(i => !set.Contains(i)).ToList(), SingleChangeLimit);
        OnPropertyChanged(nameof(ShowEmptyMessage));
        UpdateStatus();
    }

    private void OnPathsDeleted(IReadOnlyList<string> paths)
    {
        if (Kind != LocationKind.Search) return;
        foreach (var p in paths) Recheck(p);
    }

    // which rows below the folder (null: all of them) are gone from the disk
    private void Recheck(string? folder)
    {
        if (folder is null) _recheckAll = true;
        else (_recheckIn ??= new(StringComparer.OrdinalIgnoreCase)).Add(folder.TrimEnd('\\'));
        if (!IsListing) ScheduleRecheck();
    }

    private void ScheduleRecheck()
    {
        _recheckDebounce?.Cancel();
        var cts = _recheckDebounce = new CancellationTokenSource();
        Task.Delay(150, cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled) _ = RecheckAsync();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private async Task RecheckAsync()
    {
        if (IsListing) return;
        var all = _recheckAll;
        var folders = _recheckIn;
        _recheckAll = false;
        _recheckIn = null;
        if (!all && folders is null) return;
        var rows = _all.Where(i => i.Entry.Path is { } p && (all || folders!.Any(f => IsSameOrInside(p, f)))).ToList();
        if (rows.Count == 0) return;
        var version = _allVersion;
        var gone = await Task.Run(() => rows.Where(i => !Path.Exists(i.Entry.Path)).ToList());
        if (_allVersion != version)
        {
            var now = _all.ToHashSet();
            gone.RemoveAll(i => !now.Contains(i));
        }
        Drop(gone);
    }

    private void OnTagsChanged()
    {
        if (_location?.IsTagView == true) { ScheduleRefresh(); return; }
        foreach (var item in AllRows) item.ForgetCustomColumns();
    }

    private void OnCutChanged(IReadOnlySet<string> paths)
    {
        foreach (var i in AllRows)
            if (i.Entry.Path is { } p && paths.Contains(p.Length > 3 ? p.TrimEnd('\\') : p)) i.RefreshOpacity();
    }

    private void OnStarsChanged()
    {
        foreach (var i in AllRows) i.RefreshStar();
        if (IsHome) ScheduleRefresh();
    }

    private void OnFrequentChanged()
    {
        if (IsHome) ScheduleRefresh();
    }

    private void ScheduleRefresh(int delayMs = 300)
    {
        _refreshDebounce?.Cancel();
        var cts = _refreshDebounce = new CancellationTokenSource();
        Task.Delay(delayMs, cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled) _ = RefreshAsync();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private async Task OnCurrentFolderGoneAsync()
    {
        // Like Explorer: when the open folder is deleted, move to the closest folder that still exists.
        var path = _location?.FileSystemPath;
        while (path is not null && !Directory.Exists(path)) path = Path.GetDirectoryName(path);
        var target = path is null ? null : await ShellLocation.ResolveAsync(path);
        target ??= await ShellLocation.ResolveAsync(ShellLocation.Known.ThisPC);
        if (target is null) return;
        Notice?.Invoke("The folder was deleted or moved.");
        await NavigateAsync(target, NavMode.Refresh);
    }

    private async Task OnCurrentFolderRenamedAsync(string? newPath)
    {
        if (newPath is null) { await OnCurrentFolderGoneAsync(); return; }
        var target = await ShellLocation.ResolveAsync(newPath);
        if (target is not null) await NavigateAsync(target, NavMode.Refresh);
    }

    // ---------- Folder sizes ----------

    /// <summary>
    /// Shows cached folder sizes at once and queues the rest for measuring (visible items first).
    /// A new listing cancels whatever the previous one still had queued.
    /// </summary>
    private void RequestFolderSizes(IReadOnlyCollection<ItemViewModel> candidates, bool restart = true)
    {
        if (restart) { _sizesCts?.Cancel(); _sizesPending.Clear(); _folderTotal = null; _folderTotalPending = false; }
        if (!AppSettings.Current.ShowFolderSizes || !FolderSizeService.IsMeasurable(_location?.FileSystemPath)) return;
        // a cancelled source left by a load that never finished would leave these on "…" for good
        if (restart || _sizesCts is null || _sizesCts.IsCancellationRequested) _sizesCts = new CancellationTokenSource();
        var cts = _sizesCts;
        if (restart && Kind == LocationKind.Folder) _ = RequestFolderTotalAsync(_location!.FileSystemPath!, cts.Token);
        var service = FolderSizeService.Instance;
        var wanted = candidates.Where(i => i.IsFolder && i.Entry.Path is not null).ToHashSet();
        var visible = Items.ToHashSet();
        var ordered = Items.Where(wanted.Contains).Concat(wanted.Where(i => !visible.Contains(i))).ToList();
        var measure = new List<ItemViewModel>();
        foreach (var item in ordered)
        {
            if (service.TryGetCached(item.Entry.Path!, out var size)) SetSize(item, size);
            else
            {
                item.SetFolderSize(item.FolderSize, true);
                _sizesPending.Add(item);
                measure.Add(item);
            }
        }
        if (ordered.Count > 0) _ = SizeFromIndexAsync(ordered, measure, cts.Token);
    }

    // the index service knows every folder's total at once; measure only what it can't answer
    private async Task SizeFromIndexAsync(List<ItemViewModel> items, List<ItemViewModel> measure, CancellationToken ct)
    {
        var sizes = await AskIndexAsync(items, ct);
        if (ct.IsCancellationRequested) return;
        for (var i = 0; i < items.Count; i++)
            if (sizes?[i] >= 0) SetSize(items[i], sizes[i]);
        UpdateStatus();

        var walks = measure.Where(_sizesPending.Contains)
            .Select(item => (Item: item, Cts: CancellationTokenSource.CreateLinkedTokenSource(ct))).ToList();
        foreach (var (item, cts) in walks) _ = MeasureAsync(item, cts.Token);
        if (walks.Count > 0) await AskIndexAgainAsync(walks, ct);
    }

    // Right after the service starts it lists names first and reads sizes later (up to a minute per drive), so the
    // walks started meanwhile give way to its answers once it has them
    private async Task AskIndexAgainAsync(List<(ItemViewModel Item, CancellationTokenSource Cts)> walks, CancellationToken ct)
    {
        var folder = _location?.FileSystemPath;
        for (var attempt = 0; attempt < 60 && folder is not null; attempt++)
        {
            bool coming;
            try
            {
                coming = await IndexSearch.FolderSizesComingAsync(folder, ct);
                if (coming) await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
            catch (OperationCanceledException) { return; }
            walks.RemoveAll(w => !_sizesPending.Contains(w.Item));
            if (walks.Count == 0) return;
            var items = walks.Select(w => w.Item).ToList();
            var sizes = await AskIndexAsync(items, ct);
            if (ct.IsCancellationRequested) return;
            if (sizes is not null)
            {
                for (var i = 0; i < items.Count; i++)
                {
                    if (sizes[i] < 0) continue;
                    walks[i].Cts.Cancel();
                    SetSize(items[i], sizes[i]);
                }
                UpdateStatus();
            }
            if (!coming) return; // it may have finished just before the check
        }
    }

    private static async Task<long[]?> AskIndexAsync(List<ItemViewModel> items, CancellationToken ct)
    {
        try { return await IndexSearch.GetFolderSizesAsync(items.Select(i => i.Entry.Path!).ToList(), ct); }
        catch (Exception) { return null; }
    }

    private async Task MeasureAsync(ItemViewModel item, CancellationToken ct)
    {
        var size = await FolderSizeService.Instance.GetAsync(item.Entry.Path!, ct);
        if (ct.IsCancellationRequested || !_sizesPending.Contains(item)) return;
        SetSize(item, size ?? item.FolderSize);
        if (_selectedItems.Contains(item)) UpdateStatus();
    }

    // null leaves the folder with no size (it can't be listed)
    private void SetSize(ItemViewModel item, long? size)
    {
        item.SetFolderSize(size, false);
        if (!_sizesPending.Remove(item) || _sizesPending.Count > 0) return;
        if (_sortColumn == SortColumn.Size || _groupBy == ColumnCatalog.Size) _ = ApplyViewAsync(keepSelection: true, keepScroll: _expanded.Count > 0);
        else UpdateStatus();
    }

    private void OnFolderSizesInvalidated(IReadOnlyCollection<string> paths)
    {
        if (_isLoading || _location?.FileSystemPath is null) return;
        var stale = AllRows.Where(i => i.IsFolder && i.Entry.Path is { } p && paths.Any(c => IsSameOrInside(c, p))).ToList();
        if (stale.Count > 0) RequestFolderSizes(stale, restart: false);
        var folder = _location.FileSystemPath;
        if (Kind == LocationKind.Folder && _sizesCts is { IsCancellationRequested: false } cts && paths.Any(c => IsSameOrInside(c, folder)))
            _ = RequestFolderTotalAsync(folder, cts.Token);
    }

    // The folder's own total, from where its row in the parent got it, so both show the same number: the index
    // counts what the rows can't (folders only the system can read, protected files that aren't listed)
    private async Task RequestFolderTotalAsync(string folder, CancellationToken ct)
    {
        _folderTotalPending = true;
        long[]? sizes;
        try { sizes = await IndexSearch.GetFolderSizesAsync([folder], ct); }
        catch (Exception) { sizes = null; }
        if (ct.IsCancellationRequested) return;
        _folderTotalPending = false;
        _folderTotal = sizes?[0] >= 0 ? sizes[0] : FolderSizeService.Instance.TryGetCached(folder, out var cached) ? cached : null;
        UpdateStatus();
    }

    private static bool IsSameOrInside(string path, string folder) =>
        path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && (path.Length == folder.Length || path[folder.Length] == '\\');

    // ---------- Status ----------

    private void UpdateStatus()
    {
        // what expanded folders add isn't in this folder
        var listed = _expanded.Count == 0 ? Items.Count : Items.Count(i => i.Parent is null);
        ItemCountText = _isLoading && Items.Count == 0
            ? _location?.IsDuplicates == true ? "Looking for duplicates…" : IsSearch ? "Searching…" : "Loading…"
            : $"{listed:N0} item{(listed == 1 ? "" : "s")}";
        if (_location?.IsDuplicates == true && _all.Count > 0)
        {
            var sets = _all.GroupBy(i => i.Entry.Section).ToList();
            var spare = sets.Sum(g => (g.Count() - 1) * Math.Max(0, g.First().Entry.Size));
            ItemCountText = $"{_all.Count:N0} files in {sets.Count:N0} set{(sets.Count == 1 ? "" : "s")} · {ItemViewModel.FormatSizeShort(spare)} in extra copies"
                            + (_isLoading ? " · still looking" : "");
        }
        else if (_location?.IsDuplicates == true && !_isLoading) ItemCountText = "No duplicate files";
        else if (_location?.Cleanup is { } cleanup && Items.Count > 0)
            ItemCountText = cleanup.Kind == CleanupKind.Empty
                ? $"{Items.Count:N0} empty folder{(Items.Count == 1 ? "" : "s")}"
                : $"{Items.Count:N0} file{(Items.Count == 1 ? "" : "s")} · {ItemViewModel.FormatSizeShort(Items.Sum(i => Math.Max(0, i.Entry.Size)))}";
        else if (IsThisPC && Items.Where(i => i.HasSpaceInfo).ToList() is { Count: > 0 } drives)
        {
            var total = drives.Sum(d => (decimal)d.DriveTotal);
            var free = drives.Sum(d => (decimal)d.DriveFree);
            ItemCountText += $" · {ItemViewModel.FormatSizeShort((long)free)} free of {ItemViewModel.FormatSizeShort((long)total)} on {drives.Count} drive{(drives.Count == 1 ? "" : "s")}";
        }
        else if (Kind == LocationKind.Folder && !_isLoading && Items.Count > 0 && FolderSizeService.IsMeasurable(_location?.FileSystemPath)
                 && (AppSettings.Current.ShowFolderSizes || !Items.Any(i => i.IsFolder)))
            ItemCountText += (ListFilter.Length == 0 ? _folderTotal : null) is { } total ? " · " + ItemViewModel.FormatSizeShort(total)
                : _sizesPending.Count > 0 || _folderTotalPending ? " · measuring size…"
                : " · " + ItemViewModel.FormatSizeShort(Items.Sum(i => i.Parent is null ? Math.Max(0, i.SortSize) : 0));
        if (_location?.ContentResults is { } inside)
        {
            ItemCountText = $"{Items.Count:N0} file{(Items.Count == 1 ? "" : "s")}" + (inside.Truncated ? $" (the first {ContentSearch.Limit:N0})" : "")
                            + (_isLoading ? $" · searching, {inside.Read:N0} read so far" : $" · {inside.Read:N0} read")
                            + (inside.NotRead > 0 ? $" · {inside.NotRead:N0} couldn't be read" : "")
                            + (inside.ReadInPart > 0 ? $" · {inside.ReadInPart:N0} too big, only the start read" : "");
        }
        if (!_isLoading && (_location?.IndexResults ?? _location?.RecentResults ?? _location?.FlatResults ?? _location?.CleanupResults) is { } found)
        {
            if (found.Truncated)
                ItemCountText += _location!.IsRecentChanges ? $" (the newest of {found.Total:N0} changes)"
                    : _location.Cleanup?.Kind == CleanupKind.Empty ? $" (the first {found.Limit:N0} of {found.Total:N0} folders)"
                    : _location.IsCleanup ? $" (the largest {found.Limit:N0} of {found.Total:N0} files)"
                    : _location.IsFlat ? $" (the first {found.Limit:N0} of {found.Total:N0} files)" : $" (the best of {found.Total:N0} matches)";
            else if (found.CutUncounted) ItemCountText += $" (the first {found.Limit:N0} files)";

            if (found.Scanning) ItemCountText += " · still reading some drives";
        }
        var sel = _selectedItems;
        if (sel.Count == 0) SelectionText = "";
        else
        {
            var text = $"{sel.Count:N0} item{(sel.Count == 1 ? "" : "s")} selected";
            if (sel.All(i => i.SortSize >= 0))
                text += "  " + ItemViewModel.FormatSizeShort(ItemViewModel.Outermost(sel).Sum(i => i.SortSize));
            SelectionText = text;
        }
        OnPropertyChanged(nameof(ItemCountText));
        OnPropertyChanged(nameof(SelectionText));
    }

    public ItemViewModel? FindByPath(string path) => AllRows.FirstOrDefault(i => SamePath(i.Entry.Path, path));

    // ---------- Drives on This PC ----------

    private DispatcherTimer? _driveTimer;
    private bool _drivesBusy;
    private int _driveTicks;

    // other programs change free space without telling the shell, so the page asks again every few seconds
    private void WatchDrives()
    {
        if (!IsThisPC) { _driveTimer?.Stop(); return; }
        if (_driveTimer is null)
        {
            _driveTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(4) };
            _driveTimer.Tick += (_, _) => _ = UpdateDrivesAsync(withFacts: ++_driveTicks % 8 == 0);
        }
        _driveTimer.Start();
    }

    private async Task UpdateDrivesAsync(bool withFacts)
    {
        if (_drivesBusy || !IsThisPC) return;
        var drives = _all.Where(i => i.IsDrive).ToList();
        if (drives.Count == 0) return;
        _drivesBusy = true;
        try
        {
            var answers = await Task.WhenAll(drives.Select(d => DriveService.ReadAsync(d.Entry.Path!, withFacts)));
            for (var n = 0; n < drives.Count; n++)
            {
                if (answers[n] is not { } a) continue;
                drives[n].SetDriveSpace(a.Space);
                if (a.Facts is { } facts) drives[n].SetDriveFacts(facts);
            }
            UpdateStatus();
        }
        finally { _drivesBusy = false; }
    }

    public void Dispose()
    {
        _loadCts?.Cancel();
        ForgetExpanded();
        _refreshDebounce?.Cancel();
        _sizesCts?.Cancel();
        _requeryCts?.Cancel();
        FolderSizeWatcher.Changed -= OnFolderSizesInvalidated;
        Stars.Changed -= OnStarsChanged;
        FrequentFolders.Changed -= OnFrequentChanged;
        Tags.Changed -= OnTagsChanged;
        CutItems.Changed -= OnCutChanged;
        DeletedPaths.Reported -= OnPathsDeleted;
        _watch?.Dispose();
        _sizeTracking?.Dispose();
        ForgetRepository();
        _driveTimer?.Stop();
        _partner?.Dispose();
    }

    private sealed class Both(IDisposable? first, IDisposable second) : IDisposable
    {
        public void Dispose() { first?.Dispose(); second.Dispose(); }
    }
}
