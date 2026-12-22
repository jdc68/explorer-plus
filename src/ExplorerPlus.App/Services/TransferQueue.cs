using System.Collections.ObjectModel;
using ExplorerPlus.App.Infrastructure;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.App.Services;

public enum TransferState { Queued, Running }

public sealed class TransferJob : ObservableObject
{
    private TransferState _state;

    internal TransferJob(string title, string detail, IReadOnlyList<string?> paths, Func<TransferJob, Task> work)
    {
        Title = title;
        Detail = detail;
        Paths = paths;
        Work = work;
    }

    public string Title { get; internal set; }

    /// <summary>Where the items go, for the transfers list.</summary>
    public string Detail { get; }

    internal IReadOnlyList<string?> Paths { get; }

    internal Func<TransferJob, Task> Work { get; }

    // set while Explorer+ copies on its own, so the transfers list can cancel it
    public Action? Stop { get; set; }

    private readonly CancellationTokenSource _quit = new();

    // cancelled by Quit now; the work stops its copy through it
    public CancellationToken QuitToken => _quit.Token;

    internal void Quit() => _quit.Cancel();

    internal BusyOperation? Busy { get; set; }

    internal TaskCompletionSource<bool> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TransferState State
    {
        get => _state;
        internal set
        {
            if (Set(ref _state, value)) OnPropertyChanged(nameof(IsQueued));
        }
    }

    public bool IsQueued => _state == TransferState.Queued;

    public double Fraction { get; private set; }

    public bool HasErrors { get; private set; }

    // never goes back: a copy can start over when the shell takes the rest
    public void Report(double fraction, bool errors)
    {
        Fraction = Math.Max(Fraction, Math.Clamp(fraction, 0, 1));
        HasErrors |= errors;
        TransferQueue.OnProgress();
    }
}

/// <summary>
/// Runs copies and moves (paste, drops between Explorer+ panes and windows, copy or move to the other pane) so they
/// don't fight over the same disks: jobs on different physical disks run at the same time, jobs that share a disk wait
/// in line (see <see cref="TransferScheduler{T}"/>). Each job shows Windows' own progress and conflict dialogs while it
/// runs, or Explorer+'s progress window on the fast copy path. Queued jobs can be cancelled or started right away. App-wide and UI-thread only.
/// </summary>
public static class TransferQueue
{
    private static readonly TransferScheduler<TransferJob> Scheduler = new();

    public static ObservableCollection<TransferJob> Jobs { get; } = [];

    public static event Action? Changed;

    public static event Action? Progressed;

    // since the queue was last empty
    private static int _finished;
    private static bool _failed;

    public static double Overall => Jobs.Count == 0 ? 0 : (_finished + Jobs.Sum(j => j.Fraction)) / (_finished + Jobs.Count);

    public static bool HasErrors => _failed || Jobs.Any(j => j.HasErrors);

    internal static void OnProgress() => Progressed?.Invoke();

    public static int RunningCount => Jobs.Count(j => j.State == TransferState.Running);

    public static string Summary
    {
        get
        {
            var running = RunningCount;
            var queued = Jobs.Count - running;
            if (Jobs.Count == 0) return "";
            var text = running == 1 ? "1 transfer running" : $"{running} transfers running";
            return queued == 0 ? text : $"{text}, {queued} queued";
        }
    }

    /// <summary>
    /// Adds a job and returns once it has run (true) or was cancelled before it started (false). The paths are the
    /// folders it reads and writes; a null entry (a place that isn't a drive or share) makes it run alone. With queueing
    /// turned off in Settings, the job starts at once.
    /// </summary>
    public static Task<bool> Enqueue(string title, string detail, IReadOnlyList<string?> paths, Func<TransferJob, Task> work,
        string kind = BusyOperation.Copy)
    {
        var job = new TransferJob(title, detail, paths, work);
        // a queued job counts too, so a quit doesn't slip in between two jobs
        job.Busy = BusyOperations.Shared.Enter(title, kind, () => StopForQuit(job));
        Jobs.Add(job);
        Scheduler.Add(job);
        Changed?.Invoke();
        if (AppSettings.Current.QueueTransfers) _ = ResolveAsync(job);
        else if (Scheduler.RunNow(job)) Start(job);
        return job.Done.Task;
    }

    /// <summary>Starts a queued job now, next to whatever already runs.</summary>
    public static void RunNow(TransferJob job)
    {
        if (job.IsQueued && Jobs.Contains(job) && Scheduler.RunNow(job)) Start(job);
    }

    public static void Cancel(TransferJob job)
    {
        if (!job.IsQueued || !Scheduler.Cancel(job)) return;
        Jobs.Remove(job);
        ResetWhenEmpty();
        job.Done.TrySetResult(false);
        job.Busy?.Dispose();
        Changed?.Invoke();
        StartReady();
    }

    private static void ResetWhenEmpty()
    {
        if (Jobs.Count > 0) return;
        _finished = 0;
        _failed = false;
    }

    private static void StopForQuit(TransferJob job)
    {
        // a job a cancel lets start is stopped too: its turn in the stop comes later
        if (job.IsQueued) Cancel(job);
        else job.Quit();
    }

    private static async Task ResolveAsync(TransferJob job)
    {
        HashSet<string>? keys = null;
        try { keys = await DiskKeys.ResolveAsync(job.Paths); }
        catch { /* unknown disks: the job runs alone */ }
        Scheduler.Resolve(job, keys);
        StartReady();
    }

    private static void StartReady()
    {
        foreach (var job in Scheduler.TakeStartable()) Start(job);
    }

    private static async void Start(TransferJob job)
    {
        job.State = TransferState.Running;
        Changed?.Invoke();
        try { await job.Work(job); }
        catch { /* the work reports its own errors */ }
        Scheduler.Finish(job);
        Jobs.Remove(job);
        _finished++;
        _failed |= job.HasErrors;
        ResetWhenEmpty();
        job.Done.TrySetResult(true);
        job.Busy?.Dispose();
        Changed?.Invoke();
        StartReady();
    }
}
