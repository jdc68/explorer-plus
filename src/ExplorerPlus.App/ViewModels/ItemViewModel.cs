using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using ExplorerPlus.App.Infrastructure;
using ExplorerPlus.App.Services;
using ExplorerPlus.Core.Shell;
using ExplorerPlus.Core.Threading;

namespace ExplorerPlus.App.ViewModels;

public sealed class ItemViewModel : ObservableObject
{
    private FolderEntry _entry;
    private int _iconIndex;
    private bool _realIconRequested;
    private bool _isRenaming;
    private string _editName = "";
    private long? _folderSize;
    private int _imageSize;
    private ImageSource? _thumb;
    private int _thumbFor;
    private bool _thumbRequested;
    private bool _sizePending;

    public ItemViewModel(FolderEntry entry, ItemViewModel? parent = null)
    {
        _entry = entry;
        Parent = parent;
        _iconIndex = entry.IconIndex;
        if (AppSettings.Current.ShowFolderSizes) _folderSize = entry.KnownFolderSize;
    }

    public FolderEntry Entry => _entry;

    public string Name => _entry.Name;

    public bool IsFolder => _entry.IsFolder;

    // ---------- Folders expanded in the list ----------

    private bool _isExpanded;

    // the expanded folder this row is shown under
    public ItemViewModel? Parent { get; }

    public int Depth => Parent is null ? 0 : Parent.Depth + 1;

    public bool HasChevron => _entry.IsFolder && _entry.Path is not null;

    public bool IsExpanded
    {
        get => _isExpanded;
        set => Set(ref _isExpanded, value);
    }

    public Thickness TreeIndent => new(Depth * 20, 0, 0, 0);

    public bool IsInside(ItemViewModel folder)
    {
        for (var up = Parent; up is not null; up = up.Parent)
            if (up == folder) return true;
        return false;
    }

    // a folder and rows inside it: the folder alone stands for all of them
    public static IReadOnlyList<ItemViewModel> Outermost(IReadOnlyList<ItemViewModel> items)
    {
        if (items.All(i => i.Parent is null)) return items;
        var all = items.ToHashSet();
        return items.Where(i =>
        {
            for (var up = i.Parent; up is not null; up = up.Parent)
                if (all.Contains(up)) return false;
            return true;
        }).ToList();
    }

    public string DisplayName
    {
        get
        {
            var name = _entry.DisplayName;
            if (_entry.Path is null || _entry.IsFolder) return name;
            var ext = _entry.Extension;
            // .lnk/.url never show their extension in Explorer (NeverShowExt); others follow the setting.
            var hide = ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) || ext.Equals(".url", StringComparison.OrdinalIgnoreCase)
                       || !AppSettings.Current.ShowFileExtensions;
            return hide && ext.Length > 0 && name.Length > ext.Length ? name[..^ext.Length] : name;
        }
    }

    public string TypeName => _entry.TypeName;

    /// <summary>Starred (Ctrl+D); shown as a star next to the name.</summary>
    public bool IsStarred => Stars.IsStarred(_entry.Path);

    public void RefreshStar() => OnPropertyChanged(nameof(IsStarred));

    /// <summary>Pin or clock on Home's Quick access rows: pinned or frequent.</summary>
    public string? QuickAccessMark => _entry.Section == HomeFeed.QuickAccessSection && _entry.Path is { } p
        ? FrequentFolders.IsShown(p) && !QuickAccess.FixedPaths().Any(q => FolderHistory.Same(q, p)) ? QuickAccess.FrequentGlyph : QuickAccess.PinGlyph
        : null;

    public string? QuickAccessMarkToolTip => QuickAccessMark switch
    {
        QuickAccess.PinGlyph => "Pinned",
        QuickAccess.FrequentGlyph => "Frequent",
        _ => null,
    };

    public string SizeText => _entry.IsFolder
        ? _folderSize is { } s ? FormatSize(s) : _sizePending ? "…" : ""
        : _entry.Size < 0 ? "" : FormatSize(_entry.Size);

    /// <summary>Recursive size of a folder once measured (null until then).</summary>
    public long? FolderSize => _folderSize;

    /// <summary>Size used for sorting and totals: the file size, or the measured folder size.</summary>
    public long SortSize => _entry.IsFolder ? _folderSize ?? -1 : _entry.Size;

    public void SetFolderSize(long? size, bool pending)
    {
        if (_folderSize == size && _sizePending == pending) return;
        _folderSize = size;
        _sizePending = pending;
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(FolderSize));
    }

    public string ModifiedText => _entry.Modified is { } d ? d.ToString("g") : "";

    public string CreatedText => _entry.Created is { } d ? d.ToString("g") : "";

    // ---------- Shell property columns ----------

    private Dictionary<string, PropertyValue>? _props;
    private HashSet<string>? _pendingProps;
    private bool _fetchScheduled;
    private static readonly List<ItemViewModel> FetchQueue = []; // UI thread only
    private static DispatcherOperation? _fetch;

    /// <summary>A shell property as text ("System.Music.Artist"); empty until loaded. Bindings use this indexer, so
    /// only items on screen ever read metadata, batched into one call per item.</summary>
    public string this[string key]
    {
        get
        {
            if (_props is not null && _props.TryGetValue(key, out var v)) return v.Display;
            RequestProperty(key);
            return "";
        }
    }

    public bool HasProperty(string key) => _props?.ContainsKey(key) == true;

    public IComparable? GetSortValue(string key) => _props is not null && _props.TryGetValue(key, out var v) ? v.Sort : null;

    public string GetPropertyText(string key) => _props is not null && _props.TryGetValue(key, out var v) ? v.Display : "";

    private void RequestProperty(string key)
    {
        _pendingProps ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!_pendingProps.Add(key) || _fetchScheduled) return;
        _fetchScheduled = true;
        FetchQueue.Add(this);
        if (_fetch?.Status != DispatcherOperationStatus.Pending)
            _fetch = Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, FetchQueued);
    }

    // all waiting rows in one go: a call per row laid the list out again after each one
    private static void FetchQueued()
    {
        var items = FetchQueue.ToArray();
        FetchQueue.Clear();
        foreach (var item in items)
        {
            item._fetchScheduled = false;
            if (item._pendingProps is { Count: > 0 } keys) _ = item.LoadPropertiesAsync(keys.ToList());
        }
    }

    /// <summary>Reads the given properties (skipping ones already known) on the property workers.</summary>
    public async Task LoadPropertiesAsync(IReadOnlyCollection<string> keys)
    {
        var wanted = keys.Where(k => !HasProperty(k)).ToList();
        if (wanted.RemoveAll(ColumnCatalog.IsCustom) > 0) await LoadCustomAsync(keys.Where(k => ColumnCatalog.IsCustom(k) && !HasProperty(k)).ToList());
        if (wanted.Count == 0) return;
        var path = _entry.Path;
        // Items listed by the shell (Recycle Bin, search results) carry properties only their own folder knows,
        // such as "Original location", so read them through that item rather than through the path.
        var pidl = path is null || _entry.ShellAttributes != 0 ? _entry.Pidl : null;
        Dictionary<string, PropertyValue> values;
        try { values = await StaWorkerPool.Properties.Run(() => PropertyReader.Read(path, pidl, wanted)); }
        catch { values = wanted.ToDictionary(k => k, _ => PropertyValue.Empty); }
        _props ??= new Dictionary<string, PropertyValue>(StringComparer.OrdinalIgnoreCase);
        var isDrive = path is { Length: <= 3 } && path.EndsWith(":\\", StringComparison.Ordinal);
        foreach (var k in wanted)
        {
            // Files report their volume's capacity too; Explorer shows these only for drives.
            var driveOnly = k is "System.Capacity" or "System.FreeSpace" or "System.PercentFull";
            _props[k] = driveOnly && !isDrive ? PropertyValue.Empty : values.GetValueOrDefault(k, PropertyValue.Empty);
            _pendingProps?.Remove(k);
        }
        if (isDrive) PutDriveProperties(_props);
        OnPropertyChanged("Item[]");
    }

    private async Task LoadCustomAsync(List<string> keys)
    {
        foreach (var k in keys)
        {
            var value = PropertyValue.Empty;
            if (k == ColumnCatalog.Tags && Tags.Of(_entry.Path) is { Count: > 0 } tags)
            {
                var text = string.Join(", ", tags);
                value = new PropertyValue(text, text);
            }
            else if (k == ColumnCatalog.PictureDate)
            {
                var date = await DateTakenAsync() ?? _entry.Created;
                if (date is { } d) value = new PropertyValue(d.ToString("g"), d);
            }
            else if (k == ColumnCatalog.Git && _entry.Path is { } path)
            {
                GitState? state = null;
                try { state = await GitStatus.GetAsync(path, _entry.IsFolder); }
                catch { }
                if (state is { } s) value = new PropertyValue(GitStatus.Label(s), (int)s);
            }
            else if (k == ColumnCatalog.Match && _entry.Match is { } match) value = new PropertyValue(match, match);
            else if (k == ColumnCatalog.SpaceUsed && HasSpaceInfo)
                value = new PropertyValue(UsedFraction.ToString("P0"), UsedFraction);
            _props ??= new Dictionary<string, PropertyValue>(StringComparer.OrdinalIgnoreCase);
            _props[k] = value;
            _pendingProps?.Remove(k);
        }
        OnPropertyChanged("Item[]");
    }

    private async Task<DateTime?> DateTakenAsync()
    {
        if (_entry.IsFolder) return null;
        var path = _entry.Path;
        var pidl = path is null || _entry.ShellAttributes != 0 ? _entry.Pidl : null;
        try
        {
            var values = await StaWorkerPool.Properties.Run(() => PropertyReader.Read(path, pidl, [ColumnCatalog.DateTaken]));
            if (values.GetValueOrDefault(ColumnCatalog.DateTaken).Sort is long fileTime && fileTime > 0)
                return DateTime.FromFileTimeUtc(fileTime).ToLocalTime();
        }
        catch { }
        return null;
    }

    // tags or the repository changed: read these columns again when they're shown
    public void ForgetCustomColumns(string? only = null)
    {
        var custom = _props?.Keys.Where(k => only is null ? ColumnCatalog.IsCustom(k) : k == only).ToList();
        if (custom is not { Count: > 0 }) return;
        foreach (var k in custom) _props!.Remove(k);
        OnPropertyChanged("Item[]");
    }

    public bool IsTagged(string tag) => Tags.Has(_entry.Path, tag);

    // ---------- Drives (This PC) ----------

    private (ulong Total, ulong Free)? _space;
    private DriveFacts? _facts;

    public bool IsDrive => DriveService.IsDriveRoot(_entry.Path);

    public bool HasSpaceInfo => _space is not null;

    public ulong DriveTotal => _space?.Total ?? 0;

    public ulong DriveFree => _space?.Free ?? 0;

    public double UsedFraction => _space is { } s ? Math.Clamp(1.0 - (double)s.Free / s.Total, 0, 1) : 0;

    public GridLength UsedLength => new(UsedFraction, GridUnitType.Star);

    public GridLength FreeLength => new(1 - UsedFraction, GridUnitType.Star);

    public bool IsAlmostFull => HasSpaceInfo && UsedFraction >= 0.9;

    public string SpaceText => _space is { } s ? $"{FormatSizeShort((long)s.Free)} free of {FormatSizeShort((long)s.Total)}" : "";

    public string DriveSummary => _facts?.Summary ?? "";

    public string? DriveToolTip
    {
        get
        {
            if (_space is null && _facts is null) return null;
            var lines = new List<string> { DisplayName };
            if (_space is { } s)
                lines.Add($"{FormatSizeShort((long)(s.Total - s.Free))} used, {SpaceText} ({UsedFraction:P0} full)");
            var kind = string.Join(" · ", new[] { _facts?.Media, _facts?.FileSystem }.Where(t => !string.IsNullOrEmpty(t)));
            if (kind.Length > 0) lines.Add(kind);
            if (_facts?.Model is { } model) lines.Add(model);
            if (_facts is { RecycleBinItems: > 0 } f)
                lines.Add($"Recycle Bin: {FormatSizeShort(f.RecycleBinBytes)} in {f.RecycleBinItems:N0} item{(f.RecycleBinItems == 1 ? "" : "s")}");
            return string.Join("\n", lines);
        }
    }

    public void SetDriveSpace((ulong Total, ulong Free)? space)
    {
        if (_space == space) return;
        _space = space;
        if (_props is not null) PutDriveProperties(_props);
        OnPropertyChanged(nameof(HasSpaceInfo));
        OnPropertyChanged(nameof(UsedFraction));
        OnPropertyChanged(nameof(UsedLength));
        OnPropertyChanged(nameof(FreeLength));
        OnPropertyChanged(nameof(IsAlmostFull));
        OnPropertyChanged(nameof(SpaceText));
        OnPropertyChanged(nameof(DriveToolTip));
        OnPropertyChanged("Item[]");
    }

    public void SetDriveFacts(DriveFacts facts)
    {
        if (_facts == facts) return;
        _facts = facts;
        OnPropertyChanged(nameof(DriveSummary));
        OnPropertyChanged(nameof(DriveToolTip));
    }

    // the columns follow the live numbers rather than what the shell said when they were first read
    private void PutDriveProperties(Dictionary<string, PropertyValue> props)
    {
        if (_space is not { } s) return;
        foreach (var (key, bytes) in new[] { ("System.Capacity", s.Total), ("System.FreeSpace", s.Free) })
            if (props.ContainsKey(key)) props[key] = new PropertyValue(FormatSizeShort((long)bytes), (long)bytes);
        if (props.ContainsKey(ColumnCatalog.SpaceUsed)) props[ColumnCatalog.SpaceUsed] = new PropertyValue(UsedFraction.ToString("P0"), UsedFraction);
    }

    // ---------- Grouping (set by the tab before the list is published) ----------

    public string GroupKey { get; set; } = "";
    public int GroupRank { get; set; }

    /// <summary>Hidden and cut items are drawn faded, as in Explorer.</summary>
    public double ItemOpacity => _entry.IsHidden || CutItems.IsCut(_entry.Path) ? 0.55 : 1.0;

    public void RefreshOpacity() => OnPropertyChanged(nameof(ItemOpacity));

    public int IconIndex => _iconIndex;

    public ImageSource? Icon
    {
        get
        {
            if (_entry.NeedsRealIcon && !_realIconRequested) RequestRealIcon();
            return IconCache.Get(_iconIndex);
        }
    }

    /// <summary>Size of <see cref="LargeImage"/> for the current view; 0 when the view only uses small icons.</summary>
    public int ImageSize
    {
        get => _imageSize;
        set
        {
            if (_imageSize == value) return;
            _imageSize = value;
            _thumbRequested = false;
            OnPropertyChanged(nameof(LargeImage));
        }
    }

    /// <summary>Thumbnail (or big icon) for icon, tile and content views. Shows the icon at once and swaps in the
    /// shell thumbnail when it's ready; only requested for items that are actually on screen.</summary>
    public ImageSource? LargeImage
    {
        get
        {
            var size = _imageSize;
            if (size <= 0) return Icon;
            var pixels = UiScale.Pixels(size);
            // the shell's folder thumbnail would cover the drawn folder
            if (DrawnFolder)
            {
                if (_entry.NeedsRealIcon && !_realIconRequested) RequestRealIcon();
                return IconCache.Get(_iconIndex, pixels);
            }
            if (_thumb is not null && _thumbFor == pixels) return _thumb;
            var key = ThumbnailService.KeyOf(_entry);
            if (ThumbnailService.TryGet(key, pixels) is { } cached)
            {
                _thumb = cached;
                _thumbFor = pixels;
                return cached;
            }
            if (!_thumbRequested)
            {
                _thumbRequested = true;
                ThumbnailService.Request(key, _entry.Path, _entry.Path is null ? _entry.Pidl : null, pixels, image =>
                {
                    if (image is null || size != _imageSize || DrawnFolder || key != ThumbnailService.KeyOf(_entry)) return;
                    _thumb = image;
                    _thumbFor = pixels;
                    ThumbnailArriving = true;
                    OnPropertyChanged(nameof(LargeImage));
                    ThumbnailArriving = false;
                }, () => _thumbRequested = false);
            }
            if (_entry.NeedsRealIcon && !_realIconRequested) RequestRealIcon();
            return IconCache.Get(_iconIndex, pixels);
        }
    }

    // the image changes because its thumbnail came, not because the row shows another item
    public bool ThumbnailArriving { get; private set; }

    private bool DrawnFolder => _entry.IsFolder && FolderIcon.Replaces(_iconIndex);

    public void RefreshIcon()
    {
        if (_iconIndex != ShellInfoCache.CachedFolderIconIndex) return;
        _thumb = null;
        _thumbRequested = false;
        OnPropertyChanged(nameof(Icon));
        OnPropertyChanged(nameof(LargeImage));
    }

    public void RefreshImage()
    {
        if (_imageSize <= 0) return;
        _thumbRequested = false;
        OnPropertyChanged(nameof(LargeImage));
    }
    private bool _isDropTarget;

    /// <summary>A drag is hovering this item and would drop into it.</summary>
    public bool IsDropTarget
    {
        get => _isDropTarget;
        set => Set(ref _isDropTarget, value);
    }

    public bool IsRenaming
    {
        get => _isRenaming;
        set => Set(ref _isRenaming, value);
    }

    public string EditName
    {
        get => _editName;
        set => Set(ref _editName, value);
    }

    public void Update(FolderEntry entry)
    {
        if (entry.Pidl is null && _entry.Pidl is not null && string.Equals(entry.Path, _entry.Path, StringComparison.OrdinalIgnoreCase))
            entry.Pidl = _entry.Pidl;
        _entry = entry;
        _iconIndex = entry.IconIndex;
        _realIconRequested = false;
        if (entry.Path is not null) ThumbnailService.Invalidate(entry.Path);
        _thumb = null;
        _thumbRequested = false;
        _props = null;
        OnPropertyChanged(string.Empty);
    }

    public void RefreshDisplay() => OnPropertyChanged(nameof(DisplayName));

    private void RequestRealIcon()
    {
        _realIconRequested = true;
        var path = _entry.Path;
        if (path is null) return;
        var dispatcher = Application.Current.Dispatcher;
        StaWorkerPool.Icons.Run(() => ShellInfoCache.GetIconIndexForPath(path)).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && t.Result >= 0 && t.Result != _iconIndex)
                dispatcher.BeginInvoke(() =>
                {
                    _iconIndex = t.Result;
                    OnPropertyChanged(nameof(Icon));
                    if (_thumb is null) OnPropertyChanged(nameof(LargeImage));
                });
        }, TaskScheduler.Default);
    }

    public static string FormatSize(long bytes) => SizeFormat.Format(bytes);

    public static string FormatSizeShort(long bytes) => SizeFormat.FormatWithBytes(bytes);
}
