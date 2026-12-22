using System.Windows;
using System.Windows.Documents;
using ExplorerPlus.App.Views;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.Core.Tests;

public class NameHighlightTests
{
    // matched letters in brackets
    private static string Mark(string filter, string query, string name)
    {
        var text = name;
        foreach (var (start, length) in new NameHighlight(filter, query).In(name).Reverse())
            text = text.Insert(start + length, "]").Insert(start, "[");
        return text;
    }

    [Theory]
    [InlineData("rep", "", "Annual Report rep.txt", "Annual [Rep]ort [rep].txt")]
    [InlineData("x", "", "none", "none")]
    [InlineData("", "report 2026", "2026 report.pdf", "[2026] [report].pdf")]
    [InlineData("", "aba bab", "ababab", "[abab]ab")]
    [InlineData("", "!old report", "report.txt", "[report].txt")]
    [InlineData("", "*.pdf", "a.pdf.pdf", "a.pdf[.pdf]")]
    [InlineData("", "rep*20?6.txt", "report-2026.txt", "[rep]ort-[20]2[6.txt]")]
    [InlineData("", "reprot", "Annual report.txt", "Annual [report].txt")]
    [InlineData("", "docs\\rep", "report.txt", "[rep]ort.txt")]
    [InlineData("port", "report", "report.txt", "[report].txt")]
    [InlineData("", "", "report.txt", "report.txt")]
    public void Matched_letters_are_found(string filter, string query, string name, string expected) => Assert.Equal(expected, Mark(filter, query, name));

    [Fact]
    public void Nothing_is_marked_without_a_filter_or_a_search()
    {
        Assert.Null(NameHighlight.Create("", null));
        Assert.Equal(new NameHighlight("a", ""), NameHighlight.Create("a", null));
    }

    [Fact]
    public void A_name_is_marked_and_goes_back_to_plain_text() => RunSta(() =>
    {
        var block = new NameBlock { FileName = "report.txt" };
        Assert.Equal("report.txt", block.Text);

        NameBlock.SetHighlight(block, new NameHighlight("port", ""));
        Assert.Equal(["re", "port", ".txt"], block.Inlines.Cast<Run>().Select(r => r.Text));
        Assert.Equal(FontWeights.SemiBold, block.Inlines.Cast<Run>().ElementAt(1).FontWeight);

        block.FileName = "portrait.png";
        Assert.Equal(["port", "rait.png"], block.Inlines.Cast<Run>().Select(r => r.Text));

        NameBlock.SetHighlight(block, null);
        Assert.Equal("portrait.png", block.Text);
        Assert.Equal(FontWeights.Normal, Assert.IsType<Run>(Assert.Single(block.Inlines)).FontWeight);
    });

    private static void RunSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }
}
