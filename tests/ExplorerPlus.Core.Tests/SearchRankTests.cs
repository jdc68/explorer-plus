using ExplorerPlus.Core.Shell;
using ExplorerPlus.Indexing;

namespace ExplorerPlus.Core.Tests;

public class SearchRankTests : IDisposable
{
    private const string Profile = @"C:\Users\me";
    private const uint Normal = 0x80;
    private readonly string _root = Directory.CreateTempSubdirectory("epp-usage-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private static List<string> Rank(string query, Func<string, double>? usage, params string[] paths) =>
        IndexSearch.Rank(paths.Select(p => new SearchHit(p, Normal)).ToList(), query, usage, Profile).Select(h => h.Path).ToList();

    [Fact]
    public void Tiers_stay_and_usage_then_place_order_inside_them()
    {
        var used = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            [@"D:\Work\old report.txt"] = 5,
            [@"C:\Windows\report.txt"] = 1,
            [@"C:\Users\me\reprot.txt"] = 10,
        };
        // in the service's order: whole name, prefix, other, then the typo hit
        var ranked = Rank("report", p => used.GetValueOrDefault(p),
            @"C:\Windows\report.txt",
            @"D:\Work\report.txt",
            @"C:\Users\me\AppData\Local\report.txt",
            @"C:\Users\me\Documents\report.txt",
            @"C:\Program Files\App\report.txt",
            @"C:\Users\me\Documents\reports.txt",
            @"D:\Work\old report.txt",
            @"C:\Users\me\reprot.txt");
        Assert.Equal(
        [
            @"C:\Windows\report.txt",
            @"C:\Users\me\Documents\report.txt",
            @"D:\Work\report.txt",
            @"C:\Users\me\AppData\Local\report.txt",
            @"C:\Program Files\App\report.txt",
            @"C:\Users\me\Documents\reports.txt",
            @"D:\Work\old report.txt",
            @"C:\Users\me\reprot.txt",
        ], ranked);
    }

    [Fact]
    public void Without_usage_the_profile_comes_before_system_folders()
    {
        var ranked = Rank("*.txt", null, @"C:\ProgramData\a.txt", @"E:\b.txt", @"C:\Users\me\c.txt");
        Assert.Equal([@"C:\Users\me\c.txt", @"E:\b.txt", @"C:\ProgramData\a.txt"], ranked);
    }

    [Theory]
    [InlineData(@"C:\Users\me\Desktop\a.txt", 0)]
    [InlineData(@"C:\Users\ME\a.txt", 0)]
    [InlineData(@"C:\Users\me\AppDataBackup\a.txt", 0)]
    [InlineData(@"C:\Users\me\AppData\Roaming\a.txt", 1)]
    [InlineData(@"C:\Users\meow\a.txt", 1)]
    [InlineData(@"D:\Projects\a.txt", 1)]
    [InlineData(@"C:\Windows\System32\a.dll", 2)]
    [InlineData(@"D:\Program Files (x86)\App\a.exe", 2)]
    [InlineData(@"C:\Program Files", 2)]
    [InlineData(@"C:\ProgramData\a", 2)]
    [InlineData(@"C:\WindowsApps\a", 1)]
    public void Places(string path, int expected) => Assert.Equal(expected, IndexSearch.PlaceOf(path, Profile));

    [Fact]
    public void Usage_counts_opens_and_keeps_recent_ones()
    {
        var usage = new FileUsage();
        var now = new DateTime(2026, 12, 11, 12, 0, 0);
        usage.Record(@"C:\a.txt", now);
        usage.Record(@"C:\A.TXT", now);
        usage.Record(@"C:\b.txt", now);
        Assert.True(usage.Score(@"c:\a.txt", now) > usage.Score(@"C:\b.txt", now));
        Assert.Equal(0, usage.Score(@"C:\never.txt", now));
        // an old open counts for less than a fresh one
        usage.Record(@"C:\old.txt", now.AddDays(-60));
        Assert.True(usage.Score(@"C:\old.txt", now) < usage.Score(@"C:\b.txt", now));

        for (var i = 0; i < FileUsage.Limit + 20; i++) usage.Record($@"C:\many\{i}.txt", now.AddMinutes(i));
        Assert.Equal(FileUsage.Limit, usage.Count);
        Assert.True(usage.Score($@"C:\many\{FileUsage.Limit + 19}.txt", now) > 0);
    }

    [Fact]
    public void Usage_is_saved_and_read_back()
    {
        var now = DateTime.Now;
        var file = Path.Combine(_root, "sub", "opened.txt");
        var usage = new FileUsage();
        usage.Record(@"C:\Users\me\a b.txt", now);
        usage.Record(@"C:\Users\me\a b.txt", now);
        usage.Record(@"D:\c.txt", now.AddDays(-3));
        usage.Write(file);

        var read = FileUsage.Read(file);
        Assert.Equal(2, read.Count);
        var a = read.Single(v => v.Path == @"C:\Users\me\a b.txt");
        Assert.Equal(2, a.Count);
        Assert.Equal(now, a.LastVisit);

        // opens recorded before the saved list was read add up with it
        var loaded = new FileUsage();
        loaded.Record(@"D:\c.txt", now);
        loaded.Add(read, now);
        Assert.Equal(usage.Score(@"C:\Users\me\a b.txt", now), loaded.Score(@"C:\Users\me\a b.txt", now));
        Assert.True(loaded.Score(@"D:\c.txt", now) > usage.Score(@"D:\c.txt", now));

        File.WriteAllLines(file, ["junk", "x\t1\tC:\\y.txt", "1\t-5\tC:\\z.txt"]);
        Assert.Empty(FileUsage.Read(file));
        Assert.Empty(FileUsage.Read(Path.Combine(_root, "missing.txt")));
        loaded.Clear();
        Assert.Equal(0, loaded.Count);
    }

    [Fact]
    public void Palette_fuzzy_match_lives_in_indexing_and_still_scores()
    {
        Assert.Equal("ExplorerPlus.Indexing", typeof(FuzzyMatch).Assembly.GetName().Name);
        Assert.True(FuzzyMatch.Score("ntab", "New tab") > FuzzyMatch.Score("ntab", "Open in new tab"));
    }
}
