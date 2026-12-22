using System.Runtime.InteropServices;

namespace ExplorerPlus.Interop;

[ComImport, Guid("89BCB740-6119-101A-BCB7-00DD010655AF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public unsafe interface IFilter
{
    [PreserveSig] int Init(uint flags, uint attributeCount, IntPtr attributes, out uint resultFlags);
    [PreserveSig] int GetChunk(out STAT_CHUNK chunk);
    [PreserveSig] int GetText(ref uint length, char* buffer);
    [PreserveSig] int GetValue(out IntPtr value);
    [PreserveSig] int BindRegion(FILTERREGION region, ref Guid iid, out IntPtr result);
}

[StructLayout(LayoutKind.Sequential)]
public struct FILTERREGION
{
    public uint idChunk, cwcStart, cwcExtent;
}

[StructLayout(LayoutKind.Sequential)]
public struct STAT_CHUNK
{
    public uint idChunk;
    public int breakType;
    public uint flags;
    public uint locale;
    public Guid propertySet;
    public uint propertyKind;
    public IntPtr property;
    public uint idChunkSource, cwcStartSource, cwcLenSource;
}

public static class TextFilter
{
    public const uint IFILTER_INIT_CANON_PARAGRAPHS = 1, IFILTER_INIT_HARD_LINE_BREAKS = 2, IFILTER_INIT_CANON_HYPHENS = 4,
        IFILTER_INIT_CANON_SPACES = 8, IFILTER_INIT_APPLY_INDEX_ATTRIBUTES = 16, IFILTER_INIT_APPLY_OTHER_ATTRIBUTES = 32;
    public const uint CHUNK_TEXT = 1;
    public const int CHUNK_NO_BREAK = 0;
    public const int FILTER_E_EMBEDDING_UNAVAILABLE = unchecked((int)0x80041707), FILTER_E_LINK_UNAVAILABLE = unchecked((int)0x80041708);
    public const int FILTER_S_LAST_TEXT = 0x00041709;

    [DllImport("query.dll", CharSet = CharSet.Unicode)]
    public static extern int LoadIFilter(string path, IntPtr outer, [MarshalAs(UnmanagedType.IUnknown)] out object? filter);
}
