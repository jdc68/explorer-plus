using System.IO.Compression;
using System.Text;
using System.Xml;

namespace ExplorerPlus.Core.Shell;

internal static class DocumentText
{
    private static readonly TimeSpan DocumentTime = TimeSpan.FromSeconds(15);

    private static readonly HashSet<string> Zipped = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".docm", ".dotx", ".dotm", ".xlsx", ".xlsm", ".xltx", ".xltm", ".pptx", ".pptm", ".ppsx", ".ppsm", ".potx", ".odt", ".ods", ".odp",
    };

    private static readonly HashSet<string> Filtered = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".doc", ".dot", ".xls", ".xlt", ".xlsb", ".ppt", ".pps", ".rtf", ".msg",
    };

    public static bool IsZipped(string extension) => Zipped.Contains(extension);
    public static bool IsFiltered(string extension) => Filtered.Contains(extension);

    // the words of an Office or OpenDocument file, parts one after another
    public static string ReadZipped(string path, CancellationToken ct)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        var until = DateTime.UtcNow + DocumentTime;
        var text = new StringBuilder();
        foreach (var part in zip.Entries.Where(e => IsTextPart(e.FullName)))
        {
            using var stream = part.Open();
            Append(stream, part.FullName == "content.xml", text, until, ct);
            text.Append(' ');
        }
        return text.ToString();
    }

    private static bool IsTextPart(string name)
    {
        if (name == "content.xml") return true;
        if (!name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) return false;
        var slash = name.LastIndexOf('/');
        var folder = slash < 0 ? "" : name[..slash];
        var file = name[(slash + 1)..];
        return folder switch
        {
            "word" => file is "document.xml" or "footnotes.xml" or "endnotes.xml" or "comments.xml" ||
                      file.StartsWith("header", StringComparison.Ordinal) || file.StartsWith("footer", StringComparison.Ordinal),
            "xl" => file == "sharedStrings.xml" || file.StartsWith("comments", StringComparison.Ordinal),
            "xl/worksheets" or "ppt/slides" or "ppt/notesSlides" => true,
            _ => false,
        };
    }

    private static void Append(Stream stream, bool everyText, StringBuilder text, DateTime until, CancellationToken ct)
    {
        using var xml = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreComments = true });
        string? inside = null;
        var shared = false;
        var nodes = 0;
        while (text.Length < FilterHost.MaxChars && xml.Read())
        {
            if ((++nodes & 1023) == 0)
            {
                ct.ThrowIfCancellationRequested();
                if (DateTime.UtcNow > until) throw new IOException("The document takes too long to read.");
            }
            switch (xml.NodeType)
            {
                case XmlNodeType.Element:
                    inside = xml.LocalName;
                    if (inside == "c") shared = xml.GetAttribute("t") == "s";
                    if (inside is "tab" or "br" or "cr" or "s" or "line-break") text.Append(' ');
                    break;
                case XmlNodeType.EndElement:
                    if (xml.LocalName is "p" or "h" or "si" or "c" or "row") text.Append(' ');
                    inside = null;
                    break;
                case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace:
                    // a cell with a shared string holds only its number
                    if (everyText || inside == "t" || inside == "v" && !shared) text.Append(xml.Value);
                    break;
            }
        }
    }
}
