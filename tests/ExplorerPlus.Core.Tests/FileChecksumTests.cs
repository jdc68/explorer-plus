using ExplorerPlus.Core.Shell;
using Xunit;

namespace ExplorerPlus.Core.Tests;

public sealed class FileChecksumTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ExplorerPlusTests", Guid.NewGuid().ToString("N"));

    public FileChecksumTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string Write(string name, byte[] content)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    private sealed class Collector : IProgress<double>
    {
        public List<double> Values { get; } = [];
        public void Report(double value) => Values.Add(value);
    }

    [Fact]
    public async Task Sha256_matches_known_values()
    {
        var abc = Write("abc.txt", "abc"u8.ToArray());
        var empty = Write("empty.bin", []);
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", await FileChecksum.Sha256Async(abc, null, default));
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", await FileChecksum.Sha256Async(empty, null, default));
    }

    [Fact]
    public async Task Sha256_of_a_file_over_the_buffer_matches_the_framework()
    {
        var bytes = new byte[5 * (1 << 20) + 123];
        new Random(7).NextBytes(bytes);
        var path = Write("big.bin", bytes);
        var progress = new Collector();
        var hash = await FileChecksum.Sha256Async(path, progress, default);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), hash);
        Assert.True(progress.Values.Count >= 2);
        Assert.Equal(progress.Values.Order().ToList(), progress.Values);
        Assert.Equal(1, progress.Values[^1]);
    }

    [Fact]
    public async Task Sha256_stops_when_cancelled()
    {
        var path = Write("big.bin", new byte[4 * (1 << 20)]);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FileChecksum.Sha256Async(path, null, cts.Token));

        using var later = new CancellationTokenSource();
        var cancelOnFirst = new CancelOnReport(later);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FileChecksum.Sha256Async(path, cancelOnFirst, later.Token));
        Assert.True(cancelOnFirst.Count < 4);
    }

    [Fact]
    public async Task Sha256_reads_a_file_another_process_has_open_for_writing()
    {
        var path = Path.Combine(_root, "log.txt");
        await using var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        await writer.WriteAsync("abc"u8.ToArray());
        await writer.FlushAsync();
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", await FileChecksum.Sha256Async(path, null, default));
    }

    [Fact]
    public async Task Sha256_of_a_missing_file_throws()
    {
        await Assert.ThrowsAnyAsync<IOException>(() => FileChecksum.Sha256Async(Path.Combine(_root, "none.bin"), null, default));
    }

    private sealed class CancelOnReport(CancellationTokenSource cts) : IProgress<double>
    {
        public int Count;
        public void Report(double value)
        {
            Count++;
            cts.Cancel();
        }
    }
}
