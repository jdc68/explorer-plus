using System.Runtime.InteropServices;
using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Shell;

public enum FileOpKind { Rename, Move, Copy, Delete, New }

/// <param name="Source">Path of the item before the operation (null for new items).</param>
/// <param name="Result">Path of the item afterwards (null when deleted).</param>
/// <param name="RecycledItem">For a delete that went to the Recycle Bin: the item inside the bin.</param>
/// <param name="WholeTree">A folder whose contents have no entries of their own.</param>
/// <param name="Existed">The name was taken before: a merged folder or a replaced file.</param>
public sealed record FileOpEntry(FileOpKind Kind, string? Source, string? Result, Pidl? RecycledItem = null, bool WholeTree = false, bool Existed = false);

// Destination is where a copy, move or rename was going, which may be what was held open (a replace)
public sealed record FileOpFailure(FileOpKind Kind, string? Source, string? Destination, int HResult);

/// <summary>Collects what an IFileOperation really did (final names after collisions, Recycle Bin items) so it can be undone.</summary>
[ComVisible(true)]
public sealed class FileOpLog : IFileOperationProgressSink
{
    // ERROR_FILE_INVALID: a move between drives left the original where it was
    public const int ChangedWhileMoving = unchecked((int)0x800703EE);

    private readonly List<FileOpEntry> _entries = [];
    private readonly List<FileOpFailure> _failures = [];
    private readonly Dictionary<string, bool> _targets = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _stopped;

    /// <summary>Raised on the operation's thread with the share of work done (0…1), for taskbar progress.</summary>
    public event Action<double>? Progress;

    public IReadOnlyList<FileOpEntry> Entries
    {
        get { lock (_entries) return _entries.ToList(); }
    }

    // errors, and items cancelled or skipped in the shell's in-use dialog (those report COPYENGINE_S_PENDING first)
    public IReadOnlyList<FileOpFailure> Failures
    {
        get { lock (_failures) return _failures.ToList(); }
    }

    public bool HasFailures
    {
        get { lock (_failures) return _failures.Count > 0; }
    }

    // Success codes that still mean "this item is now where the log says, and wasn't there before".
    private const int DontProcessChildren = 0x00270008; // a rename or whole-folder move/copy
    private const int KeepBoth = 0x0027000C;
    private const int CollisionResolved = 0x0027000E;
    private const int UserIgnored = 0x00270005;

    private void Fail(int hr, FileOpKind kind, string? source, string? destination)
    {
        if (hr >= 0 && hr != UserIgnored) return;
        lock (_failures) _failures.Add(new FileOpFailure(kind, source, destination, hr));
    }

    private static string? Target(IShellItem? folder, string? name, string? source)
    {
        var dir = PathOf(folder);
        name ??= source is null ? null : Path.GetFileName(source.TrimEnd('\\'));
        return dir is null || string.IsNullOrEmpty(name) ? null : Path.Combine(dir, name);
    }

    // whether a name was taken before the operation reached it; the first look counts, later ones may see our own item
    private void NoteTarget(IShellItem? item, IShellItem? folder, string? name)
    {
        if (PathOf(folder) is not { } dir) return;
        if (Target(folder, name, PathOf(item)) is { } target)
        {
            if (!_targets.ContainsKey(target)) _targets[target] = Path.Exists(target);
            return;
        }
        // an item inside a zip or on a phone doesn't tell its file name
        if (!_targets.TryAdd(dir + @"\*", true)) return;
        try
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(dir, "*", new EnumerationOptions { AttributesToSkip = 0 }))
                _targets.TryAdd(path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private bool Existed(string? result) => result is not null && _targets.TryGetValue(result, out var existed) && existed;

    private void Add(int hr, FileOpEntry entry)
    {
        // other COPYENGINE_S_* codes mean skipped; merged and replaced come as S_OK, see NoteTarget
        if (hr is not (0 or DontProcessChildren or KeepBoth or CollisionResolved)) return;
        lock (_entries) _entries.Add(entry);
    }

    /// <summary>Entries not nested inside another entry's item (a copied folder also reports each file in it).</summary>
    public IReadOnlyList<FileOpEntry> TopLevel(FileOpKind kind) => Outermost(Entries.Where(e => e.Kind == kind).ToList());

    // what an undo may take away: not the merged folders and replaced files, but the new items inside them
    public IReadOnlyList<FileOpEntry> Created(FileOpKind kind) =>
        Outermost(Entries.Where(e => e.Kind == kind && !e.Existed).DistinctBy(e => e.Result ?? e.Source, StringComparer.OrdinalIgnoreCase).ToList());

    private static IReadOnlyList<FileOpEntry> Outermost(List<FileOpEntry> all)
    {
        var sources = all.Select(e => e.Source).OfType<string>().Select(Trim).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var results = all.Select(e => e.Result).OfType<string>().Select(Trim).ToHashSet(StringComparer.OrdinalIgnoreCase);
        static string Trim(string p) => p.TrimEnd('\\');
        static bool UnderAny(string? path, HashSet<string> roots)
        {
            for (var dir = path is null ? null : Path.GetDirectoryName(Trim(path)); dir is not null; dir = Path.GetDirectoryName(dir))
                if (roots.Contains(Trim(dir))) return true;
            return false;
        }
        return all.Where(e => !UnderAny(e.Source, sources) && !UnderAny(e.Result, results)).ToList();
    }

    internal void RecordMove(string source, string result)
    {
        lock (_entries) _entries.Add(new FileOpEntry(FileOpKind.Move, source, result));
    }

    internal void RecordCopy(string source, string result)
    {
        lock (_entries) _entries.Add(new FileOpEntry(FileOpKind.Copy, source, result, WholeTree: true));
    }

    internal void RecordDelete(string source, Pidl? recycled)
    {
        lock (_entries) _entries.Add(new FileOpEntry(FileOpKind.Delete, source, null, recycled));
    }

    internal void RecordFailure(FileOpKind kind, string source, int hr)
    {
        lock (_failures) _failures.Add(new FileOpFailure(kind, source, null, hr));
    }

    internal void ReportProgress(double fraction) => Progress?.Invoke(Math.Clamp(fraction, 0, 1));

    // the shell stops before its next item or chunk, as with Cancel in its progress window
    public void Stop() => _stopped = true;

    public bool IsStopped => _stopped;

    private int Go => _stopped ? HResult.COPYENGINE_E_USER_CANCELLED : 0;

    private static string? PathOf(IShellItem? item) => item is null ? null : ShellNative.GetName(item, SIGDN.FILESYSPATH);

    private static Pidl? PidlOf(IShellItem? item)
    {
        if (item is null || Shell32.SHGetIDListFromObject(item, out var pidl) != 0 || pidl == IntPtr.Zero) return null;
        return Pidl.TakeNative(pidl);
    }

    public int StartOperations() => 0;
    public int FinishOperations(int hrResult) => 0;
    public int PreRenameItem(uint dwFlags, IShellItem? psiItem, string? pszNewName) => Go;

    public int PostRenameItem(uint dwFlags, IShellItem? psiItem, string? pszNewName, int hrRename, IShellItem? psiNewlyCreated)
    {
        var source = PathOf(psiItem);
        Add(hrRename, new FileOpEntry(FileOpKind.Rename, source, PathOf(psiNewlyCreated)));
        Fail(hrRename, FileOpKind.Rename, source,
            source is not null && pszNewName is not null && Path.GetDirectoryName(source.TrimEnd('\\')) is { } dir ? Path.Combine(dir, pszNewName) : null);
        return 0;
    }

    public int PreMoveItem(uint dwFlags, IShellItem? psiItem, IShellItem? psiDestinationFolder, string? pszNewName)
    {
        NoteTarget(psiItem, psiDestinationFolder, pszNewName);
        return Go;
    }

    public int PostMoveItem(uint dwFlags, IShellItem? psiItem, IShellItem? psiDestinationFolder, string? pszNewName, int hrMove, IShellItem? psiNewlyCreated)
    {
        var source = PathOf(psiItem);
        var result = PathOf(psiNewlyCreated);
        Add(hrMove, new FileOpEntry(FileOpKind.Move, source, result, Existed: Existed(result)));
        Fail(hrMove, FileOpKind.Move, source, Target(psiDestinationFolder, pszNewName, source));
        return 0;
    }

    public int PreCopyItem(uint dwFlags, IShellItem? psiItem, IShellItem? psiDestinationFolder, string? pszNewName)
    {
        NoteTarget(psiItem, psiDestinationFolder, pszNewName);
        return Go;
    }

    public int PostCopyItem(uint dwFlags, IShellItem? psiItem, IShellItem? psiDestinationFolder, string? pszNewName, int hrCopy, IShellItem? psiNewlyCreated)
    {
        var source = PathOf(psiItem);
        var result = PathOf(psiNewlyCreated);
        Add(hrCopy, new FileOpEntry(FileOpKind.Copy, source, result, WholeTree: hrCopy == DontProcessChildren, Existed: Existed(result)));
        Fail(hrCopy, FileOpKind.Copy, source, Target(psiDestinationFolder, pszNewName, source));
        return 0;
    }

    public int PreDeleteItem(uint dwFlags, IShellItem? psiItem) => Go;

    public int PostDeleteItem(uint dwFlags, IShellItem? psiItem, int hrDelete, IShellItem? psiNewlyCreated)
    {
        var source = PathOf(psiItem);
        Add(hrDelete, new FileOpEntry(FileOpKind.Delete, source, null, PidlOf(psiNewlyCreated)));
        Fail(hrDelete, FileOpKind.Delete, source, null);
        return 0;
    }

    public int PreNewItem(uint dwFlags, IShellItem? psiDestinationFolder, string? pszNewName) => Go;

    public int PostNewItem(uint dwFlags, IShellItem? psiDestinationFolder, string? pszNewName, string? pszTemplateName, uint dwFileAttributes, int hrNew, IShellItem? psiNewItem)
    {
        Add(hrNew, new FileOpEntry(FileOpKind.New, null, PathOf(psiNewItem)));
        return 0;
    }

    public int UpdateProgress(uint iWorkTotal, uint iWorkSoFar)
    {
        if (iWorkTotal > 0) Progress?.Invoke(Math.Clamp((double)iWorkSoFar / iWorkTotal, 0, 1));
        return Go;
    }
    public int ResetTimer() => 0;
    public int PauseTimer() => 0;
    public int ResumeTimer() => 0;
}
