using System.Buffers;
using System.Security.Cryptography;

namespace ExplorerPlus.Core.Shell;

public static class FileChecksum
{
    // lowercase hex; progress is a fraction from 0 to 1, reported on the hashing thread
    public static Task<string> Sha256Async(string path, IProgress<double>? progress, CancellationToken ct) =>
        Task.Run(() => Sha256(path, progress, ct), ct);

    internal static string Sha256(string path, IProgress<double>? progress, CancellationToken ct)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
        var length = RandomAccess.GetLength(handle);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            long offset = 0;
            var reported = 0.0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var n = RandomAccess.Read(handle, buffer, offset);
                if (n == 0) break;
                hash.AppendData(buffer, 0, n);
                offset += n;
                if (progress is null || length <= 0) continue;
                var fraction = Math.Min(1.0, (double)offset / length);
                if (fraction - reported < 0.01) continue;
                reported = fraction;
                progress.Report(fraction);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        progress?.Report(1);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
