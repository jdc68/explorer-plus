using System.Runtime.InteropServices;
using ExplorerPlus.Interop;
using Microsoft.Win32;

namespace ExplorerPlus.Core.Shell;

public enum EjectStatus { Ejected, Refused, NotEjectable }

public sealed record EjectResult(EjectStatus Status, string? Who, IReadOnlyList<FileHolder> Holders);

public static class DriveEject
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan HolderSearch = TimeSpan.FromSeconds(10);

    internal sealed record Disk(uint Number, uint Node, uint Parent);

    // these touch the disk, so never on the UI thread
    public static bool CanEject(string root) => Find(root) is not null;

    // every letter that goes away with this one; null when it can't be ejected
    public static IReadOnlyList<string>? RootsWith(string root) => Find(root)?.Roots;

    public static EjectResult Eject(string root)
    {
        for (var attempt = 0; ; attempt++)
        {
            if (Find(root) is not { } found) return new EjectResult(EjectStatus.NotEjectable, null, []);
            foreach (var r in found.Roots) BinUsage.Release(r);
            var name = new char[DeviceNodes.MaxVetoName];
            var code = DeviceNodes.CM_Request_Device_EjectW(found.Disk.Parent, out var veto, name, name.Length, 0);
            if (code == DeviceNodes.CR_SUCCESS) return new EjectResult(EjectStatus.Ejected, null, []);
            // an indexer or antivirus often lets go a moment later
            if (attempt == 0) { Thread.Sleep(RetryDelay); continue; }
            if (NameOf(veto, new string(name).TrimEnd('\0')) is { } who) return new EjectResult(EjectStatus.Refused, who, []);
            return new EjectResult(EjectStatus.Refused, null, HoldersOn(found.Roots));
        }
    }

    // other veto types name a device or driver, which says nothing to a person
    internal static string? NameOf(PNP_VETO_TYPE type, string name)
    {
        if (type is not (PNP_VETO_TYPE.WindowsApp or PNP_VETO_TYPE.WindowsService)) return null;
        name = Path.GetFileName(name.Trim());
        return name.Length == 0 ? null : name.Equals("ExplorerPlusIndex", StringComparison.OrdinalIgnoreCase) ? "Explorer+ Index" : name;
    }

    private static IReadOnlyList<FileHolder> HoldersOn(IReadOnlyList<string> roots)
    {
        using var cts = new CancellationTokenSource(HolderSearch);
        try { return FileLocks.FindHolders(roots, cts.Token); }
        catch (OperationCanceledException) { return []; }
    }

    private static (Disk Disk, IReadOnlyList<string> Roots)? Find(string root)
    {
        if (!DriveService.IsDriveRoot(root)) return null;
        var kind = DriveService.KindOf(root);
        if (kind is not (DriveKind.Removable or DriveKind.Fixed)) return null;
        if (!DriveService.IsExternal(root, kind) || DiskNumber(root) is not { } number) return null;
        var disks = Disks();
        if (Pick(disks, number) is not { } disk) return null;
        var roots = Environment.GetLogicalDrives()
            .Where(r => DriveService.KindOf(r) is DriveKind.Removable or DriveKind.Fixed && DiskNumber(r) == number).ToList();
        return roots.Count == 0 || roots.Intersect(NeededRoots(), StringComparer.OrdinalIgnoreCase).Any() ? null : (disk, roots);
    }

    // several disks on one device are the slots of a card reader: ejecting one would take the others along
    internal static Disk? Pick(IReadOnlyList<Disk> disks, uint number) =>
        disks.FirstOrDefault(d => d.Number == number) is { } disk && disks.Count(d => d.Parent == disk.Parent) == 1 ? disk : null;

    internal static uint? DiskNumber(string root) => NumberOf(@"\\.\" + root.TrimEnd('\\'));

    // null for spanned volumes and anything that isn't a disk
    private static unsafe uint? NumberOf(string device)
    {
        using var handle = VolumeNative.CreateFileW(device, 0, VolumeNative.FILE_SHARE_READ | VolumeNative.FILE_SHARE_WRITE,
            IntPtr.Zero, VolumeNative.OPEN_EXISTING, 0, IntPtr.Zero);
        if (handle.IsInvalid) return null;
        var number = stackalloc uint[3]; // device type, device number, partition number
        return VolumeNative.DeviceIoControl(handle, VolumeNative.IOCTL_STORAGE_GET_DEVICE_NUMBER, null, 0, number, 12, out var got, IntPtr.Zero)
               && got >= 12 && number[0] == DeviceNodes.FILE_DEVICE_DISK ? number[1] : null;
    }

    internal static unsafe IReadOnlyList<Disk> Disks()
    {
        var disks = new List<Disk>();
        var set = DeviceNodes.SetupDiGetClassDevsW(DeviceNodes.GUID_DEVINTERFACE_DISK, null, IntPtr.Zero, DeviceNodes.DIGCF_PRESENT | DeviceNodes.DIGCF_DEVICEINTERFACE);
        if (set == -1) return disks;
        try
        {
            var data = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            for (uint i = 0; DeviceNodes.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, DeviceNodes.GUID_DEVINTERFACE_DISK, i, ref data); i++)
            {
                var device = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
                DeviceNodes.SetupDiGetDeviceInterfaceDetailW(set, data, null, 0, out var size, ref device);
                if (size <= 4) continue;
                var buffer = new byte[size];
                string path;
                fixed (byte* detail = buffer)
                {
                    *(int*)detail = 8; // the header's size in 64-bit processes; the path starts at 4
                    if (!DeviceNodes.SetupDiGetDeviceInterfaceDetailW(set, data, detail, size, out _, ref device)) continue;
                    path = new string((char*)(detail + 4));
                }
                if (NumberOf(path) is { } number && DeviceNodes.CM_Get_Parent(out var parent, device.DevInst, 0) == DeviceNodes.CR_SUCCESS)
                    disks.Add(new Disk(number, device.DevInst, parent));
            }
        }
        finally { DeviceNodes.SetupDiDestroyDeviceInfoList(set); }
        return disks;
    }

    // Windows, its page files, and what Explorer+ runs from and writes to
    internal static IReadOnlySet<string> NeededRoots()
    {
        var paths = new List<string>
        {
            Environment.SystemDirectory, AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        };
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management");
            if (key?.GetValue("ExistingPageFiles") is string[] files) paths.AddRange(files.Select(f => f.Replace(@"\??\", "")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return paths.Select(Path.GetPathRoot).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
