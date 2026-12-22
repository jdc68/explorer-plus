using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using ExplorerPlus.Interop;
using Microsoft.Win32;

namespace ExplorerPlus.Core.Shell;

public static class FilterHost
{
    public const string Arg = "--filter-host";
    internal const int MaxChars = 20_000_000;
    private static readonly TimeSpan DocumentTime = TimeSpan.FromSeconds(15);

    // what runs with Arg; null reads no documents that need a Windows filter
    public static string? Executable { get; set; }

    // paths come in as UTF-8 lines; each answer is a byte count (-1: no text) and UTF-8 text
    public static int Serve()
    {
        Kernel32.SetErrorMode(Kernel32.SEM_FAILCRITICALERRORS | Kernel32.SEM_NOOPENFILEERRORBOX | 2);
        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        using var output = Console.OpenStandardOutput();
        // a filter that hangs takes only this process with it
        using var watchdog = new Timer(_ => Process.GetCurrentProcess().Kill());
        while (input.ReadLine() is { } path)
        {
            watchdog.Change(DocumentTime, Timeout.InfiniteTimeSpan);
            string? text;
            try { text = ReadText(path); }
            catch (Exception ex) when (ex is COMException or IOException or InvalidCastException or UnauthorizedAccessException) { text = null; }
            watchdog.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            var bytes = text is null ? [] : Encoding.UTF8.GetBytes(text);
            output.Write(BitConverter.GetBytes(text is null ? -1 : bytes.Length));
            output.Write(bytes);
            output.Flush();
        }
        return 0;
    }

    // must run on an STA thread
    internal static unsafe string? ReadText(string path)
    {
        if (TextFilter.LoadIFilter(path, IntPtr.Zero, out var loaded) < 0 || loaded is null) loaded = LoadFromStream(path);
        if (loaded is null) return null;
        try
        {
            var filter = (IFilter)loaded;
            const uint flags = TextFilter.IFILTER_INIT_CANON_PARAGRAPHS | TextFilter.IFILTER_INIT_HARD_LINE_BREAKS |
                               TextFilter.IFILTER_INIT_CANON_HYPHENS | TextFilter.IFILTER_INIT_CANON_SPACES |
                               TextFilter.IFILTER_INIT_APPLY_INDEX_ATTRIBUTES | TextFilter.IFILTER_INIT_APPLY_OTHER_ATTRIBUTES;
            if (filter.Init(flags, 0, IntPtr.Zero, out _) < 0) return null;
            var text = new StringBuilder();
            const int size = 8192;
            var buffer = stackalloc char[size];
            while (text.Length < MaxChars)
            {
                var hr = filter.GetChunk(out var chunk);
                if (hr is TextFilter.FILTER_E_EMBEDDING_UNAVAILABLE or TextFilter.FILTER_E_LINK_UNAVAILABLE) continue;
                if (hr < 0) break;
                if ((chunk.flags & TextFilter.CHUNK_TEXT) == 0) continue;
                if (chunk.breakType != TextFilter.CHUNK_NO_BREAK) text.Append(' ');
                while (text.Length < MaxChars)
                {
                    uint got = size;
                    hr = filter.GetText(ref got, buffer);
                    if (hr < 0) break;
                    text.Append(buffer, (int)Math.Min(got, size));
                    if (hr == TextFilter.FILTER_S_LAST_TEXT) break;
                }
            }
            return text.ToString();
        }
        finally { Marshal.FinalReleaseComObject(loaded); }
    }

    // Windows' PDF filter takes only a stream, which LoadIFilter doesn't offer
    private static object? LoadFromStream(string path)
    {
        using var handler = Registry.ClassesRoot.OpenSubKey(Path.GetExtension(path) + @"\PersistentHandler");
        if (handler?.GetValue(null) is not string persistent) return null;
        using var addin = Registry.ClassesRoot.OpenSubKey(
            $@"CLSID\{persistent}\PersistentAddinsRegistered\{typeof(IFilter).GUID:B}");
        if (!Guid.TryParse(addin?.GetValue(null) as string, out var clsid) || Type.GetTypeFromCLSID(clsid) is not { } type) return null;
        var filter = Activator.CreateInstance(type);
        if (filter is IInitializeWithStream target &&
            PreviewNative.SHCreateStreamOnFileEx(path, PreviewNative.STGM_READ | PreviewNative.STGM_SHARE_DENY_NONE, 0, false, IntPtr.Zero, out var stream) == 0 &&
            target.Initialize(stream, 0) >= 0)
            return filter;
        if (filter is not null) Marshal.FinalReleaseComObject(filter);
        return null;
    }
}

// one helper process, started on the first document and again after one that broke it
internal sealed class FilterClient : IDisposable
{
    private readonly Lock _gate = new();
    private Process? _process;
    private bool _closed;

    public string? Read(string path)
    {
        if (path.AsSpan().IndexOfAny('\r', '\n') >= 0 || Start() is not { } process) return null;
        try
        {
            process.StandardInput.BaseStream.Write(Encoding.UTF8.GetBytes(path + "\n"));
            process.StandardInput.BaseStream.Flush();
            var output = process.StandardOutput.BaseStream;
            Span<byte> head = stackalloc byte[4];
            output.ReadExactly(head);
            var length = BitConverter.ToInt32(head);
            if (length < 0) return null;
            var bytes = new byte[length];
            output.ReadExactly(bytes);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Stop();
            return null;
        }
    }

    private Process? Start()
    {
        lock (_gate)
        {
            if (_closed || FilterHost.Executable is not { } exe) return null;
            if (_process is not null) return _process;
            try
            {
                return _process = Process.Start(new ProcessStartInfo(exe, FilterHost.Arg)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    WorkingDirectory = Environment.SystemDirectory,
                });
            }
            catch (System.ComponentModel.Win32Exception) { return null; }
        }
    }

    private void Stop()
    {
        lock (_gate)
        {
            if (_process is null) return;
            try { _process.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            _process.Dispose();
            _process = null;
        }
    }

    public void Dispose()
    {
        lock (_gate) _closed = true;
        Stop();
    }
}
