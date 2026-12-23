using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using ExplorerPlus.Interop;
using Microsoft.Win32;

namespace ExplorerPlus.Core.Integration;

public enum PlayerMedia { Photo, Video, Audio }

public enum PlayerAnswer { Accepted, Declined, NotRunning }

public sealed record PlayerDeleted(string Path, string? Bin);

public sealed record PlayerMessage(string Command, string? Path, IReadOnlyList<PlayerDeleted> Deleted);

public sealed record PlayerListRequest(IReadOnlyList<string>? Files, string? Current)
{
    public IReadOnlyList<string> Selected { get; init; } = [];
    public string? Title { get; init; }
    public bool Slideshow { get; init; }
    public bool Sync { get; init; }
    public (int X, int Y, int Width, int Height)? Bounds { get; init; }
}

// the pipe contract with Player+, docs/player-plus-ipc.md
public sealed class PlayerPlusApp(string exe, IReadOnlyDictionary<string, PlayerMedia> media, string? profile = null)
{
    private const int Version = 1;
    private const string ProfileVariable = "PLAYERPLUS_PROFILE";
    private const int AnswerMs = 4000;

    public string Exe { get; } = exe;

    public string Pipe { get; } = PipeName("PlayerPlus", profile);

    public string OwnPipe { get; } = OwnPipeFor(profile);

    // the process that answered last
    public int ProcessId { get; private set; }

    public static string OwnPipeFor(string? profile) => PipeName("ExplorerPlus", profile);

    private static string PipeName(string app, string? profile) =>
        $"{app}.{Process.GetCurrentProcess().SessionId}{(string.IsNullOrEmpty(profile) ? "" : "." + profile)}";

    // what Player+'s installer wrote: where it is and the formats it plays
    public static PlayerPlusApp? Find(RegistryKey user, string? profile = null)
    {
        using var install = user.OpenSubKey(@"Software\PlayerPlus\Install");
        if (install?.GetValue("Path") is not string folder) return null;
        var exe = Path.Combine(folder, "PlayerPlus.exe");
        if (!File.Exists(exe)) return null;
        using var formats = user.OpenSubKey(@"Software\PlayerPlus\Capabilities\FileAssociations");
        var media = new Dictionary<string, PlayerMedia>(StringComparer.OrdinalIgnoreCase);
        foreach (var ext in formats?.GetValueNames() ?? [])
            if (formats!.GetValue(ext) is string id && id.StartsWith("PlayerPlus.", StringComparison.Ordinal)
                && Enum.TryParse<PlayerMedia>(id["PlayerPlus.".Length..], out var kind)) media[ext] = kind;
        return media.Count == 0 ? null : new PlayerPlusApp(exe, media, profile);
    }

    public PlayerMedia? KindOf(string? path) =>
        path is not null && media.TryGetValue(Path.GetExtension(path), out var kind) ? kind : null;

    public static bool IsPlayerProgId(string? progId) =>
        progId is not null && (progId.StartsWith("PlayerPlus.", StringComparison.OrdinalIgnoreCase)
                               || progId.Equals(@"Applications\PlayerPlus.exe", StringComparison.OrdinalIgnoreCase));

    public Task<PlayerAnswer> OpenListAsync(PlayerListRequest request) => SendAsync(Line("open-list", request, OwnPipe), 0);

    public Task<PlayerAnswer> PreviewAsync(PlayerListRequest request) => SendAsync(Line("preview", request, OwnPipe), 0);

    public Task<PlayerAnswer> ClosePreviewAsync() => SendAsync(Line("preview-close", null, OwnPipe), 0);

    // a player that isn't running yet: it takes the request once its pipe is up
    public async Task<PlayerAnswer> StartAsync(string command, PlayerListRequest request, params string[] arguments)
    {
        if (!await Task.Run(() => Launch(arguments)).ConfigureAwait(false)) return PlayerAnswer.NotRunning;
        return await SendAsync(Line(command, request, OwnPipe), 8000).ConfigureAwait(false);
    }

    public bool Launch(params string[] arguments)
    {
        var info = new ProcessStartInfo(Exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(Exe) };
        foreach (var a in arguments) info.ArgumentList.Add(a);
        if (!string.IsNullOrEmpty(profile)) info.Environment[ProfileVariable] = profile;
        try
        {
            Process.Start(info)?.Dispose();
            return true;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { return false; }
    }

    internal static byte[] Line(string command, PlayerListRequest? request, string from)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteNumber("v", Version);
            w.WriteString("cmd", command);
            w.WriteString("from", from);
            w.WriteBoolean("reply", true);
            if (request is not null)
            {
                if (request.Files is { } files) WriteList(w, "files", files);
                if (request.Current is { } current) w.WriteString("current", current);
                if (request.Selected.Count > 0) WriteList(w, "selected", request.Selected);
                if (request.Title is { } title) w.WriteString("title", title);
                if (request.Slideshow) w.WriteBoolean("slideshow", true);
                if (request.Sync) w.WriteBoolean("sync", true);
                if (request.Bounds is { } b)
                {
                    w.WriteStartArray("bounds");
                    foreach (var n in new[] { b.X, b.Y, b.Width, b.Height }) w.WriteNumberValue(n);
                    w.WriteEndArray();
                }
            }
            w.WriteEndObject();
        }
        stream.WriteByte((byte)'\n');
        return stream.ToArray();
    }

    private static void WriteList(Utf8JsonWriter w, string name, IReadOnlyList<string> values)
    {
        w.WriteStartArray(name);
        foreach (var v in values) w.WriteStringValue(v);
        w.WriteEndArray();
    }

    private Task<PlayerAnswer> SendAsync(byte[] line, int waitMs) => Task.Run(async () =>
    {
        var until = Environment.TickCount64 + waitMs;
        while (true)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", Pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await client.ConnectAsync(200).ConfigureAwait(false);
                if (Kernel32.GetNamedPipeServerProcessId(client.SafePipeHandle, out var pid))
                {
                    ProcessId = pid;
                    User32.AllowSetForegroundWindow(pid);
                }
                using var cancel = new CancellationTokenSource(AnswerMs);
                await client.WriteAsync(line, cancel.Token).ConfigureAwait(false);
                using var reader = new StreamReader(client, Encoding.UTF8);
                var answer = await reader.ReadLineAsync(cancel.Token).ConfigureAwait(false);
                return answer is not null && IsOk(answer) ? PlayerAnswer.Accepted : PlayerAnswer.Declined;
            }
            catch (TimeoutException)
            {
                if (Environment.TickCount64 >= until) return PlayerAnswer.NotRunning;
            }
            // a player older than the contract has a one-way pipe and refuses this one
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException) { return PlayerAnswer.Declined; }
        }
    });

    private static bool IsOk(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return false; }
    }

    internal static PlayerMessage? Parse(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("v", out var v) || v.GetInt32() != Version) return null;
            if (Text(root, "cmd") is not { } command) return null;
            var deleted = new List<PlayerDeleted>();
            if (root.TryGetProperty("items", out var items))
                foreach (var item in items.EnumerateArray())
                    if (Text(item, "path") is { } path && Path.IsPathFullyQualified(path)) deleted.Add(new PlayerDeleted(path, Text(item, "bin")));
            return new PlayerMessage(command, Text(root, "path"), deleted);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { return null; }
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;

    // Player+'s messages, one line per connection, in order
    public static async Task ListenAsync(string pipe, Action<PlayerMessage> onMessage, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(pipe, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
                cancel.CancelAfter(AnswerMs);
                using var reader = new StreamReader(server, Encoding.UTF8);
                if (await reader.ReadLineAsync(cancel.Token).ConfigureAwait(false) is { } line && Parse(line) is { } message) onMessage(message);
            }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                try { await Task.Delay(500, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }
    }
}
