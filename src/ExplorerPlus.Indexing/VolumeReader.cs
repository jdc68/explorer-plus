using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ExplorerPlus.Interop;
using Microsoft.Win32.SafeHandles;

namespace ExplorerPlus.Indexing;

public enum VolumeState : byte { Scanning, Ready, Failed }

/// <summary>
/// Keeps one NTFS volume's <see cref="VolumeIndex"/> current from the USN change journal. The index is saved with its
/// journal position when the service stops, so a start only reads what changed since. The whole MFT is read only when
/// there is no saved index or the journal no longer reaches back to it, at background priority and with the old index
/// searchable meanwhile. Needs administrator rights (the index service runs as LocalSystem).
/// </summary>
public sealed class VolumeReader : IDisposable
{
    private const int BufferSize = 1 << 20;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(15);

    // journal bytes: a stop with less than this left unsaved just replays it next time
    private const long WorthSaving = 64 << 10;

    // and this much is saved while running, before the journal (32 MB by default) can drop it after a crash
    private const long MustSave = 12 << 20;

    /// <summary>Where failures are reported in full (the service's log).</summary>
    public static Action<string>? Log { get; set; }

    /// <summary>Told about each open volume handle, so the service can let go of it when the drive is ejected.</summary>
    public static Func<SafeFileHandle, string, IDisposable?>? Guard { get; set; }

    private readonly CancellationTokenSource _cts = new();
    private readonly string? _snapshot;
    private Task? _task;
    private bool _quiet;
    private ulong _journalId;
    private long _usn, _savedUsn; // what the index and the saved one are current to

    /// <param name="snapshotFolder">Where the index is kept between runs; null keeps it in memory only.</param>
    public VolumeReader(string root, string volumeName, string? snapshotFolder = null)
    {
        Root = root;
        VolumeName = volumeName;
        if (snapshotFolder is not null) _snapshot = Path.Combine(snapshotFolder, SnapshotName(volumeName));
    }

    // \\?\Volume{guid}\ -> guid.idx
    private static string SnapshotName(string volumeName)
    {
        int from = volumeName.IndexOf('{') + 1, to = volumeName.IndexOf('}');
        return (to > from ? volumeName[from..to] : "volume") + ".idx";
    }

    /// <summary>Drive root, such as <c>C:\</c>.</summary>
    public string Root { get; }

    /// <summary>The volume's GUID path (<c>\\?\Volume{...}\</c>), which identifies it across drive letters.</summary>
    public string VolumeName { get; }

    public VolumeIndex? Index { get; private set; }
    public VolumeState State { get; private set; } = VolumeState.Scanning;
    public string? Error { get; private set; }

    public void Start() =>
        _task = Task.Factory.StartNew(() => Run(_cts.Token), _cts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    public void Stop() => _cts.Cancel();

    public void Dispose()
    {
        Stop();
        try { _task?.Wait(StopTimeout); } catch { }
        _cts.Dispose();
    }

    private void Run(CancellationToken ct)
    {
        var buffer = GC.AllocateUninitializedArray<byte>(BufferSize, pinned: true);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var volume = VolumeNative.CreateFileW(@"\\.\" + Root.TrimEnd('\\'), VolumeNative.GENERIC_READ,
                    VolumeNative.FILE_SHARE_READ | VolumeNative.FILE_SHARE_WRITE, IntPtr.Zero, VolumeNative.OPEN_EXISTING, 0, IntPtr.Zero);
                if (volume.IsInvalid) throw new Win32Exception();
                using var guard = Guard?.Invoke(volume, VolumeName);
                SetQuiet(true); // until the index is current, so starting up never competes with what the user does
                var journal = QueryJournal(volume);
                using var root = OpenRoot(out var info);
                if (Index is null) LoadSnapshot(info);
                if (Index is null || !Covers(journal))
                {
                    var index = Scan(volume, info, buffer, ct);
                    (_journalId, _usn) = (journal.UsnJournalID, journal.NextUsn);
                    Index = index;
                    State = VolumeState.Ready;
                    Error = null;
                    SaveSnapshot();
                    _ = Task.Run(FreeMemory, CancellationToken.None);
                }
                Error = null;
                Follow(volume, root, Index, buffer, ct); // returns when stopped or when the journal needs a fresh scan
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                State = Index is null ? VolumeState.Failed : State;
                Error = ex.Message;
                Log?.Invoke($"{Root}: {ex}");
                ct.WaitHandle.WaitOne(RetryInterval);
            }
        }
    }

    // a scan leaves a few hundred MB of garbage behind, which an idle service would hold on to
    internal static void FreeMemory() => GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);

    private void SetQuiet(bool on)
    {
        if (on == _quiet) return;
        _quiet = on;
        VolumeNative.SetThreadPriority(VolumeNative.GetCurrentThread(), on ? VolumeNative.THREAD_MODE_BACKGROUND_BEGIN : VolumeNative.THREAD_MODE_BACKGROUND_END);
    }

    // whether the journal still holds every change since the index was current
    private bool Covers(in USN_JOURNAL_DATA_V0 journal) =>
        journal.UsnJournalID == _journalId && _usn >= journal.FirstUsn && _usn <= journal.NextUsn;

    private void LoadSnapshot(in BY_HANDLE_FILE_INFORMATION root)
    {
        if (_snapshot is null) return;
        try
        {
            var sw = Stopwatch.StartNew();
            if (VolumeIndex.Load(_snapshot, Root, ReferenceOf(root), root.VolumeSerialNumber, out _journalId, out _usn) is not { } index) return;
            _savedUsn = _usn;
            Index = index;
            State = VolumeState.Ready;
            Log?.Invoke($"{Root}: loaded {index.Count:N0} items in {sw.ElapsedMilliseconds:N0} ms, about {index.MemoryBytes >> 20} MB");
        }
        catch (Exception ex) { Log?.Invoke($"{Root}: saved index not used: {ex.Message}"); }
    }

    private void SaveSnapshot()
    {
        if (_snapshot is null || Index is not { } index) return;
        try
        {
            var sw = Stopwatch.StartNew();
            index.Save(_snapshot, _journalId, _usn);
            Log?.Invoke($"{Root}: saved in {sw.ElapsedMilliseconds:N0} ms, {new FileInfo(_snapshot).Length >> 20} MB");
        }
        catch (Exception ex) { Log?.Invoke($"{Root}: index not saved: {ex.Message}"); }
        _savedUsn = _usn; // after a failure too, so it isn't tried again on every change
    }

    private static unsafe USN_JOURNAL_DATA_V0 QueryJournal(SafeFileHandle volume)
    {
        USN_JOURNAL_DATA_V0 data;
        if (VolumeNative.DeviceIoControl(volume, VolumeNative.FSCTL_QUERY_USN_JOURNAL, null, 0, &data, sizeof(USN_JOURNAL_DATA_V0), out _, IntPtr.Zero))
            return data;
        var error = Marshal.GetLastWin32Error();
        if (error != VolumeNative.ERROR_JOURNAL_NOT_ACTIVE) throw new Win32Exception(error);

        // No journal on this volume yet: create one the size Windows uses by default for C:.
        var create = new CREATE_USN_JOURNAL_DATA { MaximumSize = 32UL << 20, AllocationDelta = 8UL << 20 };
        if (!VolumeNative.DeviceIoControl(volume, VolumeNative.FSCTL_CREATE_USN_JOURNAL, &create, sizeof(CREATE_USN_JOURNAL_DATA), null, 0, out _, IntPtr.Zero))
            throw new Win32Exception();
        if (!VolumeNative.DeviceIoControl(volume, VolumeNative.FSCTL_QUERY_USN_JOURNAL, null, 0, &data, sizeof(USN_JOURNAL_DATA_V0), out _, IntPtr.Zero))
            throw new Win32Exception();
        return data;
    }

    private SafeFileHandle OpenRoot(out BY_HANDLE_FILE_INFORMATION info)
    {
        var root = VolumeNative.CreateFileW(Root, VolumeNative.FILE_READ_ATTRIBUTES,
            VolumeNative.FILE_SHARE_READ | VolumeNative.FILE_SHARE_WRITE | VolumeNative.FILE_SHARE_DELETE, IntPtr.Zero,
            VolumeNative.OPEN_EXISTING, VolumeNative.FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
        if (!root.IsInvalid && VolumeNative.GetFileInformationByHandle(root, out info)) return root;
        var error = Marshal.GetLastWin32Error();
        root.Dispose();
        throw new Win32Exception(error);
    }

    private static ulong ReferenceOf(in BY_HANDLE_FILE_INFORMATION info) => ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;

    private VolumeIndex Scan(SafeFileHandle volume, in BY_HANDLE_FILE_INFORMATION root, byte[] buffer, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        VolumeIndex index;
        try { index = ScanTable(volume, root, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // names still work, folder sizes just aren't instant
            Log?.Invoke($"{Root}: can't read the MFT itself: {ex}");
            index = ScanNames(volume, root, buffer, ct);
        }
        Log?.Invoke($"{Root}: read {index.Count:N0} items in {sw.ElapsedMilliseconds:N0} ms, about {index.MemoryBytes >> 20} MB");
        return index;
    }

    // names, sizes and times in one pass over the disk
    internal VolumeIndex ScanTable(SafeFileHandle volume, in BY_HANDLE_FILE_INFORMATION root, CancellationToken ct)
    {
        // the read goes past the file system, so what it still holds in memory goes to the disk first
        using (var flush = VolumeNative.CreateFileW(@"\\.\" + Root.TrimEnd('\\'), VolumeNative.GENERIC_READ | VolumeNative.GENERIC_WRITE,
                   VolumeNative.FILE_SHARE_READ | VolumeNative.FILE_SHARE_WRITE, IntPtr.Zero, VolumeNative.OPEN_EXISTING, 0, IntPtr.Zero))
            if (flush.IsInvalid || !VolumeNative.FlushFileBuffers(flush)) Log?.Invoke($"{Root}: not flushed: {new Win32Exception().Message}");

        var index = new VolumeIndex(Root, ReferenceOf(root), root.VolumeSerialNumber, RecordCountHint(volume));
        var mft = MftReader.Read(volume, index, ct);
        index.FinishScan();
        if (index.Count == 0) throw new InvalidDataException("No names in the MFT.");
        index.ApplySizes(mft.Sizes, mft.Modified, mft.Created);
        return index;
    }

    internal unsafe VolumeIndex ScanNames(SafeFileHandle volume, in BY_HANDLE_FILE_INFORMATION root, byte[] buffer, CancellationToken ct)
    {
        var index = new VolumeIndex(Root, ReferenceOf(root), root.VolumeSerialNumber, RecordCountHint(volume));
        var request = new MFT_ENUM_DATA_V0 { StartFileReferenceNumber = 0, LowUsn = 0, HighUsn = long.MaxValue };
        index.EnterWrite();
        try
        {
            fixed (byte* buf = buffer)
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!VolumeNative.DeviceIoControl(volume, VolumeNative.FSCTL_ENUM_USN_DATA, &request, sizeof(MFT_ENUM_DATA_V0), buf, buffer.Length, out var read, IntPtr.Zero))
                    {
                        var error = Marshal.GetLastWin32Error();
                        if (error == VolumeNative.ERROR_HANDLE_EOF) break;
                        throw new Win32Exception(error);
                    }
                    if (read <= 8) break;
                    request.StartFileReferenceNumber = *(ulong*)buf;
                    for (var offset = 8; offset < read;)
                    {
                        var record = buf + offset;
                        var length = *(uint*)record;
                        if (length == 0) break;
                        if (*(ushort*)(record + UsnRecord.MajorVersion) == 2) Apply(index, record, scanning: true);
                        offset += (int)length;
                    }
                }
            }
        }
        finally { index.ExitWrite(); }
        return index;
    }

    private static unsafe int RecordCountHint(SafeFileHandle volume)
    {
        var data = stackalloc byte[VolumeNative.NtfsVolumeDataSize];
        if (!VolumeNative.DeviceIoControl(volume, VolumeNative.FSCTL_GET_NTFS_VOLUME_DATA, null, 0, data, VolumeNative.NtfsVolumeDataSize, out _, IntPtr.Zero))
            return 1 << 16;
        var mftBytes = *(long*)(data + VolumeNative.NtfsMftValidDataLength);
        var recordSize = *(uint*)(data + VolumeNative.NtfsBytesPerFileRecordSegment);
        return recordSize == 0 ? 1 << 16 : (int)Math.Clamp(mftBytes / recordSize + 1024, 1 << 16, int.MaxValue - 1);
    }

    private unsafe void Follow(SafeFileHandle volume, SafeFileHandle root, VolumeIndex index, byte[] buffer, CancellationToken ct)
    {
        var request = new READ_USN_JOURNAL_DATA_V0
        {
            StartUsn = _usn,
            ReasonMask = 0xFFFFFFFF,
            UsnJournalID = _journalId,
        };
        var changed = new HashSet<ulong>();
        fixed (byte* buf = buffer)
        {
            while (!ct.IsCancellationRequested)
            {
                if (!VolumeNative.DeviceIoControl(volume, VolumeNative.FSCTL_READ_USN_JOURNAL, &request, sizeof(READ_USN_JOURNAL_DATA_V0), buf, buffer.Length, out var read, IntPtr.Zero))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error is VolumeNative.ERROR_JOURNAL_ENTRY_DELETED or VolumeNative.ERROR_JOURNAL_NOT_ACTIVE or VolumeNative.ERROR_JOURNAL_DELETE_IN_PROGRESS)
                    {
                        _journalId = 0; // changes were lost: scan again
                        return;
                    }
                    throw new Win32Exception(error);
                }
                if (read < 8) throw new InvalidDataException("Empty answer from the change journal.");
                var next = *(long*)buf;
                if (read == 8 || next == request.StartUsn)
                {
                    SetQuiet(false);
                    ct.WaitHandle.WaitOne(PollInterval);
                    continue;
                }
                request.StartUsn = next;
                index.EnterWrite();
                try
                {
                    for (var offset = 8; offset < read;)
                    {
                        var record = buf + offset;
                        var length = *(uint*)record;
                        if (length == 0) break;
                        if (*(ushort*)(record + UsnRecord.MajorVersion) == 2)
                        {
                            Apply(index, record, scanning: false);
                            if (index.HasSizes && SizeMayHaveChanged(*(uint*)(record + UsnRecord.Reason)))
                                changed.Add(*(ulong*)(record + UsnRecord.FileReferenceNumber));
                        }
                        offset += (int)length;
                    }
                }
                finally { index.ExitWrite(); }
                if (changed.Count > 0) RefreshSizes(index, root, changed);
                _usn = next;
                if (_usn - _savedUsn > MustSave) SaveSnapshot();
            }
        }
        SetQuiet(false);
        if (_usn - _savedUsn > WorthSaving) SaveSnapshot();
    }

    private static bool SizeMayHaveChanged(uint reason) =>
        (reason & UsnRecord.REASON_CLOSE) != 0 && (reason & UsnRecord.REASON_FILE_DELETE) == 0 &&
        (reason & (UsnRecord.REASON_DATA_OVERWRITE | UsnRecord.REASON_DATA_EXTEND | UsnRecord.REASON_DATA_TRUNCATION |
                   UsnRecord.REASON_BASIC_INFO_CHANGE | UsnRecord.REASON_FILE_CREATE | UsnRecord.REASON_RENAME_NEW_NAME)) != 0;

    // the journal says what changed, not the new size, so ask the file itself
    private static void RefreshSizes(VolumeIndex index, SafeFileHandle volumeHint, HashSet<ulong> references)
    {
        var infos = new List<(ulong Reference, long Size, long Modified, long Created)>(references.Count);
        foreach (var reference in references)
        {
            var id = new FILE_ID_DESCRIPTOR { Size = 24, Type = 0, FileId = (long)reference };
            using var handle = VolumeNative.OpenFileById(volumeHint, ref id, VolumeNative.FILE_READ_ATTRIBUTES,
                VolumeNative.FILE_SHARE_READ | VolumeNative.FILE_SHARE_WRITE | VolumeNative.FILE_SHARE_DELETE, IntPtr.Zero, VolumeNative.FILE_FLAG_BACKUP_SEMANTICS);
            if (handle.IsInvalid || !VolumeNative.GetFileInformationByHandle(handle, out var info)) continue;
            infos.Add((reference, ((long)info.FileSizeHigh << 32) | info.FileSizeLow, info.LastWriteTime, info.CreationTime));
        }
        references.Clear();
        if (infos.Count == 0) return;
        index.EnterWrite();
        try
        {
            foreach (var (reference, size, modified, created) in infos) index.SetFileInfo(reference, size, modified, created);
        }
        finally { index.ExitWrite(); }
    }

    private static unsafe void Apply(VolumeIndex index, byte* record, bool scanning)
    {
        var reference = *(ulong*)(record + UsnRecord.FileReferenceNumber);
        if (!scanning)
        {
            var reason = *(uint*)(record + UsnRecord.Reason);
            if ((reason & UsnRecord.REASON_FILE_DELETE) != 0)
            {
                index.Remove(reference);
                return;
            }
            // The old name is followed by a record with the new one.
            if ((reason & UsnRecord.REASON_RENAME_OLD_NAME) != 0) return;
        }
        var parent = *(ulong*)(record + UsnRecord.ParentFileReferenceNumber);
        var attributes = *(uint*)(record + UsnRecord.FileAttributes);
        var nameLength = *(ushort*)(record + UsnRecord.FileNameLength) / 2;
        var nameOffset = *(ushort*)(record + UsnRecord.FileNameOffset);
        index.Upsert(reference, parent, new ReadOnlySpan<char>(record + nameOffset, nameLength), attributes);
    }
}
