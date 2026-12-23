using System.IO.Pipes;
using System.Text;
using ExplorerPlus.App.Services;
using ExplorerPlus.Core.Integration;
using ExplorerPlus.Core.Shell;
using ExplorerPlus.Core.Threading;
using Microsoft.Win32;

namespace ExplorerPlus.Core.Tests;

public sealed class PlayerPlusTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("xp-player-").FullName;
    private readonly string _profile = "t" + Guid.NewGuid().ToString("N");

    public void Dispose() => Directory.Delete(_dir, true);

    private PlayerPlusApp App() => new(Path.Combine(_dir, "none.exe"), new Dictionary<string, PlayerMedia> { [".mp4"] = PlayerMedia.Video }, _profile);

    [Fact]
    public void Finds_player_and_its_formats_in_the_registry()
    {
        const string scratch = @"Software\ExplorerPlusTests\Player";
        using var root = Registry.CurrentUser.CreateSubKey(scratch);
        try
        {
            Assert.Null(PlayerPlusApp.Find(root));
            File.WriteAllText(Path.Combine(_dir, "PlayerPlus.exe"), "");
            using (var install = root.CreateSubKey(@"Software\PlayerPlus\Install")) install.SetValue("Path", _dir);
            using (var types = root.CreateSubKey(@"Software\PlayerPlus\Capabilities\FileAssociations"))
            {
                types.SetValue(".mp4", "PlayerPlus.Video");
                types.SetValue(".jpg", "PlayerPlus.Photo");
                types.SetValue(".txt", "Other.App");
            }
            var app = PlayerPlusApp.Find(root)!;
            Assert.Equal(PlayerMedia.Video, app.KindOf(@"C:\a.MP4"));
            Assert.Equal(PlayerMedia.Photo, app.KindOf(@"C:\a.jpg"));
            Assert.Null(app.KindOf(@"C:\a.txt"));
            Assert.Null(app.KindOf(null));
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(scratch); }
    }

    [Theory]
    [InlineData("PlayerPlus.Video", true)]
    [InlineData(@"Applications\PlayerPlus.exe", true)]
    [InlineData("VLC.mp4", false)]
    [InlineData(null, false)]
    public void Knows_its_own_types(string? progId, bool own) => Assert.Equal(own, PlayerPlusApp.IsPlayerProgId(progId));

    [Fact]
    public void Writes_the_contract()
    {
        var line = Encoding.UTF8.GetString(PlayerPlusApp.Line("open-list",
            new PlayerListRequest([@"C:\b.mp4", @"C:\a.mp4"], @"C:\a.mp4") { Title = "Clips", Sync = true, Bounds = (-5, 0, 10, 20) }, "ExplorerPlus.1"));
        Assert.Equal("""{"v":1,"cmd":"open-list","from":"ExplorerPlus.1","reply":true,"files":["C:\\b.mp4","C:\\a.mp4"],"current":"C:\\a.mp4","title":"Clips","sync":true,"bounds":[-5,0,10,20]}""" + "\n", line);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"v":2,"cmd":"select-sync"}""")]
    [InlineData("""{"v":1,"cmd":"deleted","items":[1]}""")]
    public void Drops_what_it_cannot_read(string line) => Assert.Null(PlayerPlusApp.Parse(line));

    [Fact]
    public async Task Answers_tell_running_busy_and_old_players_apart()
    {
        var app = App();
        Assert.Equal(PlayerAnswer.NotRunning, await app.ClosePreviewAsync());

        async Task<PlayerAnswer> Ask(string answer)
        {
            await using var server = new NamedPipeServerStream(app.Pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var asked = app.ClosePreviewAsync();
            await server.WaitForConnectionAsync();
            using var reader = new StreamReader(server);
            Assert.Contains("preview-close", await reader.ReadLineAsync());
            await server.WriteAsync(Encoding.UTF8.GetBytes(answer + "\n"));
            return await asked;
        }
        Assert.Equal(PlayerAnswer.Accepted, await Ask("""{"v":1,"ok":true}"""));
        Assert.Equal(PlayerAnswer.Declined, await Ask("""{"v":1,"ok":false}"""));

        await using var old = new NamedPipeServerStream(app.Pipe, PipeDirection.In, 1);
        Assert.Equal(PlayerAnswer.Declined, await app.ClosePreviewAsync());
    }

    [Fact]
    public async Task Hears_what_the_player_says()
    {
        var pipe = PlayerPlusApp.OwnPipeFor(_profile);
        using var stop = new CancellationTokenSource();
        var heard = System.Threading.Channels.Channel.CreateUnbounded<PlayerMessage>();
        var listening = PlayerPlusApp.ListenAsync(pipe, m => heard.Writer.TryWrite(m), stop.Token);
        foreach (var line in new[] { """{"v":1,"cmd":"select-sync","path":"C:\\a.mp4"}""", "junk", """{"v":1,"cmd":"deleted","items":[{"path":"C:\\a.mp4","bin":"C:\\$R1.mp4"},{"path":"rel"}]}""" })
        {
            await using var client = new NamedPipeClientStream(".", pipe, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(5000);
            await client.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
        }
        using var limit = new CancellationTokenSource(5000);
        Assert.Equal(@"C:\a.mp4", (await heard.Reader.ReadAsync(limit.Token)).Path);
        var deleted = await heard.Reader.ReadAsync(limit.Token);
        Assert.Equal([new PlayerDeleted(@"C:\a.mp4", @"C:\$R1.mp4")], deleted.Deleted);
        await stop.CancelAsync();
        await listening;
    }

    [Fact]
    public async Task A_delete_in_the_player_is_undone_from_the_bin()
    {
        var file = Path.Combine(_dir, "clip.mp4");
        File.WriteAllText(file, "movie");
        var log = new FileOpLog();
        var pidl = await StaWorkerPool.General.Run(() => ShellNative.TryParse(file)!);
        await FileOperations.DeleteAsync([pidl], IntPtr.Zero, permanent: false, confirm: false, log: log);
        Assert.False(File.Exists(file));
        var bin = log.TopLevel(FileOpKind.Delete).Select(e => e.RecycledItem!).Single();
        string? onDisk;
        using (var native = bin.ToNative()) onDisk = ShellNative.GetName(native.Ptr, ExplorerPlus.Interop.SIGDN.DESKTOPABSOLUTEPARSING);

        var record = await PlayerLink.RecordOfAsync([new PlayerDeleted(file, onDisk)]);
        Assert.NotNull(record);
        await StaWorkerPool.RunDedicated(() => record.RevertAsync(IntPtr.Zero).GetAwaiter().GetResult());
        for (var i = 0; i < 50 && !File.Exists(file); i++) await Task.Delay(100);
        Assert.Equal("movie", File.ReadAllText(file));
        // undelete leaves the $I record of this test's file in the user's bin
        if (Path.GetFileName(onDisk)!.StartsWith("$R")) File.Delete(Path.Combine(Path.GetDirectoryName(onDisk)!, "$I" + Path.GetFileName(onDisk)![2..]));
        Assert.Null(await PlayerLink.RecordOfAsync([new PlayerDeleted(file, null), new PlayerDeleted(file, @"C:\Windows\notepad.exe")]));
    }
}
