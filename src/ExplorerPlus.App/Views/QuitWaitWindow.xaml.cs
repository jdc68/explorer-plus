using System.Windows;
using ExplorerPlus.App.Services;

namespace ExplorerPlus.App.Views;

public partial class QuitWaitWindow : Window
{
    private const int Listed = 5;

    private readonly BusyOperations _busy;
    private readonly Action _quitNow;
    private bool _stopping, _done;

    public QuitWaitWindow(BusyOperations busy, Action quitNow)
    {
        InitializeComponent();
        UiScale.Attach(this);
        _busy = busy;
        _quitNow = quitNow;
        busy.Changed += OnChanged;
        Closed += (_, _) =>
        {
            busy.Changed -= OnChanged;
            if (!_done) QuitNow(); // closing it is Quit now, as closing a copy's window cancels it
        };
        Update();
    }

    // closes it without quitting now
    public void Done()
    {
        _done = true;
        Close();
    }

    private void OnChanged() => Dispatcher.BeginInvoke(Update);

    private void Update()
    {
        var running = _busy.Running;
        if (running.Count == 0) return;
        Heading.Text = _stopping ? "Stopping, then quitting" : $"{BusyOperations.Describe(running)}, then quitting";
        var lines = running.Take(Listed).Select(o => o.Title).ToList();
        if (running.Count > Listed) lines.Add($"and {running.Count - Listed} more");
        Detail.Text = string.Join(Environment.NewLine, lines);
    }

    private void OnQuitNow(object sender, RoutedEventArgs e) => QuitNow();

    private void QuitNow()
    {
        if (_stopping) return;
        _stopping = true;
        QuitNowButton.IsEnabled = false;
        Update();
        _quitNow();
    }
}
