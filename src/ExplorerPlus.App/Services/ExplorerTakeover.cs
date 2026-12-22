using System.Diagnostics;
using System.Windows.Threading;
using ExplorerPlus.Core.Integration;
using ExplorerPlus.Core.Navigation;
using ExplorerPlus.Core.Shell;
using ExplorerPlus.Core.Threading;
using ExplorerPlus.Interop;

namespace ExplorerPlus.App.Services;

public sealed class ExplorerTakeover
{
    private const string FrameClass = "CabinetWClass";
    private const string TabClass = "ShellTabWindowClass";
    private const int MaxTracked = 256;

    // how long a window may stay hidden before it is given back
    private static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(3);
    // a big folder can take long to finish, its selection isn't waited for longer than this
    private static readonly TimeSpan ReadyLimit = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan OpenLimit = TimeSpan.FromSeconds(5);

    private static readonly object Gate = new();
    private static Func<string[], Task>? _open;
    private static ExplorerTakeover? _current;

    private readonly Func<string[], Task> _openFolder;
    private readonly User32.WinEventProc _onEvent;
    private readonly Dispatcher _dispatcher;
    private volatile bool _stopped;

    // hook thread and readers
    private readonly object _lock = new();
    private readonly HashSet<IntPtr> _seen = []; // also the windows open before the start, which are in use
    private readonly Dictionary<IntPtr, IntPtr> _bornIn = []; // tab to frame
    private readonly HashSet<IntPtr> _waitingForShow = [];
    private readonly Dictionary<IntPtr, HiddenWindow> _hidden = [];

    public static void Start(Func<string[], Task> open)
    {
        _open = open;
        Task.Run(Sync);
    }

    // after a change of the setting or of the default file manager
    public static void Sync()
    {
        lock (Gate)
        {
            var wanted = _open is not null && AppSettings.Current.TakeOverExplorer && IsDefaultFileManager();
            if (wanted == _current is not null) return;
            if (wanted) _current = new ExplorerTakeover(_open!);
            else StopCurrent();
        }
    }

    public static void Stop()
    {
        lock (Gate)
        {
            _open = null;
            StopCurrent();
        }
    }

    private static void StopCurrent()
    {
        _current?.Close();
        _current = null;
    }

    private static bool IsDefaultFileManager()
    {
        try { return Environment.ProcessPath is { } exe && DefaultFileManager.ForCurrentUser().GetStatus(exe).State == DefaultFileManagerState.On; }
        catch { return false; }
    }

    private ExplorerTakeover(Func<string[], Task> open)
    {
        _openFolder = open;
        _onEvent = OnEvent;
        var started = new TaskCompletionSource<Dispatcher>();
        var thread = new Thread(() =>
        {
            const uint flags = User32.WINEVENT_OUTOFCONTEXT | User32.WINEVENT_SKIPOWNPROCESS;
            var foreground = User32.SetWinEventHook(User32.EVENT_SYSTEM_FOREGROUND, User32.EVENT_SYSTEM_FOREGROUND, 0, _onEvent, 0, 0, flags);
            var objects = User32.SetWinEventHook(User32.EVENT_OBJECT_CREATE, User32.EVENT_OBJECT_SHOW, 0, _onEvent, 0, 0, flags);
            for (var h = User32.FindWindowEx(0, 0, FrameClass, null); h != 0; h = User32.FindWindowEx(0, h, FrameClass, null))
                lock (_lock) _seen.Add(h);
            started.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
            User32.UnhookWinEvent(foreground);
            User32.UnhookWinEvent(objects);
        })
        // late means a visible flash
        { IsBackground = true, Name = "ExplorerTakeover", Priority = ThreadPriority.Highest };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        _dispatcher = started.Task.Result;
    }

    private void Close()
    {
        _stopped = true;
        _dispatcher.InvokeShutdown();
        List<HiddenWindow> hidden;
        lock (_lock) hidden = [.. _hidden.Values];
        foreach (var window in hidden) window.GiveBack();
    }

    private void OnEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject != 0 || idChild != 0 || hwnd == IntPtr.Zero || _stopped) return;
        if (evt == User32.EVENT_OBJECT_DESTROY)
        {
            lock (_lock)
            {
                _seen.Remove(hwnd);
                _bornIn.Remove(hwnd);
                _waitingForShow.Remove(hwnd);
            }
            return;
        }

        var name = User32.GetClassName(hwnd);
        if (evt == User32.EVENT_OBJECT_CREATE && name == TabClass)
        {
            var frame = User32.GetAncestor(hwnd, User32.GA_ROOT);
            lock (_lock)
            {
                if (_bornIn.Count >= MaxTracked) _bornIn.Clear();
                _bornIn[hwnd] = frame;
            }
            if (User32.GetClassName(frame) == FrameClass) ConsiderOnce(frame);
        }
        else if (name == FrameClass)
        {
            // a new window comes to the foreground about 0.1 s before it shows, and long before its own create event
            ConsiderOnce(hwnd);
            bool waiting;
            lock (_lock) waiting = evt == User32.EVENT_OBJECT_SHOW && _waitingForShow.Remove(hwnd);
            if (waiting) Consider(hwnd);
        }
    }

    private void ConsiderOnce(IntPtr frame)
    {
        lock (_lock)
            if (!_seen.Add(frame)) return;
        Consider(frame);
    }

    private void Consider(IntPtr hwnd)
    {
        if (User32.GetAsyncKeyState(User32.VK_SHIFT) < 0) return;
        // fails for the windows of elevated programs, which are left alone
        if (HiddenWindow.TryHide(hwnd) is not { } window) return;
        lock (_lock) _hidden[hwnd] = window;
        _ = TakeAsync(window);
    }

    private async Task TakeAsync(HiddenWindow window)
    {
        try
        {
            var reading = StaWorkerPool.RunDedicated(() => ReadAndTake(window), "ExplorerTakeover read");
            // the read hangs when File Explorer does, for example on a server that is off
            if (await Task.WhenAny(reading, Task.Delay(ReadLimit + ReadyLimit)) != reading) window.GiveBack();
            await reading;
        }
        catch { /* given back below */ }
        finally
        {
            window.GiveBack();
            lock (_lock) _hidden.Remove(window.Handle);
        }
    }

    private bool ReadAndTake(HiddenWindow window)
    {
        if (!IsExplorer(window.Handle)) return false;
        var clock = Stopwatch.StartNew();
        while (!_stopped && User32.IsWindow(window.Handle))
        {
            var found = ExplorerWindow.TryRead(window.Handle);
            if (found is not null)
            {
                if (found.TabCount != 1 || !IsNewTab(window.Handle, found.Tab)) return false;
                if (TakeoverRules.ArgumentsFor(found.Folder, found.Selected) is not { } args) return false;
                if (found.Ready || clock.Elapsed > ReadyLimit) return Take(window, found, args);
            }
            if (clock.Elapsed > ReadLimit)
            {
                // Windows can make a window ahead of time and show it later
                if (!User32.IsWindowVisible(window.Handle))
                    lock (_lock) _waitingForShow.Add(window.Handle);
                return false;
            }
            Thread.Sleep(15);
        }
        return false;
    }

    private bool Take(HiddenWindow window, ExplorerWindow found, string[] args)
    {
        if (_stopped || !window.TryClaim()) return false;
        try
        {
            // the File Explorer window goes only once the folder is open here
            if (!_openFolder(args).Wait(OpenLimit)) return false;
            found.Browser.Quit();
            window.Closed();
            return true;
        }
        finally { window.Release(); }
    }

    // a tab dragged out of another File Explorer window was born there
    private bool IsNewTab(IntPtr frame, IntPtr tab)
    {
        lock (_lock) return _bornIn.TryGetValue(tab, out var born) && born == frame;
    }

    private static bool IsExplorer(IntPtr hwnd)
    {
        User32.GetWindowThreadProcessId(hwnd, out var pid);
        using var process = Process.GetProcessById(pid);
        return process.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase);
    }

    // Fully transparent rather than hidden, so File Explorer goes on loading and nothing flashes
    private sealed class HiddenWindow
    {
        private enum State { Hidden, Claimed, Done }

        private readonly object _gate = new();
        private State _state;

        public IntPtr Handle { get; }

        private HiddenWindow(IntPtr handle) => Handle = handle;

        public static HiddenWindow? TryHide(IntPtr hwnd)
        {
            var style = (long)User32.GetWindowLongPtr(hwnd, User32.GWL_EXSTYLE);
            if ((style & User32.WS_EX_LAYERED) != 0) return null;
            User32.SetWindowLongPtr(hwnd, User32.GWL_EXSTYLE, (IntPtr)(style | User32.WS_EX_LAYERED));
            if (User32.SetLayeredWindowAttributes(hwnd, 0, 0, User32.LWA_ALPHA)) return new HiddenWindow(hwnd);
            Unlayer(hwnd);
            return null;
        }

        public bool TryClaim()
        {
            lock (_gate)
            {
                if (_state != State.Hidden) return false;
                _state = State.Claimed;
                return true;
            }
        }

        public void Closed()
        {
            lock (_gate) _state = State.Done;
        }

        public void Release()
        {
            lock (_gate)
                if (_state == State.Claimed) _state = State.Hidden;
        }

        public void GiveBack()
        {
            lock (_gate)
            {
                if (_state != State.Hidden) return;
                _state = State.Done;
            }
            User32.SetLayeredWindowAttributes(Handle, 0, 255, User32.LWA_ALPHA);
            Unlayer(Handle);
        }

        private static void Unlayer(IntPtr hwnd) =>
            User32.SetWindowLongPtr(hwnd, User32.GWL_EXSTYLE, (IntPtr)((long)User32.GetWindowLongPtr(hwnd, User32.GWL_EXSTYLE) & ~User32.WS_EX_LAYERED));
    }
}
