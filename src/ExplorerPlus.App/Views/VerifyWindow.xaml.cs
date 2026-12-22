using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ExplorerPlus.App.Services;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.App.Views;

public partial class VerifyWindow : Window
{
    internal VerifyWindow(VerifyResult result)
    {
        InitializeComponent();
        UiScale.Attach(this);
        Summary.Text = result.Summary + " Nothing was deleted or copied again.";
        Failures.ItemsSource = result.Failures;
        Failures.SelectedIndex = 0;
    }

    public static void Open(Window? owner, VerifyResult result)
    {
        var window = new VerifyWindow(result);
        if (owner is { IsVisible: true }) window.Owner = owner;
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            window.ShowInTaskbar = true;
        }
        window.Show();
    }

    // its window is closing and the report should still be read
    public void Release()
    {
        Owner = null;
        ShowInTaskbar = true;
    }

    private async Task ShowSelectedAsync()
    {
        if (Failures.SelectedItem is not VerifyFailure failure) return;
        try
        {
            var path = await Task.Run(() => Path.Exists(failure.Copy) ? failure.Copy : failure.Source);
            await ShelfWindow.ShowInFolderAsync(path);
        }
        catch (Exception ex) { Summary.Text = ex.Message; }
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => ShowButton.IsEnabled = Failures.SelectedItem is not null;

    private void OnShowClick(object sender, RoutedEventArgs e) => _ = ShowSelectedAsync();

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is VerifyFailure) _ = ShowSelectedAsync();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
