using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using ExplorerPlus.App.Services;
using ExplorerPlus.Core.Shell;
using ExplorerPlus.Core.Threading;
using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Tests;

// each test has its own counter; BusyOperations.Shared belongs to the running app
public class BusyOperationsTests : IDisposable
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(20);

    private readonly string _root = Directory.CreateTempSubdirectory("epp-busy-").FullName;

    public void Dispose()
    {
        for (var attempt = 0; attempt < 20 && Directory.Exists(_root); attempt++)
            try { Directory.Delete(_root, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(100); }
    }

    private static Task<Pidl> ParseAsync(string path) => StaWorkerPool.General.Run(() => ShellNative.Parse(path));

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private sealed class Sync<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    [Fact]
    public void Entering_and_leaving_counts_running_operations_also_nested_ones()
    {
        var busy = new BusyOperations();
        var changes = 0;
        busy.Changed += () => Interlocked.Increment(ref changes);
        Assert.Equal(0, busy.Count);
        Assert.True(busy.WhenIdle.IsCompleted);

        var outer = busy.Enter("Copy 3 items", BusyOperation.Copy);
        var inner = busy.Enter("Delete 1 item", BusyOperation.Delete);
        Assert.Equal(2, busy.Count);
        Assert.Equal(["Copy 3 items", "Delete 1 item"], busy.Running.Select(o => o.Title));
        var idle = busy.WhenIdle;
        Assert.False(idle.IsCompleted);

        inner.Dispose();
        inner.Dispose(); // leaving twice counts once
        Assert.Equal(1, busy.Count);
        Assert.False(idle.IsCompleted);

        outer.Dispose();
        Assert.Equal(0, busy.Count);
        Assert.True(idle.IsCompleted);
        Assert.True(busy.WhenIdle.IsCompleted);
        Assert.Equal(4, changes);

        using (busy.Enter("Undo copy")) Assert.False(busy.WhenIdle.IsCompleted);
        Assert.True(busy.WhenIdle.IsCompleted);
    }

    [Fact]
    public async Task The_all_done_wait_has_a_time_limit_and_can_be_cancelled()
    {
        var busy = new BusyOperations();
        Assert.True(await busy.WaitAsync(TimeSpan.FromMilliseconds(10)));

        var operation = busy.Enter("Copy “a.txt”", BusyOperation.Copy);
        Assert.False(await busy.WaitAsync(TimeSpan.FromMilliseconds(50)));
        using (var cts = new CancellationTokenSource(50))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => busy.WaitAsync(Long, cts.Token));

        var waiting = busy.WaitAsync(Long);
        _ = Task.Run(async () =>
        {
            await Task.Delay(100);
            operation.Dispose();
        });
        Assert.True(await waiting);
    }

    [Fact]
    public async Task A_quit_waits_for_a_running_operation_and_then_goes_on()
    {
        var busy = new BusyOperations();
        var stops = 0;
        var operation = busy.Enter("Copy 2 items", BusyOperation.Copy, () => stops++);
        var quitNow = new TaskCompletionSource();

        var quit = busy.FinishAsync(quitNow.Task, Long);
        await Task.Delay(200);
        Assert.False(quit.IsCompleted);

        operation.Dispose();
        await quit.WaitAsync(Long);
        Assert.Equal(0, stops);

        // nothing running: a quit goes on at once
        Assert.True(busy.FinishAsync(new TaskCompletionSource().Task, Long).IsCompleted);
    }

    [Fact]
    public async Task Quit_now_and_the_quit_switch_ask_every_operation_to_stop_and_wait_at_most_the_limit()
    {
        var busy = new BusyOperations();
        BusyOperation? copy = null;
        copy = busy.Enter("Copy 2 items", BusyOperation.Copy, () => copy!.Dispose());
        var deleteAsked = 0;
        var delete = busy.Enter("Delete 1 item", BusyOperation.Delete, () => deleteAsked++);
        var quitNow = new TaskCompletionSource();

        var quit = busy.FinishAsync(quitNow.Task, TimeSpan.FromMilliseconds(300));
        Assert.False(quit.IsCompleted);
        quitNow.SetResult();
        await quit.WaitAsync(Long);
        // the copy stopped; the delete didn't and was given up on after the limit
        Assert.Equal(1, deleteAsked);
        Assert.Equal(["Delete 1 item"], busy.Running.Select(o => o.Title));

        // --quit: asked to stop before any wait
        delete.Dispose();
        var stopped = 0;
        BusyOperation? job = null;
        job = busy.Enter("Move 3 items", BusyOperation.Move, () => { stopped++; job!.Dispose(); });
        await busy.FinishAsync(Task.CompletedTask, Long).WaitAsync(Long);
        Assert.Equal(1, stopped);
        Assert.Equal(0, busy.Count);
    }

    [Fact]
    public async Task Quit_now_stops_a_fast_copy_part_way_and_leaves_no_partial_file_and_nothing_to_undo()
    {
        var big = Path.Combine(Folder("from"), "big.bin");
        using (var stream = new FileStream(big, FileMode.CreateNew)) stream.SetLength(1L << 30);
        var dest = Folder("dest");
        var busy = new BusyOperations();
        var log = new FileOpLog();
        using var cancel = new CancellationTokenSource();
        var quitNow = new TaskCompletionSource();
        var cut = false;

        var running = busy.Enter("Copy “big.bin”", BusyOperation.Copy, cancel.Cancel);
        var copy = Task.Run(() =>
        {
            using (running)
                return FastCopy.Run([big], dest, log, new Sync<CopyProgress>(p =>
                {
                    if (p.Bytes <= 0 || p.Bytes >= p.TotalBytes || cut) return;
                    cut = true;
                    quitNow.TrySetResult();
                }), cancel.Token, _ => true);
        });
        await busy.FinishAsync(quitNow.Task, Long).WaitAsync(Long);
        var result = await copy;

        Assert.True(cut, "the copy ended before it could be stopped part way");
        Assert.True(result.Cancelled);
        Assert.Empty(result.Copied);
        Assert.Empty(result.ForShell);
        Assert.False(File.Exists(Path.Combine(dest, "big.bin")));
        Assert.Empty(Directory.GetFileSystemEntries(dest));
        Assert.Empty(log.TopLevel(FileOpKind.Copy));
        Assert.Equal(0, busy.Count);
    }

    [Fact]
    public async Task A_stopped_log_stops_a_shell_copy_before_its_next_item()
    {
        var from = Folder("many");
        var files = new List<string>();
        for (var i = 0; i < 150; i++)
        {
            var path = Path.Combine(from, $"f{i:D3}.txt");
            File.WriteAllText(path, new string('x', 2000));
            files.Add(path);
        }
        var dest = Folder("shell-dest");
        var log = new FileOpLog();
        log.Progress += p =>
        {
            if (p > 0) log.Stop();
        };
        var items = await Task.WhenAll(files.Select(ParseAsync));

        // the same-folder rename flag keeps it off the fast path
        var result = await FileOperations.CopyAsync(items, await ParseAsync(dest), IntPtr.Zero, renameOnCollision: true, log: log);

        Assert.True(log.IsStopped);
        Assert.Equal(FileOpResult.Cancelled, result);
        var copied = Directory.GetFiles(dest);
        Assert.True(copied.Length < files.Count, $"{copied.Length} of {files.Count} copied");
        foreach (var file in copied) Assert.Equal(2000, new FileInfo(file).Length);
    }

    [Fact]
    public async Task A_stopped_log_cuts_a_big_shell_copy_part_way_and_the_shell_removes_the_partial_file()
    {
        var big = Path.Combine(Folder("from"), "big.bin");
        using (var stream = new FileStream(big, FileMode.CreateNew)) stream.SetLength(1L << 30);
        var dest = Folder("shell-big");
        var log = new FileOpLog();
        var cut = false;
        log.Progress += p =>
        {
            if (p is <= 0.3 or >= 1) return;
            cut = true;
            log.Stop();
        };

        var result = await FileOperations.CopyAsync([await ParseAsync(big)], await ParseAsync(dest), IntPtr.Zero, renameOnCollision: true, log: log);

        Assert.True(cut, "the copy ended before it could be stopped part way");
        Assert.Equal(FileOpResult.Cancelled, result);
        Assert.Empty(Directory.GetFileSystemEntries(dest, "*", new EnumerationOptions { AttributesToSkip = 0 }));
        Assert.Empty(log.TopLevel(FileOpKind.Copy));
    }

    [Fact]
    public void The_wait_text_names_what_runs()
    {
        var busy = new BusyOperations();
        using var a = busy.Enter("Copy 3 items", BusyOperation.Copy);
        Assert.Equal("Finishing 1 copy", BusyOperations.Describe(busy.Running));
        using var b = busy.Enter("Copy “a.txt”", BusyOperation.Copy);
        Assert.Equal("Finishing 2 copies", BusyOperations.Describe(busy.Running));
        using var c = busy.Enter("Delete 1 item", BusyOperation.Delete);
        Assert.Equal("Finishing 3 file operations", BusyOperations.Describe(busy.Running));
        var other = new BusyOperations();
        using var d = other.Enter("Move 2 items", BusyOperation.Move);
        using var e = other.Enter("Move “b”", BusyOperation.Move);
        Assert.Equal("Finishing 2 moves", BusyOperations.Describe(other.Running));
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShutdownBlockReasonQuery(IntPtr hWnd, char[]? buffer, ref uint size);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [Fact]
    public void A_hidden_top_level_window_like_the_background_listener_takes_a_shutdown_reason()
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var listener = new HwndSource(new HwndSourceParameters("Explorer+ test listener") { WindowStyle = 0, ParentWindow = IntPtr.Zero });
                var hwnd = listener.Handle;
                Assert.Equal(IntPtr.Zero, GetParent(hwnd)); // not a child and not message-only
                Assert.Equal(hwnd, User32.GetAncestor(hwnd, User32.GA_ROOT));
                Assert.False(IsWindowVisible(hwnd));

                Assert.True(User32.ShutdownBlockReasonCreate(hwnd, "Finishing 2 copies"));
                Assert.Equal("Finishing 2 copies", Query(hwnd));
                Assert.True(User32.ShutdownBlockReasonCreate(hwnd, "Finishing 1 copy"));
                Assert.Equal("Finishing 1 copy", Query(hwnd));
                Assert.True(User32.ShutdownBlockReasonDestroy(hwnd));
                Assert.Null(Query(hwnd));
            }
            catch (Exception ex) { error = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());

        static string? Query(IntPtr hwnd)
        {
            uint size = 0;
            if (!ShutdownBlockReasonQuery(hwnd, null, ref size) || size == 0) return null;
            var buffer = new char[size];
            return ShutdownBlockReasonQuery(hwnd, buffer, ref size) ? new string(buffer).TrimEnd('\0') : null;
        }
    }
}
