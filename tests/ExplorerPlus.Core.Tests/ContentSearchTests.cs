using System.IO.Compression;
using System.Text;
using ExplorerPlus.Core.Shell;
using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Tests;

public sealed class ContentSearchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ep-content-" + Guid.NewGuid().ToString("N")[..8]);

    public ContentSearchTests()
    {
        Directory.CreateDirectory(_root);
        FilterHost.Executable = Path.Combine(AppContext.BaseDirectory, "ExplorerPlus.exe");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string At(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    private (Dictionary<string, string> Found, ContentSearchInfo Info) Search(string query, CancellationToken ct = default)
    {
        var folder = new ShellLocation
        {
            Pidl = Pidl.Desktop, DisplayName = "Project", ParsingName = _root, FileSystemPath = _root,
            Attributes = SFGAO.FOLDER | SFGAO.FILESYSTEM,
        };
        var location = ContentSearch.Create(query, folder);
        var found = new Dictionary<string, string>();
        ContentSearch.Run(location, batch => { foreach (var e in batch) found.Add(e.Name, e.Match!); }, ct);
        return (found, location.ContentResults!);
    }

    [Theory]
    [InlineData("content:some words", "", "some words")]
    [InlineData("*.cs content:foo", "*.cs", "foo")]
    [InlineData("a CONTENT:\"b c\" *.txt", "a  *.txt", "b c")]
    [InlineData("content:\"open", "", "open")]
    [InlineData("content:", "", "")]
    public void Query_splits_into_names_and_text(string query, string names, string text) =>
        Assert.Equal((names, text), ContentSearch.Split(query));

    [Fact]
    public void Only_the_prefix_as_a_word_is_a_content_query()
    {
        Assert.True(ContentSearch.IsQuery("*.cs content:x"));
        Assert.False(ContentSearch.IsQuery("mycontent:x"));
        Assert.False(ContentSearch.IsQuery("content"));
    }

    [Fact]
    public void Finds_text_in_every_encoding_with_its_line()
    {
        File.WriteAllText(At("utf8.txt"), "one\r\ntwo\r\n  the Привет Needle here\r\nfour");
        File.WriteAllText(At("bom.txt"), "needle", new UTF8Encoding(true));
        File.WriteAllText(At("utf16.txt"), "a\nneedle", Encoding.Unicode);
        File.WriteAllText(At("utf16be.txt"), "a\nneedle", Encoding.BigEndianUnicode);
        File.WriteAllBytes(At("ansi.txt"), [0xE9, (byte)'\n', .. "needle"u8]);
        File.WriteAllBytes(At("binary.data"), [0, 1, 2, .. "needle"u8]);
        File.WriteAllText(At("skipped.exe"), "needle");
        File.WriteAllText(At("no.txt"), "nothing");
        var (found, info) = Search("content:NEEDLE");
        Assert.Equal(["ansi.txt", "bom.txt", "utf16.txt", "utf16be.txt", "utf8.txt"], found.Keys.Order());
        Assert.Equal("3: the Привет Needle here", found["utf8.txt"]);
        Assert.Equal("2: needle", found["utf16.txt"]);
        Assert.Equal((7, 0, 0), (info.Read, info.NotRead, info.ReadInPart));
        Assert.Equal(["utf8.txt"], Search("content:привет").Found.Keys);
    }

    [Fact]
    public void Finds_text_across_block_borders_at_every_offset()
    {
        const int block = 64 * 1024;
        for (var i = 0; i < 12; i++)
            File.WriteAllText(At($"b{i}.txt"), new string('\n', 100) + new string('я', (block - 100) / 2 - i) + " край needle tail\nnext");
        var found = Search("content:край needle").Found;
        Assert.Equal(12, found.Count);
        Assert.All(found.Values, v => Assert.StartsWith("101: …", v));
        Assert.All(found.Values, v => Assert.EndsWith("край needle tail", v));
    }

    [Fact]
    public void Names_before_the_prefix_narrow_the_files_and_git_is_left_out()
    {
        foreach (var name in new[] { "a.cs", "b.txt", @"sub\c.cs", @".git\d.cs" }) File.WriteAllText(At(name), "needle");
        Assert.Equal(["a.cs", "c.cs"], Search("*.cs content:needle").Found.Keys.Order());
    }

    [Fact]
    public void Big_text_is_read_only_to_the_cap()
    {
        using (var file = new StreamWriter(At("big.log")))
        {
            var line = new string('x', 1023);
            for (var i = 0; i < 21 * 1024; i++) file.WriteLine(line);
            file.Write("needle");
        }
        var (found, info) = Search("content:needle");
        Assert.Empty(found);
        Assert.Equal(1, info.ReadInPart);
    }

    [Fact]
    public void Finds_words_split_over_runs_in_office_files()
    {
        Zip("a.docx", ("word/document.xml", "<w:document xmlns:w='w'><w:p><w:r><w:t>Hello nee</w:t></w:r><w:r><w:t>dle one</w:t></w:r></w:p><w:p><w:r><w:t>two</w:t></w:r></w:p></w:document>"));
        Zip("b.xlsx", ("xl/sharedStrings.xml", "<sst><si><t>needle one</t></si></sst>"),
            ("xl/worksheets/sheet1.xml", "<worksheet><row><c t='s'><v>777</v></c><c><v>4321</v></c></row></worksheet>"));
        Zip("c.pptx", ("ppt/slides/slide1.xml", "<p:sld xmlns:p='p' xmlns:a='a'><a:p><a:r><a:t>needle one</a:t></a:r></a:p></p:sld>"));
        Zip("d.odt", ("content.xml", "<o:c xmlns:o='o'><o:p>needle <o:span>one</o:span></o:p></o:c>"));
        File.WriteAllText(At("broken.docx"), "not a zip");
        var (found, info) = Search("content:needle one");
        Assert.Equal(["a.docx", "b.xlsx", "c.pptx", "d.odt"], found.Keys.Order());
        Assert.Equal("Hello needle one two", found["a.docx"]);
        Assert.Equal(1, info.NotRead);
        Assert.Equal(["b.xlsx"], Search("content:4321").Found.Keys);
        Assert.Empty(Search("content:777").Found);
    }

    [Fact]
    public void Reads_pdf_and_rtf_through_the_helper_process()
    {
        File.WriteAllText(At("a.rtf"), @"{\rtf1\ansi Hello needle world\par}");
        File.WriteAllBytes(At("b.pdf"), Pdf("Hello needle world"));
        File.WriteAllText(At("c.pdf"), "broken");
        var (found, info) = Search("content:needle world");
        Assert.Equal(["a.rtf", "b.pdf"], found.Keys.Order());
        Assert.Equal(1, info.NotRead);
    }

    [Fact]
    public void Cancel_ends_the_search()
    {
        File.WriteAllText(At("a.txt"), "needle");
        Assert.ThrowsAny<OperationCanceledException>(() => Search("content:needle", new CancellationToken(true)));
    }

    private void Zip(string name, params (string Name, string Text)[] parts)
    {
        using var zip = ZipFile.Open(At(name), ZipArchiveMode.Create);
        foreach (var part in parts)
        {
            using var writer = new StreamWriter(zip.CreateEntry(part.Name).Open());
            writer.Write(part.Text);
        }
    }

    private static byte[] Pdf(string text)
    {
        var stream = $"BT /F1 24 Tf 72 700 Td ({text}) Tj ET";
        string[] objects =
        [
            "<</Type/Catalog/Pages 2 0 R>>", "<</Type/Pages/Kids[3 0 R]/Count 1>>",
            "<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]/Contents 4 0 R/Resources<</Font<</F1 5 0 R>>>>>>",
            $"<</Length {stream.Length}>>\nstream\n{stream}\nendstream", "<</Type/Font/Subtype/Type1/BaseFont/Helvetica/Encoding/WinAnsiEncoding>>",
        ];
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = pdf.Length;
        pdf.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) pdf.Append($"{offset:D10} 00000 n \n");
        pdf.Append($"trailer\n<</Size {objects.Length + 1}/Root 1 0 R>>\nstartxref\n{xref}\n%%EOF");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }
}
