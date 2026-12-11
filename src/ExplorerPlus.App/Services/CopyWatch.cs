using System.Diagnostics;
using System.Windows.Threading;
using ExplorerPlus.App.Infrastructure;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.App.Services;

public sealed class CopyWatch : ObservableObject, IDisposable
{
    private static readonly TimeSpan ShowAfter = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan SpeedWindow = TimeSpan.FromSeconds(2);

    private readonly CancellationTokenSource _cts = new();
    private readonly TransferJob _job;
    private readonly Action<CopyWatch> _show;
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = new();
    private readonly Queue<(TimeSpan Time, long Bytes)> _samples = new();
    private double _fraction;
    private string _detail = "";
    private bool _cancelling;
    private bool _ended;

    // UI thread only; show is called once the copy has run for a while
    public CopyWatch(TransferJob job, string what, string destination, Action<CopyWatch> show)
    {
        _job = job;
        _show = show;
        Title = $"Copying {what} to {destination}";
        Progress = new Progress<CopyProgress>(OnReport);
        _timer = new DispatcherTimer { Interval = ShowAfter };
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            if (!_ended) _show(this);
        };
    }

    public string Title { get; }

    public IProgress<CopyProgress> Progress { get; }

    public CancellationToken Token => _cts.Token;

    public double Fraction
    {
        get => _fraction;
        private set => Set(ref _fraction, value);
    }

    public string Detail
    {
        get => _detail;
        private set => Set(ref _detail, value);
    }

    public bool IsCancelling
    {
        get => _cancelling;
        private set => Set(ref _cancelling, value);
    }

    public event Action? Ended;

    public void Cancel()
    {
        if (_ended || _cancelling) return;
        IsCancelling = true;
        Detail = "Cancelling…";
        _cts.Cancel();
    }

    private void OnReport(CopyProgress p)
    {
        if (_ended) return;
        if (!_clock.IsRunning)
        {
            _clock.Start();
            _job.Stop = Cancel;
            _timer.Start();
        }
        if (p.Finished)
        {
            End();
            return;
        }
        Fraction = p.Fraction;
        if (!_cancelling) Detail = DetailOf(p, Speed(p.Bytes));
    }

    // bytes a second over the last two seconds
    private double Speed(long bytes)
    {
        var now = _clock.Elapsed;
        _samples.Enqueue((now, bytes));
        while (_samples.Count > 2 && now - _samples.Peek().Time > SpeedWindow) _samples.Dequeue();
        var (then, before) = _samples.Peek();
        var seconds = (now - then).TotalSeconds;
        return seconds < 0.2 ? 0 : (bytes - before) / seconds;
    }

    public static string DetailOf(CopyProgress p, double speed)
    {
        var text = $"{SizeFormat.FormatWithBytes(p.Bytes)} of {SizeFormat.FormatWithBytes(p.TotalBytes)}";
        if (p.TotalFiles > 1) text += $" · {p.Files:N0} of {p.TotalFiles:N0} files";
        if (speed > 0) text += $" · {SizeFormat.FormatWithBytes((long)speed)}/s";
        return text;
    }

    private void End()
    {
        if (_ended) return;
        _ended = true;
        _timer.Stop();
        _job.Stop = null;
        Ended?.Invoke();
    }

    public void Dispose()
    {
        End();
        _cts.Dispose();
    }
}
