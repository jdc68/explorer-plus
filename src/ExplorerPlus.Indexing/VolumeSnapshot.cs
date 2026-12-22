using System.IO.Compression;
using System.Runtime.InteropServices;

namespace ExplorerPlus.Indexing;

public sealed partial class VolumeIndex
{
    private const int SnapshotMagic = 0x49504C45, SnapshotVersion = 1;

    // no lock: only the thread that writes to the index saves it
    internal void Save(string file, ulong journalId, long usn)
    {
        var records = _parent.AsSpan().LastIndexOfAnyExcept(Absent) + 1;
        var temp = file + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            using (var zip = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true))
            {
                Write(zip, [SnapshotMagic, SnapshotVersion, SerialNumber, (long)_rootReference, (long)journalId, usn, HasSizes ? 1 : 0, records, _count, _namesUsed, _namesWasted]);
                foreach (var column in Columns(records)) column.Write(zip);
                zip.Write(_names, 0, _namesUsed);
                Write(zip, [SnapshotMagic]);
            }
            stream.Flush(flushToDisk: true); // on the disk before it replaces the old one
        }
        File.Move(temp, file, overwrite: true);
    }

    /// <summary>The saved index and the journal position it is current to; null when there is none for this volume or it is damaged.</summary>
    internal static VolumeIndex? Load(string file, string root, ulong rootReference, uint serialNumber, out ulong journalId, out long usn)
    {
        journalId = 0;
        usn = 0;
        if (!File.Exists(file)) return null;
        using var zip = new GZipStream(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16), CompressionMode.Decompress);
        var header = Read(zip, 11);
        if (header[0] != SnapshotMagic || header[1] != SnapshotVersion || header[2] != serialNumber || (ulong)header[3] != rootReference) return null;
        int records = checked((int)header[7]), names = checked((int)header[9]);
        var index = new VolumeIndex(root, rootReference, serialNumber, records + records / 32 + 1024, names + SpareNames(names))
        {
            HasSizes = header[6] != 0,
            _count = (int)header[8],
            _namesUsed = names,
            _namesWasted = (int)header[10],
        };
        foreach (var column in index.Columns(records)) column.Read(zip);
        zip.ReadExactly(index._names, 0, names);
        // reading past the end makes the stream check its checksum
        if (Read(zip, 1)[0] != SnapshotMagic || zip.ReadByte() != -1) throw new InvalidDataException("The saved index is damaged.");
        (journalId, usn) = ((ulong)header[4], header[5]);
        return index;
    }

    private IEnumerable<IColumn> Columns(int records) =>
    [
        new Column<int>(_parent, records), new Column<ushort>(_sequence, records), new Column<uint>(_attributes, records),
        new Column<int>(_nameStart, records), new Column<byte>(_nameLength, records), new Column<long>(_size, records),
        new Column<long>(_modified, records), new Column<long>(_created, records),
    ];

    private interface IColumn
    {
        void Write(Stream stream);
        void Read(Stream stream);
    }

    private sealed class Column<T>(T[] values, int count) : IColumn where T : unmanaged
    {
        public void Write(Stream stream) => stream.Write(MemoryMarshal.AsBytes(values.AsSpan(0, count)));
        public void Read(Stream stream) => stream.ReadExactly(MemoryMarshal.AsBytes(values.AsSpan(0, count)));
    }

    private static void Write(Stream stream, ReadOnlySpan<long> values) => stream.Write(MemoryMarshal.AsBytes(values));

    private static long[] Read(Stream stream, int count)
    {
        var values = new long[count];
        stream.ReadExactly(MemoryMarshal.AsBytes(values.AsSpan()));
        return values;
    }
}
