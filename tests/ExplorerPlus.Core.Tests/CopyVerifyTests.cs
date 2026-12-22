using ExplorerPlus.App.Services;
using ExplorerPlus.Core.Shell;
using ExplorerPlus.Core.Threading;

namespace ExplorerPlus.Core.Tests;

public class CopyVerifyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("epp-verify-").FullName;

    private readonly string _source;
    private readonly string _dest;

    public CopyVerifyTests()
    {
        _source = Directory.CreateDirectory(Path.Combine(_root, "from", "tree")).FullName;
        _dest = Directory.CreateDirectory(Path.Combine(_root, "to")).FullName;
        Directory.CreateDirectory(Path.Combine(_source, "sub", "empty"));
        Make("big.bin", (8 << 20) + 12345);
        Make("exact.bin", 8 << 20);
        Make("zero.txt", 0);
        Make(@"sub\small.txt", 5);
    }

    public void Dispose() => Directory.Delete(_root, true);

    private void Make(string name, int length)
    {
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        File.WriteAllBytes(Path.Combine(_source, name), bytes);
    }

    private string Copied(string name) => Path.Combine(_dest, "tree", name);

    private FileOpLog FastCopied()
    {
        var log = new FileOpLog();
        Assert.Single(FastCopy.Run([_source], _dest, log, isSsd: _ => true).Copied);
        return log;
    }

    private static VerifyResult Verify(FileOpLog log) => CopyVerify.Run(log, null, default);

    private static Task<Pidl> ParseAsync(string path) => StaWorkerPool.General.Run(() => ShellNative.Parse(path));

    private sealed class Reports(Action<CopyProgress> on) : IProgress<CopyProgress>
    {
        public void Report(CopyProgress value) => on(value);
    }

    [Fact]
    public void A_good_copy_matches_and_reports_its_progress()
    {
        var seen = new List<CopyProgress>();
        var result = CopyVerify.Run(FastCopied(), new Reports(seen.Add), default);

        Assert.Empty(result.Failures);
        Assert.Equal((4, (16L << 20) + 12345 + 5, 0), (result.Files, result.Bytes, result.NotChecked));
        Assert.Equal(result.Bytes, seen[^1].Bytes);
        Assert.Equal(4, seen[^1].Files);
        Assert.Equal(seen.Select(p => p.Bytes).Order(), seen.Select(p => p.Bytes));
    }

    [Theory]
    [InlineData("big.bin", 100)]
    [InlineData("big.bin", (8 << 20) + 12344)]
    [InlineData(@"sub\small.txt", 4)]
    public void One_flipped_byte_is_found(string name, int at)
    {
        var log = FastCopied();
        var bytes = File.ReadAllBytes(Copied(name));
        bytes[at] ^= 1;
        File.WriteAllBytes(Copied(name), bytes);

        var failure = Assert.Single(Verify(log).Failures);
        Assert.Equal((VerifyProblem.Content, Copied(name), Path.Combine(_source, name)), (failure.Problem, failure.Copy, failure.Source));
    }

    [Fact]
    public void Missing_sizes_and_unreadable_files_are_told_apart()
    {
        var log = FastCopied();
        File.Delete(Copied(@"sub\small.txt"));
        Directory.Delete(Copied(@"sub\empty"));
        File.AppendAllText(Copied("zero.txt"), "x");
        File.Delete(Path.Combine(_source, "exact.bin"));
        using var held = new FileStream(Copied("big.bin"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var failures = Verify(log).Failures.ToDictionary(f => f.Name, f => f.Problem);
        Assert.Equal(new Dictionary<string, VerifyProblem>
        {
            ["small.txt"] = VerifyProblem.Missing,
            ["empty"] = VerifyProblem.Missing,
            ["zero.txt"] = VerifyProblem.Size,
            ["big.bin"] = VerifyProblem.CopyUnreadable,
        }, failures);
    }

    [Fact]
    public void An_original_gone_since_the_copy_is_named()
    {
        var file = Path.Combine(_source, "big.bin");
        var log = new FileOpLog();
        FastCopy.Run([file], _dest, log, isSsd: _ => true);
        File.Delete(file);
        Assert.Equal(VerifyProblem.OriginalUnreadable, Assert.Single(Verify(log).Failures).Problem);
    }

    [Fact]
    public void A_cancel_stops_it_part_way()
    {
        using var cts = new CancellationTokenSource();
        var log = FastCopied();
        Assert.Throws<OperationCanceledException>(() => CopyVerify.Run(log, new Reports(_ => cts.Cancel()), cts.Token));
    }

    [Fact]
    public async Task A_shell_copy_is_checked_under_its_new_name()
    {
        var file = Path.Combine(_source, "big.bin");
        var log = new FileOpLog();
        await FileOperations.CopyAsync([await ParseAsync(file)], await ParseAsync(_source), IntPtr.Zero, renameOnCollision: true, log: log);
        Assert.Equal(1, Verify(log).Files);
        Assert.Empty(Verify(log).Failures);

        File.AppendAllText(log.TopLevel(FileOpKind.Copy)[0].Result!, "x");
        Assert.Equal(VerifyProblem.Size, Assert.Single(Verify(log).Failures).Problem);
    }

    [Fact]
    public async Task A_shell_merge_checks_each_copied_file_and_nothing_else()
    {
        Directory.CreateDirectory(Path.Combine(_dest, "tree"));
        File.WriteAllText(Copied("zero.txt"), "old");
        var log = new FileOpLog();
        await FileOperations.SyncAsync([], [(await ParseAsync(_source), await ParseAsync(_dest))], IntPtr.Zero, log);
        // not in the log, like a file skipped in the conflict dialog
        File.WriteAllText(Path.Combine(_source, "skipped.txt"), "new");

        var result = Verify(log);
        Assert.Equal(4, result.Files);
        Assert.Empty(result.Failures);
    }

    [Fact]
    public void The_summary_says_what_was_and_was_not_checked()
    {
        Assert.Equal("Verified 1 file (5 bytes): the copy matches.", new VerifyResult(1, 5, [], 0).Summary);
        Assert.Equal("Verified 2 files (5 bytes): the copy matches. 1 item couldn't be checked.", new VerifyResult(2, 5, [], 1).Summary);
        Assert.Equal("Nothing was verified. 3 items couldn't be checked.", new VerifyResult(0, 0, [], 3).Summary);
    }

    [Fact]
    public void Verifying_is_off_by_default() => Assert.False(new AppSettings().VerifyCopies);
}
