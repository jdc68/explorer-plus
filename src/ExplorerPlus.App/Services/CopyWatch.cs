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
    private bool _shown;
    private bool _verifying;
    private string _title;
    private bool _verify;
    private readonly string _verifyTitle;
    private readonly bool _move;
    private CopyStage _stage;

    // UI thread only; show is called once the copy has run for a while
    public CopyWatch(TransferJob job, string what, string destination, bool verify, Action<CopyWatch> show, bool move = false)
    {
        _move = move;
        _job = job;
        _show = show;
        _title = $"{(move ? "Moving" : "Copying")} {what} to {destination}";
        _verifyTitle = $"Verifying {what} in {destination}";
        _verify = verify && !move;
        Progress = new Progress<CopyProgress>(OnReport);
        VerifyProgress = new Progress<CopyProgress>(OnVerifyReport);
        _timer = new DispatcherTimer { Interval = ShowAfter };
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            if (_ended || _shown) return;
            _shown = true;
            _show(this);
        };
    }

    public string Title
    {
        get => _title;
        private set => Set(ref _title, value);
    }

    public string Caption => _verifying ? "Verifying" : _move ? "Moving" : "Copying";

    // the check box in the progress window, for this copy only
    public bool Verify
    {
        get => _verify;
        set => Set(ref _verify, value);
    }

    public bool CanChooseVerify => !_verifying && !_move;

    public IProgress<CopyProgress> Progress { get; }

    public IProgress<CopyProgress> VerifyProgress { get; }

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

    // the window stays up, or comes back when the shell finished the copy
    public void BeginVerify()
    {
        _verifying = true;
        _ended = false;
        _samples.Clear();
        _clock.Restart();
        _job.Stop = Cancel;
        _job.Title = _verifyTitle;
        Title = _verifyTitle;
        Fraction = 0;
        Detail = "";
        OnPropertyChanged(nameof(Caption));
        OnPropertyChanged(nameof(CanChooseVerify));
        if (!_shown) _timer.Start();
    }

    private void OnVerifyReport(CopyProgress p)
    {
        if (_ended) return;
        Fraction = p.Fraction;
        if (!_cancelling) Detail = DetailOf(p, Speed(p.Bytes));
    }

    private void OnReport(CopyProgress p)
    {
        if (_ended || _verifying) return;
        if (!_clock.IsRunning)
        {
            _clock.Start();
            _job.Stop = Cancel;
            _timer.Start();
        }
        if (p.Finished)
        {
            if (!p.All || !Verify) End();
            return;
        }
        if (_stage != p.Stage)
        {
            _stage = p.Stage;
            _samples.Clear();
        }
        Fraction = p.Fraction;
        if (!_cancelling) Detail = (p.Stage == CopyStage.Checking ? "Checking the copy: " : "") + DetailOf(p, Speed(p.Bytes));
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
        _shown = false;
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
