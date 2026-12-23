using System.Text;
using System.Text.Unicode;
using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Viewing;

public sealed record TextKind(Encoding Encoding, string Name, int Mark)
{
    public const string Ascii = "ASCII";
}

public static class TextProbe
{
    static TextProbe()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Ansi = Encoding.GetEncoding((int)Kernel32.GetACP());
    }

    public static Encoding Ansi { get; }

    // null for binary files; UTF-8, UTF-16 (with or without a BOM) and the ANSI code page are told apart
    public static TextKind? Detect(ReadOnlySpan<byte> b, bool partial)
    {
        if (Guess(b, partial) is not { } kind) return null;
        var text = b[kind.Mark..];
        var probe = Decode(kind, Whole(kind, text[..Math.Min(text.Length, 8000)]));
        probe = probe[..Math.Min(probe.Length, 4000)];
        var controls = 0;
        foreach (var c in probe)
            if (c < 0x20 && c is not ('\t' or '\n' or '\r' or '\f')) controls++;
        return controls * 50 > probe.Length + 1 ? null : kind;
    }

    private static TextKind? Guess(ReadOnlySpan<byte> b, bool partial)
    {
        if (b.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) return new(Encoding.UTF8, "UTF-8", 3);
        if (b.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])) return new(Encoding.Unicode, "UTF-16", 2);
        if (b.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF])) return new(Encoding.BigEndianUnicode, "UTF-16 BE", 2);

        int zeros = 0, oddZeros = 0;
        for (var i = 0; i < b.Length; i++)
            if (b[i] == 0) { zeros++; if ((i & 1) == 1) oddZeros++; }
        if (zeros > 0)
        {
            // NUL bytes that don't look like UTF-16 text: binary
            if (oddZeros * 10 < b.Length * 4 || oddZeros < zeros * 9 / 10) return null;
            return new(Encoding.Unicode, "UTF-16", 0);
        }
        if (Ascii.IsValid(b)) return new(Encoding.UTF8, TextKind.Ascii, 0);
        return Utf8.IsValid(partial ? WholeUtf8(b) : b) ? new(Encoding.UTF8, "UTF-8", 0) : new(Ansi, "ANSI", 0);
    }

    // without the character a read cut in half
    public static ReadOnlySpan<byte> Whole(TextKind kind, ReadOnlySpan<byte> b) =>
        kind.Encoding is UnicodeEncoding ? b[..(b.Length & ~1)] : kind.Encoding is UTF8Encoding ? WholeUtf8(b) : b;

    private static ReadOnlySpan<byte> WholeUtf8(ReadOnlySpan<byte> b)
    {
        for (var back = 1; back <= 3 && back <= b.Length; back++)
        {
            var c = b[^back];
            if ((c & 0xC0) == 0x80) continue;
            var needs = c >= 0xF0 ? 4 : c >= 0xE0 ? 3 : c >= 0xC0 ? 2 : 1;
            return needs > back ? b[..^back] : b;
        }
        return b;
    }

    public static string Decode(TextKind kind, ReadOnlySpan<byte> b) => EncodingFor(kind, b).GetString(b);

    // a file that began as plain ASCII can turn out to be ANSI further on
    public static Encoding EncodingFor(TextKind kind, ReadOnlySpan<byte> b) =>
        kind.Name == TextKind.Ascii && !Utf8.IsValid(b) ? Ansi : kind.Encoding;
}
