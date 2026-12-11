using System.IO;
using System.Windows;
using ExplorerPlus.App.Services;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.App.Views;

public partial class ChecksumWindow : Window
{
    private static readonly TimeSpan ShowAfter = TimeSpan.FromMilliseconds(300);

    private readonly CancellationTokenSource _cts = new();
    private readonly Progress<double> _progress;
    private bool _closed;

    private ChecksumWindow(string path)
    {
        InitializeComponent();
        UiScale.Attach(this);
        Message.Text = $"Reading {Path.GetFileName(path)}. Press Esc to cancel.";
        _progress = new Progress<double>(v => Bar.Value = v);
        Closed += (_, _) =>
        {
            _closed = true;
            _cts.Cancel();
        };
    }

    // the hash, or null when cancelled; throws what reading the file threw. The window only shows for a file that takes a while
    public static async Task<string?> ComputeAsync(Window owner, string path)
    {
        var window = new ChecksumWindow(path) { Owner = owner };
        var work = FileChecksum.Sha256Async(path, window._progress, window._cts.Token);
        try
        {
            if (await Task.WhenAny(work, Task.Delay(ShowAfter)) != work)
            {
                _ = work.ContinueWith(_ => { if (!window._closed) window.Close(); }, TaskScheduler.FromCurrentSynchronizationContext());
                window.ShowDialog();
            }
            return await work;
        }
        catch (OperationCanceledException) { return null; }
        finally { window._cts.Dispose(); }
    }
}
