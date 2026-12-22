using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.App.Views;

public sealed class NameBlock : TextBlock
{
    public static readonly DependencyProperty FileNameProperty = DependencyProperty.Register(nameof(FileName), typeof(string), typeof(NameBlock),
        new PropertyMetadata("", (d, _) => ((NameBlock)d).Show()));

    // set on the list, so rows without a match cost nothing more
    public static readonly DependencyProperty HighlightProperty = DependencyProperty.RegisterAttached("Highlight", typeof(NameHighlight), typeof(NameBlock),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits, (d, _) => (d as NameBlock)?.Show()));

    private bool _marked;

    public string FileName
    {
        get => (string)GetValue(FileNameProperty);
        set => SetValue(FileNameProperty, value);
    }

    public static NameHighlight? GetHighlight(DependencyObject o) => (NameHighlight?)o.GetValue(HighlightProperty);

    public static void SetHighlight(DependencyObject o, NameHighlight? value) => o.SetValue(HighlightProperty, value);

    private void Show()
    {
        var name = FileName ?? "";
        var marks = GetHighlight(this)?.In(name) ?? [];
        if (marks.Count == 0)
        {
            // Text already equals the marked name, so setting it alone would change nothing
            if (_marked) Inlines.Clear();
            _marked = false;
            Text = name;
            return;
        }
        _marked = true;
        Inlines.Clear();
        var at = 0;
        foreach (var (start, length) in marks)
        {
            if (start > at) Inlines.Add(new Run(name[at..start]));
            var run = new Run(name.Substring(start, length)) { FontWeight = FontWeights.SemiBold };
            run.SetResourceReference(TextElement.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
            Inlines.Add(run);
            at = start + length;
        }
        if (at < name.Length) Inlines.Add(new Run(name[at..]));
    }
}
