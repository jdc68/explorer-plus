namespace ExplorerPlus.App.Services;

public sealed class BusyOperations
{
    public static BusyOperations Shared { get; } = new();

    private readonly List<BusyOperation> _running = [];
    private TaskCompletionSource _idle = Finished();

    // raised on the thread that entered or left
    public event Action? Changed;

    public int Count
    {
        get { lock (_running) return _running.Count; }
    }

    public IReadOnlyList<BusyOperation> Running
    {
        get { lock (_running) return _running.ToList(); }
    }

    public Task WhenIdle
    {
        get { lock (_running) return _idle.Task; }
    }

    // stop asks it to stop cleanly (Quit now), on the UI thread
    public BusyOperation Enter(string title, string kind = BusyOperation.Other, Action? stop = null)
    {
        var operation = new BusyOperation(this, title, kind) { Stop = stop };
        lock (_running)
        {
            if (_running.Count == 0) _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _running.Add(operation);
        }
        Changed?.Invoke();
        return operation;
    }

    internal void Leave(BusyOperation operation)
    {
        TaskCompletionSource? idle = null;
        lock (_running)
        {
            if (!_running.Remove(operation)) return;
            if (_running.Count == 0) idle = _idle;
        }
        idle?.TrySetResult();
        Changed?.Invoke();
    }

    // true once nothing runs, false when the time ran out first
    public async Task<bool> WaitAsync(TimeSpan limit, CancellationToken cancel = default)
    {
        try
        {
            await WhenIdle.WaitAsync(limit, cancel);
            return true;
        }
        catch (TimeoutException) { return false; }
    }

    public void StopAll()
    {
        foreach (var operation in Running) operation.RequestStop();
    }

    // once quitNow completes everything is asked to stop, and the wait ends after stopLimit at most
    public async Task FinishAsync(Task quitNow, TimeSpan stopLimit)
    {
        var idle = WhenIdle;
        if (await Task.WhenAny(idle, quitNow) == idle) return;
        StopAll();
        await WaitAsync(stopLimit);
    }

    public static string Describe(IReadOnlyList<BusyOperation> running)
    {
        var kinds = running.Select(o => o.Kind).Distinct().ToList();
        var kind = kinds.Count == 1 ? kinds[0] : BusyOperation.Other;
        var plural = running.Count == 1 ? kind : kind.EndsWith('y') ? kind[..^1] + "ies" : kind + "s";
        return $"Finishing {running.Count} {plural}";
    }

    private static TaskCompletionSource Finished()
    {
        var done = new TaskCompletionSource();
        done.SetResult();
        return done;
    }
}

public sealed class BusyOperation : IDisposable
{
    public const string Copy = "copy", Move = "move", Delete = "delete", Other = "file operation";

    private readonly BusyOperations _owner;

    internal BusyOperation(BusyOperations owner, string title, string kind)
    {
        _owner = owner;
        Title = title;
        Kind = kind;
    }

    public string Title { get; }

    public string Kind { get; }

    public Action? Stop { get; set; }

    internal void RequestStop()
    {
        try { Stop?.Invoke(); }
        catch (ObjectDisposedException) { /* it ended meanwhile */ }
    }

    public void Dispose() => _owner.Leave(this);
}
