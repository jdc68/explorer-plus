using System.IO;
using System.Windows;
using System.Windows.Threading;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.App.Services;

public static class OpenedFiles
{
    private static readonly FileUsage Usage = new();
    private static readonly Lock WriteGate = new();
    private static Task _loading = Task.CompletedTask;
    private static DispatcherTimer? _timer;

    private static string FilePath => Path.Combine(AppPaths.DataFolder, "opened.txt");

    public static void Start()
    {
        IndexSearch.Usage = path => Usage.Score(path, DateTime.Now);
        _loading = Task.Run(() => Usage.Add(FileUsage.Read(FilePath), DateTime.Now));
    }

    public static void Clear()
    {
        Usage.Clear();
        _loading.ContinueWith(_ =>
        {
            lock (WriteGate) Usage.Write(FilePath);
        }, TaskScheduler.Default);
    }

    public static void Note(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        Usage.Record(path, DateTime.Now);
        // saved a moment later, so opening several files writes once
        _timer ??= new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) =>
        {
            _timer!.Stop();
            _loading.ContinueWith(_ =>
            {
                lock (WriteGate) Usage.Write(FilePath);
            }, TaskScheduler.Default);
        }, Application.Current.Dispatcher);
        _timer.Stop();
        _timer.Start();
    }
}
