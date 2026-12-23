using System.IO;
using System.Text;
using ExplorerPlus.Core.Viewing;

namespace ExplorerPlus.Core.Tests;

public sealed class TextFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ep-text").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void Wait(TextFile file) => Assert.True(SpinWait.SpinUntil(() => file.IsComplete, 20000));

    private static List<TextRow> AllRows(TextFile file)
    {
        Wait(file);
        var rows = new List<TextRow>();
        for (long b = 0; b * TextFile.BlockRows < file.Rows; b++) rows.AddRange(file.ReadBlock(b));
        Assert.Equal(file.Rows, rows.Count);
        return rows;
    }

    private static List<TextMatch> Find(TextFile file, string needle, bool matchCase = false, int limit = int.MaxValue)
    {
        var all = new List<TextMatch>();
        file.Find(needle, matchCase, limit, (found, _) => all.AddRange(found), CancellationToken.None);
        return all;
    }

    public static TheoryData<string> Encodings => ["utf-8", "utf-8-bom", "utf-16", "utf-16BE"];

    [Theory]
    [MemberData(nameof(Encodings))]
    public void Lines_of_every_encoding_come_back_as_written(string name)
    {
        Encoding encoding = name switch
        {
            "utf-8" => new UTF8Encoding(false), "utf-8-bom" => new UTF8Encoding(true),
            "utf-16" => new UnicodeEncoding(false, true), _ => new UnicodeEncoding(true, true),
        };
        var random = new Random(5);
        // past the first read, so chunks have to join up; Ċ has a line feed's byte in UTF-16
        var lines = Enumerable.Range(0, 60_000).Select(i => $"{i} привет Ċ 😀 " + new string('x', random.Next(0, 90))).ToList();
        lines[100] = "";
        var text = string.Concat(lines.Select((l, i) => l + (i % 3 == 0 ? "\r\n" : "\n")));
        using var file = TextFile.Open(Write("a.txt", [.. encoding.GetPreamble(), .. encoding.GetBytes(text)]))!;
        var rows = AllRows(file);
        Assert.Equal(lines, rows.Select(r => r.Text));
        Assert.Equal(Enumerable.Range(1, lines.Count).Select(i => (long)i), rows.Select(r => r.Line));
        Assert.Equal(60_000, file.Lines);

        var hit = Assert.Single(Find(file, "59321 ПРИВЕТ"));
        Assert.Equal((59321L, 0), (hit.Row, hit.Column));
        Assert.Empty(Find(file, "59321 ПРИВЕТ", matchCase: true));
        Assert.Equal(59_999, Find(file, "привет").Count);
        Assert.Equal(10, Find(file, "привет", limit: 10).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_very_long_line_is_split_without_breaking_characters(bool wide)
    {
        Encoding encoding = wide ? new UnicodeEncoding(false, true) : new UTF8Encoding(false);
        var line = string.Concat(Enumerable.Range(0, 200_000).Select(i => i % 7 == 0 ? "😀" : i % 5 == 0 ? "ж" : "a"));
        using var file = TextFile.Open(Write("one.json", [.. encoding.GetPreamble(), .. encoding.GetBytes(line + "\nlast")]))!;
        var rows = AllRows(file);
        Assert.Equal(2, file.Lines);
        Assert.Equal(line, string.Concat(rows.SkipLast(1).Select(r => r.Text)));
        Assert.All(rows.SkipLast(2), r => Assert.True(r.IsOpen));
        Assert.False(rows[0].IsContinued);
        Assert.True(rows[1].IsContinued);
        Assert.Equal(new TextRow("last", 2, false, false), rows[^1]);
        Assert.Equal(line + "\r\nlast", file.GetText(default, new(file.Rows - 1, int.MaxValue), int.MaxValue));
    }

    [Fact]
    public void Matches_over_the_joins_of_a_long_line_are_found()
    {
        var text = new StringBuilder(new string('.', 9_000_000));
        var places = new List<int>();
        for (var i = 2040; i < text.Length - 20; i += 2047)
        {
            places.Add(i);
            text.Remove(i, 9).Insert(i, "needleXYZ");
            if (places.Count == 40) i = 4_194_304 - 5 - 2047;
            if (places.Count > 60) break;
        }
        using var file = TextFile.Open(Write("long.txt", Encoding.ASCII.GetBytes(text.ToString())))!;
        Wait(file);
        Assert.Equal(places, Find(file, "needlexyz").Select(m => (int)(m.Row * 2048 + m.Column)));
    }

    [Fact]
    public void Small_and_odd_files()
    {
        using var empty = TextFile.Open(Write("empty.txt", []))!;
        Assert.True(empty.IsComplete);
        Assert.Equal(0, empty.Rows);
        Assert.Empty(Find(empty, "x"));
        Assert.Null(TextFile.Open(Path.Combine(_dir, "missing.txt")));
        var binary = new byte[5000];
        new Random(1).NextBytes(binary);
        Assert.Null(TextFile.Open(Write("blob.bin", binary)));

        // a full-length line right before its line break doesn't leave an empty row
        using var edge = TextFile.Open(Write("edge.txt", Encoding.ASCII.GetBytes(new string('a', 2048) + "\r\nb")))!;
        Assert.Equal(2, edge.Rows);
    }

    [Fact]
    public void Ansi_text_after_a_long_ascii_start_is_still_readable()
    {
        var ansi = TextProbe.Ansi;
        var word = ansi.GetString([0xE9]);
        using var file = TextFile.Open(Write("late.txt", [.. Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("plain line\n", 40_000))), (byte)'c', 0xE9]))!;
        Wait(file);
        Assert.Equal("c" + word, file.ReadBlock((file.Rows - 1) / TextFile.BlockRows)[^1].Text);
    }

    [Fact]
    public void An_open_file_can_be_renamed_with_its_folder_shortened_and_deleted()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "in")).FullName;
        var path = Path.Combine(folder, "log.txt");
        File.WriteAllText(path, string.Concat(Enumerable.Repeat("some line of a log\n", 100_000)));
        using var file = TextFile.Open(path)!;
        Wait(file);
        File.WriteAllText(path, "short\n");
        Assert.Empty(file.ReadBlock(500));
        Assert.Single(file.ReadBlock(0));
        Assert.Empty(Find(file, "log"));
        Directory.Move(folder, folder + "2");
        Assert.Empty(file.ReadBlock(0));
        Assert.Empty(Find(file, "log"));
    }

    // ---------- Colours ----------

    private static string Colour(string name, params string[] lines)
    {
        var syntax = Syntax.For(name)!;
        var tokens = new List<Token>();
        var state = 0;
        var result = new List<string>();
        foreach (var line in lines)
        {
            state = syntax.Read(new TextRow(line, 1, false, false), state, tokens);
            result.Add(string.Join(" ", tokens.Select(t => $"{t.Kind}:{line.Substring(t.Start, t.Length)}")));
        }
        return string.Join(" | ", result);
    }

    [Theory]
    [InlineData("a.cs", "int x = 5; // five", "Type:int Number:5 Comment:// five")]
    [InlineData("a.cs", "var s = \"a \\\" // b\";", "Keyword:var String:\"a \\\" // b\"")]
    [InlineData("a.cs", "var s = @\"c:\\\";", "Keyword:var String:@\"c:\\\"")]
    [InlineData("a.cs", "#region x", "Attribute:#region")]
    [InlineData("a.json", "{ \"a\": \"b\", \"n\": -1.5, \"t\": true }", "Name:\"a\" String:\"b\" Name:\"n\" Number:1.5 Name:\"t\" Keyword:true")]
    [InlineData("a.xml", "<a b=\"c\">x &amp; y</a>", "Keyword:<a Attribute:b String:\"c\" Keyword:> Number:&amp; Keyword:</a Keyword:>")]
    [InlineData("a.ini", "[main]", "Heading:[main]")]
    [InlineData("a.ini", "key = 10 ", "Name:key  Number:10")]
    [InlineData("a.yaml", "- url: http://x # note", "Name:url Comment:# note")]
    [InlineData("a.md", "# Title", "Heading:# Title")]
    [InlineData("a.md", "- see [x](y) `z`", "Keyword:- Name:[x] Comment:(y) String:`z`")]
    [InlineData("a.sql", "SELECT 'it''s' -- c", "Keyword:SELECT String:'it' String:'s' Comment:-- c")]
    [InlineData("a.ps1", "if ($a -eq 'x') { } # c", "Keyword:if Name:$a Keyword:-eq String:'x' Comment:# c")]
    [InlineData("a.py", "def f(a): return None", "Keyword:def Keyword:return Keyword:None")]
    [InlineData("a.rs", "fn f<'a>(c: char) { 'x' }", "Keyword:fn Type:char String:'x'")]
    [InlineData("app.log", "2026-12-23 10:00:01 [ERROR] no info", "Comment:2026-12-23 10:00:01 Error:ERROR")]
    [InlineData("app.log.2", "WARN x", "Warning:WARN")]
    [InlineData("a.diff", "+new", "Added:+new")]
    [InlineData("Dockerfile", "FROM x", "Keyword:FROM")]
    public void Rows_are_coloured(string name, string line, string expected) => Assert.Equal(expected, Colour(name, line));

    [Fact]
    public void Comments_and_strings_carry_over_to_the_next_rows()
    {
        Assert.Equal("Comment:/* a | Comment:b */ Type:int", Colour("a.cs", "/* a", "b */ int"));
        Assert.Equal("Keyword:let String:`a |  | String:b` Number:1", Colour("a.js", "let x = `a", "", "b` + 1"));
        Assert.Equal("Comment:<!-- a | Comment:--> Keyword:<b Keyword:>", Colour("a.html", "<!-- a", "--> <b>"));
        Assert.Equal("Keyword:<script Keyword:> |  | Keyword:</script Keyword:>", Colour("a.html", "<script>", "if (a<b) \"x", "</script>"));
        Assert.Equal("Comment:```cs | String:# x | Comment:```", Colour("a.md", "```cs", "# x", "```"));
        // an unclosed string ends with its line, but not with a part of it
        Assert.Equal("String:\"a | Type:int", Colour("a.cs", "\"a", "int"));
        var syntax = Syntax.For("a.cs")!;
        var tokens = new List<Token>();
        var state = syntax.Read(new TextRow("// long", 1, false, true), 0, tokens);
        syntax.Read(new TextRow("int", 1, true, false), state, tokens);
        Assert.Equal(TokenKind.Comment, Assert.Single(tokens).Kind);
    }

    [Fact]
    public void Tokens_never_overlap_or_run_past_the_row()
    {
        var random = new Random(3);
        const string alphabet = "ab1 \"'`#/*<>!-=&;:[](){}@$\\\t%+.,";
        var tokens = new List<Token>();
        foreach (var name in new[] { "a.cs", "a.js", "a.json", "a.html", "a.md", "a.ini", "a.yaml", "a.properties", "a.ps1", "a.py", "a.rs", "a.sql", "a.sh", "a.bat", "a.lua", "a.css", "a.log", "a.diff", "a.fs", "a.vb" })
        {
            var (syntax, state) = (Syntax.For(name)!, 0);
            for (var i = 0; i < 4000; i++)
            {
                var s = string.Concat(Enumerable.Range(0, random.Next(0, 40)).Select(_ => alphabet[random.Next(alphabet.Length)]));
                state = syntax.Read(new TextRow(s, 1, false, random.Next(5) == 0), state, tokens);
                var at = 0;
                foreach (var t in tokens)
                {
                    Assert.True(t.Start >= at && t.Length > 0 && t.Start + t.Length <= s.Length, $"{name}: {s}");
                    at = t.Start + t.Length;
                }
            }
        }
    }
}
