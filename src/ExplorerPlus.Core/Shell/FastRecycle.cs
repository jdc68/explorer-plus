using System.Buffers.Binary;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Text;
using ExplorerPlus.Interop;
using Microsoft.Win32;

namespace ExplorerPlus.Core.Shell;

internal sealed record BinSettings(bool Off, long Capacity);

internal sealed record Recycled(int Index, string Source, string BinPath);

internal static class FastRecycle
{
    private const int MaxPath = 240;
    internal const FileAttributes Cloud = FileAttributes.Offline | (FileAttributes)(FileAttr.RECALL_ON_OPEN | FileAttr.RECALL_ON_DATA_ACCESS | Pinned | Unpinned);
    private const uint Pinned = 0x80000, Unpinned = 0x100000;
    private const int ErrorFileExists = 80, ErrorAlreadyExists = 183;
    private const int EachNoticeLimit = 10;
    private const string BitBucket = @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\";
    private const string Policies = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";

    // what isn't returned is left for the shell: items that don't qualify, and any that failed
    public static IReadOnlyList<Recycled> Run(IReadOnlyList<string> sources, bool confirm, FileOpLog? log, Func<string, BinSettings?>? settings = null,
        Func<string, string?>? binFolder = null)
    {
        if (sources.Count == 0 || BinUsage.Sid.Value is null || ShellDecides(confirm)) return [];
        var plan = Plan(sources, settings ?? ReadSettings, binFolder ?? BinUsage.FolderOf);
        // like the shell: a few items one by one, more as an update of their folders
        var each = plan.Count < EachNoticeLimit;
        var done = new List<Recycled>();
        for (var i = 0; i < plan.Count; i++)
        {
            var item = plan[i];
            if (Recycle(item) is { } binPath)
            {
                done.Add(new Recycled(item.Index, item.Source, binPath));
                if (each) ShellNotify.Deleted(item.Source, item.IsFolder);
            }
            log?.ReportProgress((double)(i + 1) / plan.Count);
        }
        if (!each)
            foreach (var folder in done.Select(d => Path.GetDirectoryName(d.Source)!).Distinct(StringComparer.OrdinalIgnoreCase))
                ShellNotify.UpdateDir(folder);
        return done;
    }

    internal static BinSettings? ReadSettings(string volumeGuid)
    {
        using var key = Registry.CurrentUser.OpenSubKey(BitBucket + volumeGuid);
        // no key or no size: the shell's own default applies, so let it decide
        if (key?.GetValue("MaxCapacity") is not int megabytes) return null;
        return new BinSettings(key.GetValue("NukeOnDelete") is int nuke && nuke != 0, megabytes * 1024L * 1024);
    }

    private static bool ShellDecides(bool confirm)
    {
        if (Policy("NoRecycleFiles") is not (null or 0) || Policy("RecycleBinSize") is not null) return true;
        if (!confirm) return false;
        if (Policy("ConfirmFileDelete") is not (null or 0)) return true;
        Shell32.SHGetSettings(out var flags, Shell32.SSF_NOCONFIRMRECYCLE);
        return (flags & Shell32.SHELLFLAGSTATE_NoConfirmRecycle) == 0;
    }

    private static int? Policy(string name)
    {
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var key = hive.OpenSubKey(Policies);
            if (key?.GetValue(name) is int value) return value;
        }
        return null;
    }

    private static List<Item> Plan(IReadOnlyList<string> sources, Func<string, BinSettings?> settings, Func<string, string?> binFolder)
    {
        var plan = new List<Item>();
        var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var byFolder = new Dictionary<string, Volume?>(StringComparer.OrdinalIgnoreCase);
        var byId = new Dictionary<string, Volume?>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < sources.Count; index++)
        {
            try
            {
                var source = Normal(sources[index]);
                if (!all.Add(source)) return [];
                var name = Path.GetFileName(source);
                var parent = Path.GetDirectoryName(source);
                if (name.Length == 0 || parent is null || source.Length > MaxPath ||
                    source.Contains(@"\$Recycle.Bin", StringComparison.OrdinalIgnoreCase)) continue;
                var attributes = File.GetAttributes(source);
                if ((attributes & Cloud) != 0 || VolumeFor(parent, byFolder, byId, settings, binFolder) is not { } volume) continue;
                var isFolder = attributes.HasFlag(FileAttributes.Directory);
                var size = !isFolder ? new FileInfo(source).Length : attributes.HasFlag(FileAttributes.ReparsePoint) ? 0 : FolderSize(source);
                if (size >= 0) plan.Add(new Item(index, source, isFolder, size, volume));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }

        // an item inside another one would be gone before its turn
        foreach (var source in all)
            for (var dir = Path.GetDirectoryName(source); dir is not null; dir = Path.GetDirectoryName(dir))
                if (all.Contains(dir)) return [];

        // over the bin's size the oldest items go as Windows trims the bin; when that can't be done the shell purges or asks
        var full = new HashSet<Volume>();
        foreach (var group in plan.GroupBy(i => i.Volume))
        {
            var batch = group.Sum(i => i.Size);
            if (group.Key.Used + batch > group.Key.Capacity && !group.Key.Usage.MakeRoom(batch, group.Key.Capacity)) full.Add(group.Key);
        }
        return plan.Where(i => !full.Contains(i.Volume)).ToList();
    }

    private static Volume? VolumeFor(string folder, Dictionary<string, Volume?> byFolder, Dictionary<string, Volume?> byId, Func<string, BinSettings?> settings,
        Func<string, string?> binFolder)
    {
        if (byFolder.TryGetValue(folder, out var volume)) return volume;
        var root = new char[260];
        var id = new char[64];
        if (Kernel32.GetVolumePathNameW(folder, root, (uint)root.Length) && new string(root).TrimEnd('\0') is { Length: 3 } mount &&
            Kernel32.GetVolumeNameForVolumeMountPointW(mount, id, (uint)id.Length))
        {
            var name = new string(id).TrimEnd('\0');
            if (!byId.TryGetValue(name, out volume)) byId[name] = volume = Open(mount, name, settings, binFolder);
        }
        return byFolder[folder] = volume;
    }

    private static Volume? Open(string root, string volumeName, Func<string, BinSettings?> settings, Func<string, string?> binFolder)
    {
        if (Kernel32.GetDriveTypeW(root) != VolumeNative.DRIVE_FIXED) return null;
        var fs = new char[32];
        if (!VolumeNative.GetVolumeInformationW(root, null, 0, out _, out _, out _, fs, fs.Length) || new string(fs).TrimEnd('\0') != "NTFS") return null;
        var start = volumeName.IndexOf('{');
        var end = volumeName.IndexOf('}');
        if (start < 0 || end < start || settings(volumeName[start..(end + 1)]) is not { Off: false } bin) return null;
        if (binFolder(root) is not { } folder || !BinUsage.IsSafe(folder)) return null;
        var usage = BinUsage.For(folder);
        if (usage.Total is { } total) return new Volume(folder, bin.Capacity, total.Bytes, usage);
        var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
        if (Shell32.SHQueryRecycleBinW(root, ref info) < 0) return null;
        return new Volume(folder, bin.Capacity, info.i64Size, usage);
    }

    // total of the files inside, as the shell writes it; -1 when a cloud file is inside
    private static long FolderSize(string folder)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false };
        var entries = new FileSystemEnumerable<(long Size, FileAttributes Attributes)>(folder,
            (ref FileSystemEntry e) => (e.IsDirectory ? 0 : e.Length, e.Attributes), options)
        {
            ShouldRecursePredicate = (ref FileSystemEntry e) => (e.Attributes & FileAttributes.ReparsePoint) == 0,
        };
        long total = 0;
        foreach (var (size, attributes) in entries)
        {
            if ((attributes & Cloud) != 0) return -1;
            total += size;
        }
        return total;
    }

    private static string? Recycle(Item item)
    {
        var extension = Path.GetExtension(item.Source);
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var id = new string(Random.Shared.GetItems<char>("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789", 6));
            var info = Path.Combine(item.Volume.Folder, "$I" + id + extension);
            var target = Path.Combine(item.Volume.Folder, "$R" + id + extension);
            try
            {
                using var stream = new FileStream(info, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(InfoFile(item.Source, item.Size, DateTime.UtcNow.ToFileTimeUtc()));
            }
            catch (IOException) when (File.Exists(info)) { continue; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
            if (Kernel32.MoveFileExW(item.Source, target, 0))
            {
                item.Volume.Usage.Added(target, item.Size);
                return target;
            }
            var error = Marshal.GetLastWin32Error();
            try { File.Delete(info); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (error is not (ErrorFileExists or ErrorAlreadyExists)) return null;
        }
        return null;
    }

    // $I version 2: version, size, deletion time, path length with its null, the path
    internal static byte[] InfoFile(string path, long size, long deletedAt)
    {
        var bytes = new byte[28 + (path.Length + 1) * 2];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, 2);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), size);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16), deletedAt);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), path.Length + 1);
        Encoding.Unicode.GetBytes(path, bytes.AsSpan(28));
        return bytes;
    }

    private static string Normal(string path)
    {
        var full = Path.GetFullPath(path);
        return full.Length > 3 ? full.TrimEnd('\\') : full;
    }

    private sealed record Volume(string Folder, long Capacity, long Used, BinUsage Usage);

    private sealed record Item(int Index, string Source, bool IsFolder, long Size, Volume Volume);
}
