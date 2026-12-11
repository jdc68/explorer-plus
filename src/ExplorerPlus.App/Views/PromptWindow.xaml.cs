using System.Windows;
using System.Windows.Controls;
using ExplorerPlus.App.Services;

namespace ExplorerPlus.App.Views;

public partial class PromptWindow : Window
{
    private PromptWindow(string title, string message, string? text, string ok)
    {
        InitializeComponent();
        UiScale.Attach(this);
        Title = title + " - Explorer+";
        Heading.Text = title;
        Message.Text = message;
        OkButton.Content = ok;
        if (text is null)
        {
            Input.Visibility = Visibility.Collapsed;
            Loaded += (_, _) => OkButton.Focus();
            return;
        }
        Input.Text = text;
        Loaded += (_, _) =>
        {
            Input.Focus();
            Input.SelectAll();
        };
    }

    // the trimmed text, or null when cancelled or left empty
    public static string? Ask(Window owner, string title, string message, string text = "", string ok = "OK")
    {
        var window = new PromptWindow(title, message, text, ok) { Owner = owner };
        return window.ShowDialog() == true ? window.Input.Text.Trim() : null;
    }

    // no text box; live can change the message
    public static bool Confirm(Window owner, string title, string message, string ok, Action<Action<string>>? live = null)
    {
        var window = new PromptWindow(title, message, null, ok) { Owner = owner };
        live?.Invoke(text => window.Message.Text = text);
        return window.ShowDialog() == true;
    }

    private void OnInputChanged(object sender, TextChangedEventArgs e) => OkButton.IsEnabled = Input.Text.Trim().Length > 0;

    private void OnOkClick(object sender, RoutedEventArgs e) => DialogResult = true;
}
