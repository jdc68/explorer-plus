using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ExplorerPlus.App.ViewModels;
using ExplorerPlus.Core.Viewing;

namespace ExplorerPlus.App.Views;

public partial class TextViewer : UserControl
{
    private const int MatchLimit = 100_000;
    private const int CopyLimit = 50_000_000;

    private readonly DispatcherTimer _typing;
    private CancellationTokenSource? _search;
    private List<TextMatch> _matches = [];
    private bool _searching;
    private double _searched;
    private int _current = -1;
    private TextPoint _origin;
    private string? _notice;

    public TextViewer()
    {
        InitializeComponent();
        _typing = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _typing.Tick += (_, _) => StartSearch();
        Text.Grown += UpdateInfo;
        Text.SelectionChanged += () => { if (_notice is not null) { _notice = null; UpdateInfo(); } };
        Unloaded += (_, _) => StopSearch();
    }

    public static readonly DependencyProperty FileProperty = DependencyProperty.Register(nameof(File), typeof(TextFile), typeof(TextViewer),
        new PropertyMetadata(null, (d, e) => ((TextViewer)d).OnFileChanged((TextFile?)e.OldValue, (TextFile?)e.NewValue)));

    public TextFile? File { get => (TextFile?)GetValue(FileProperty); set => SetValue(FileProperty, value); }

    public bool ShowNumbers { get => Text.ShowNumbers; set => Text.ShowNumbers = value; }

    private void OnFileChanged(TextFile? old, TextFile? file)
    {
        StopSearch();
        Text.File = file;
        _notice = null;
        UpdateInfo();
        if (FindBar.Visibility != Visibility.Visible) return;
        if (file is not null && string.Equals(old?.Path, file.Path, StringComparison.OrdinalIgnoreCase)) StartSearch();
        else CloseFind(focus: false);
    }

    private void UpdateInfo()
    {
        if (File is not { } file) { Info.Text = ""; return; }
        var parts = new List<string>();
        if (_notice is not null) parts.Add(_notice);
        parts.Add($"{file.Lines:N0} line{(file.Lines == 1 ? "" : "s")}");
        if (file.Length > 0) parts.Add(file.EncodingName);
        if (!file.IsComplete) parts.Add($"reading… {file.Share:P0}");
        else if (file.IsCut) parts.Add($"only the first {ItemViewModel.FormatSizeShort(file.End)} (the file isn't on this PC)");
        Info.Text = string.Join("  ·  ", parts);
    }

    // ---------- Keys ----------

    /// <summary>Called by the window before its own shortcuts.</summary>
    public bool TryKey(KeyEventArgs e)
    {
        if (!IsVisible || File is null) return false;
        var mods = Keyboard.Modifiers;
        var finding = FindBar.Visibility == Visibility.Visible;
        switch (e.Key)
        {
            case Key.F when mods == ModifierKeys.Control: OpenFind(); break;
            case Key.F3 when mods is ModifierKeys.None or ModifierKeys.Shift:
                if (finding) Step(mods == ModifierKeys.Shift ? -1 : 1);
                else OpenFind();
                break;
            case Key.Enter when finding && FindBox.IsKeyboardFocused && mods is ModifierKeys.None or ModifierKeys.Shift:
                Step(mods == ModifierKeys.Shift ? -1 : 1);
                break;
            case Key.Escape when finding && IsKeyboardFocusWithin: CloseFind(focus: true); break;
            case Key.C or Key.Insert when mods == ModifierKeys.Control && Text.IsKeyboardFocused: Copy(); break;
            default: return false;
        }
        e.Handled = true;
        return true;
    }

    // ---------- Find ----------

    public void OpenFind()
    {
        if (File is null) return;
        FindBar.Visibility = Visibility.Visible;
        _origin = Text.HasSelection ? Text.Selection.From : Text.TopLeft;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { FindBox.Focus(); FindBox.SelectAll(); });
        if (FindBox.Text.Length > 0 && _matches.Count == 0) StartSearch();
    }

    private void CloseFind(bool focus)
    {
        FindBar.Visibility = Visibility.Collapsed;
        StopSearch();
        if (focus) Text.Focus();
    }

    private void StopSearch()
    {
        _typing.Stop();
        _search?.Cancel();
        _search = null;
        _searching = false;
        _matches = [];
        _current = -1;
        Text.SetMatches(_matches);
        FindCount.Text = "";
    }

    private void OnFindTextChanged(object sender, TextChangedEventArgs e)
    {
        _typing.Stop();
        _typing.Start();
    }

    private async void StartSearch()
    {
        if (_current >= 0) _origin = Text.Selection.From;
        StopSearch();
        var needle = FindBox.Text;
        if (File is not { } file || needle.Length == 0) return;
        var stop = _search = new CancellationTokenSource();
        var matchCase = CaseButton.IsChecked == true;
        _searching = true;
        _searched = 0;
        UpdateCount();
        try
        {
            await Task.Run(() => file.Find(needle, matchCase, MatchLimit, (found, share) =>
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () => { if (_search == stop) Take(found, share); }), stop.Token));
            // after the last batch
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException) { }
        if (_search != stop) return;
        _searching = false;
        if (_current < 0 && _matches.Count > 0) Go(0);
        UpdateCount();
    }

    private void Take(List<TextMatch> found, double share)
    {
        _searched = share;
        _matches.AddRange(found);
        if (found.Count > 0) Text.SetMatches(_matches);
        if (_current < 0 && found.Count > 0)
        {
            var next = After(_origin);
            if (next < _matches.Count) Go(next);
        }
        UpdateCount();
    }

    private int After(TextPoint point)
    {
        int low = 0, high = _matches.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (new TextPoint(_matches[middle].Row, _matches[middle].Column).CompareTo(point) < 0) low = middle + 1; else high = middle;
        }
        return low;
    }

    private void Go(int index)
    {
        _current = index;
        Text.Show(_matches[index]);
        UpdateCount();
    }

    private void Step(int direction)
    {
        if (_typing.IsEnabled) { StartSearch(); return; }
        if (_matches.Count == 0) return;
        Go(((_current < 0 ? 0 : _current + direction) + _matches.Count) % _matches.Count);
    }

    private void UpdateCount()
    {
        var total = _matches.Count >= MatchLimit ? $"{MatchLimit:N0}+" : $"{_matches.Count:N0}";
        FindCount.Text = _matches.Count > 0 ? (_current >= 0 ? $"{_current + 1:N0} of {total}" : total) + (_searching ? "…" : "")
            : _searching ? $"Searching… {_searched:P0}" : "No matches";
    }

    private void OnFindNext(object sender, RoutedEventArgs e) => Step(1);
    private void OnFindPrevious(object sender, RoutedEventArgs e) => Step(-1);
    private void OnFindClose(object sender, RoutedEventArgs e) => CloseFind(focus: true);
    private void OnFindClick(object sender, RoutedEventArgs e) => OpenFind();
    private void OnCaseClick(object sender, RoutedEventArgs e) => StartSearch();

    // ---------- Copy ----------

    private void OnMenuOpened(object sender, RoutedEventArgs e) => CopyItem.IsEnabled = Text.HasSelection;
    private void OnCopyClick(object sender, RoutedEventArgs e) => Copy();
    private void OnSelectAllClick(object sender, RoutedEventArgs e) => Text.SelectAll();

    private async void Copy()
    {
        if (File is not { } file || !Text.HasSelection) return;
        var (from, to) = Text.Selection;
        var text = await Task.Run(() => file.GetText(from, to, CopyLimit));
        if (text is null) _notice = $"Too much to copy (more than {CopyLimit:N0} characters)";
        else if (text.Length > 0)
        {
            try { Clipboard.SetText(text); _notice = "Copied"; }
            catch (ExternalException) { _notice = "The clipboard is in use by another app"; }
        }
        UpdateInfo();
    }
}
