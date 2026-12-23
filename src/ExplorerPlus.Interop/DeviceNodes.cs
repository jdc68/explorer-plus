using System.Runtime.InteropServices;

namespace ExplorerPlus.Interop;

[StructLayout(LayoutKind.Sequential)]
public struct SP_DEVICE_INTERFACE_DATA
{
    public int cbSize;
    public Guid InterfaceClassGuid;
    public int Flags;
    public IntPtr Reserved;
}

[StructLayout(LayoutKind.Sequential)]
public struct SP_DEVINFO_DATA
{
    public int cbSize;
    public Guid ClassGuid;
    public uint DevInst;
    public IntPtr Reserved;
}

public enum PNP_VETO_TYPE
{
    TypeUnknown, LegacyDevice, PendingClose, WindowsApp, WindowsService, OutstandingOpen, Device, Driver,
    IllegalDeviceRequest, InsufficientPower, NonDisableable, LegacyDriver, InsufficientRights, AlreadyRemoved,
}

public static class DeviceNodes
{
    public static readonly Guid GUID_DEVINTERFACE_DISK = new("53F56307-B6BF-11D0-94F2-00A0C91EFB8B");
    public const uint DIGCF_PRESENT = 0x2, DIGCF_DEVICEINTERFACE = 0x10;
    public const int CR_SUCCESS = 0;
    public const uint FILE_DEVICE_DISK = 7;
    public const int MaxVetoName = 260;

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr SetupDiGetClassDevsW(in Guid classGuid, string? enumerator, IntPtr parent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr deviceInfo, in Guid interfaceClass, uint index, ref SP_DEVICE_INTERFACE_DATA data);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern unsafe bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, in SP_DEVICE_INTERFACE_DATA data, void* detail, int size, out int needed, ref SP_DEVINFO_DATA device);

    [DllImport("setupapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [DllImport("cfgmgr32.dll")]
    public static extern int CM_Get_Parent(out uint parent, uint device, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    public static extern int CM_Request_Device_EjectW(uint device, out PNP_VETO_TYPE vetoType, [Out] char[] vetoName, int length, uint flags);
}

[StructLayout(LayoutKind.Sequential)]
public struct DEV_BROADCAST_HANDLE
{
    public int Size;
    public int DeviceType;
    public int Reserved;
    public IntPtr Handle;
    public IntPtr Notification;
    public Guid EventGuid;
    public int NameOffset;
    public int Data;
}

public static class DeviceEvents
{
    public const int DBT_DEVTYP_HANDLE = 6;
    public const uint DBT_DEVICEQUERYREMOVE = 0x8001;
    public const uint DEVICE_NOTIFY_SERVICE_HANDLE = 1;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr RegisterDeviceNotificationW(IntPtr recipient, in DEV_BROADCAST_HANDLE filter, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnregisterDeviceNotification(IntPtr notification);
}
