using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Shell;

public static class DiskKeys
{
    private static readonly ConcurrentDictionary<string, string> Cache = new(StringComparer.OrdinalIgnoreCase);

    // null when any path is unknown: such a job runs alone
    public static Task<HashSet<string>?> ResolveAsync(IEnumerable<string?> paths) => Task.Run(() => Resolve(paths));

    public static HashSet<string>? Resolve(IEnumerable<string?> paths)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || KeyOf(path) is not { } key) return null;
            keys.Add(key);
        }
        return keys.Count == 0 ? null : keys;
    }

    public static string? KeyOf(string path)
    {
        try
        {
            if (Host(path) is { } host) return "net:" + host.ToLowerInvariant();
            if (!IsDrivePath(path)) return null;
            var dir = path.TrimEnd('\\');
            if (Cache.TryGetValue(dir, out var cached)) return cached;
            var key = Query(path);
            if (key is not null) Cache[dir] = key;
            return key;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or COMException)
        {
            return null;
        }
    }

    public static string? Host(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return FirstSegment(path[8..]);
        if (path.StartsWith(@"\\?\") || path.StartsWith(@"\\.\")) return null;
        return path.StartsWith(@"\\") ? FirstSegment(path[2..]) : null;
    }

    private static string? FirstSegment(string rest)
    {
        var end = rest.IndexOf('\\');
        var name = end < 0 ? rest : rest[..end];
        return name.Length > 0 ? name : null;
    }

    private static bool IsDrivePath(string path)
    {
        if (path.StartsWith(@"\\?\")) path = path[4..];
        return path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\';
    }

    private static unsafe string? Query(string path)
    {
        var root = new char[260];
        if (!Kernel32.GetVolumePathNameW(path, root, (uint)root.Length)) return null;
        var mount = new string(root).TrimEnd('\0');
        if (Kernel32.GetDriveTypeW(mount) == 4) return MappedHost(mount) is { } host ? "net:" + host.ToLowerInvariant() : null;

        var id = new char[64];
        if (!Kernel32.GetVolumeNameForVolumeMountPointW(mount, id, (uint)id.Length)) return null;
        using var volume = VolumeNative.CreateFileW(new string(id).TrimEnd('\0').TrimEnd('\\'), 0,
            VolumeNative.FILE_SHARE_READ | VolumeNative.FILE_SHARE_WRITE, IntPtr.Zero, VolumeNative.OPEN_EXISTING, 0, IntPtr.Zero);
        if (volume.IsInvalid) return null;

        var number = stackalloc uint[3]; // device type, device number, partition number
        // a volume that spans disks has no single number: the call fails and the job runs alone
        if (!VolumeNative.DeviceIoControl(volume, VolumeNative.IOCTL_STORAGE_GET_DEVICE_NUMBER, null, 0, number, 12, out var got, IntPtr.Zero) || got < 12)
            return null;
        return $"disk:{number[0]}:{number[1]}";
    }

    private static string? MappedHost(string mount)
    {
        var length = 520;
        var buffer = new char[length];
        if (WNetGetConnectionW(mount.TrimEnd('\\'), buffer, ref length) != 0) return null;
        return Host(new string(buffer).TrimEnd('\0'));
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetGetConnectionW(string localName, [Out] char[] remoteName, ref int length);
}
