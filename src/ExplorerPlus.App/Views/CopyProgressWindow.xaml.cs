using System.Windows;
using ExplorerPlus.App.Services;

namespace ExplorerPlus.App.Views;

public partial class CopyProgressWindow : Window
{
    private readonly CopyWatch _watch;
    private bool _ended;

    private CopyProgressWindow(CopyWatch watch)
    {
        InitializeComponent();
        UiScale.Attach(this);
        _watch = watch;
        DataContext = watch;
        watch.Ended += OnEnded;
        // closing it cancels, like Windows' own copy window
        Closed += (_, _) =>
        {
            watch.Ended -= OnEnded;
            if (!_ended) watch.Cancel();
        };
    }

    public static void Open(Window? owner, CopyWatch watch)
    {
        var window = new CopyProgressWindow(watch);
        if (owner is { IsVisible: true }) window.Owner = owner;
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            window.ShowInTaskbar = true;
        }
        window.Show();
    }

    // its window is closing and the copy goes on, so it stands on its own
    public void Release()
    {
        Owner = null;
        ShowInTaskbar = true;
    }

    private void OnEnded()
    {
        _ended = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        CancelButton.IsEnabled = false;
        _watch.Cancel();
    }
}
