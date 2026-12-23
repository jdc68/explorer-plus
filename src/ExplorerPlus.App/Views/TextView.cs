using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.TextFormatting;
using System.Windows.Threading;
using ExplorerPlus.Core.Viewing;

namespace ExplorerPlus.App.Views;

// Only the rows on screen are read, coloured and laid out. The scroll offset is in rows.
public sealed class TextView : FrameworkElement, IScrollInfo
{
    private const int BlockRows = TextFile.BlockRows;
    private const int LookBack = 32;
    private const int MaxBlocks = 64;

    private static readonly Typeface Face = new("Cascadia Mono, Consolas");

    private sealed record Block(TextRow[] Rows, Token[][] Tokens, long Expected);
    private sealed record Drawn(TextLine Line, TextLine? Number);

    private readonly Dictionary<long, Block> _blocks = [];
    private readonly Dictionary<long, int> _states = [];
    private readonly Dictionary<long, Drawn> _drawn = [];
    private readonly DispatcherTimer _dragScroll;
    private TextFile? _file;
    private Syntax? _syntax;
    private List<TextMatch> _matches = [];
    private TextFormatter? _formatter;
    private double _lineHeight = 16, _baseline = 12, _charWidth = 7, _textWidth, _gutter;
    private double _x, _y;
    private Size _viewport;
    private bool _loading, _toEnd;
    private TextPoint _anchor, _caret;
    private TextPoint? _reveal;
    private bool _dragging;

    public TextView()
    {
        Focusable = true;
        FocusVisualStyle = null;
        ClipToBounds = true;
        Cursor = Cursors.IBeam;
        SetResourceReference(TextElement.ForegroundProperty, "TextFillColorPrimaryBrush");
        _dragScroll = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(40) };
        _dragScroll.Tick += (_, _) => DragScroll();
    }

    public static readonly DependencyProperty ShowNumbersProperty = DependencyProperty.Register(nameof(ShowNumbers), typeof(bool), typeof(TextView),
        new FrameworkPropertyMetadata(false, (d, _) => ((TextView)d).Restyle()));

    public bool ShowNumbers { get => (bool)GetValue(ShowNumbersProperty); set => SetValue(ShowNumbersProperty, value); }

    public TextFile? File
    {
        get => _file;
        set
        {
            if (_file == value) return;
            var same = value is not null && string.Equals(_file?.Path, value.Path, StringComparison.OrdinalIgnoreCase);
            if (_file is not null) _file.Progress -= OnProgress;
            _file = value;
            _syntax = value is null ? null : Syntax.For(value.Path);
            _blocks.Clear();
            _states.Clear();
            ClearDrawn();
            _matches = [];
            _reveal = null;
            _dragging = false;
            _textWidth = 0;
            if (!same) { _x = _y = 0; _toEnd = false; _anchor = _caret = default; }
            if (value is not null) value.Progress += OnProgress;
            Changed();
            SelectionChanged?.Invoke();
        }
    }

    public event Action? SelectionChanged;

    /// <summary>The file has more rows than a moment ago, or is read to the end.</summary>
    public event Action? Grown;

    private void OnProgress() => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
    {
        if (_file is null) return;
        if (_toEnd) _y = double.MaxValue;
        Changed();
        Grown?.Invoke();
    });

    // rows, size or offset changed
    private void Changed()
    {
        Clamp();
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateVisual();
        Pump();
    }

    private void ClearDrawn()
    {
        foreach (var d in _drawn.Values) { d.Line.Dispose(); d.Number?.Dispose(); }
        _drawn.Clear();
    }

    private void Restyle()
    {
        _formatter = null;
        ClearDrawn();
        _textWidth = 0;
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == TextElement.ForegroundProperty || e.Property == TextElement.FontSizeProperty || e.Property == TextOptions.TextFormattingModeProperty) Restyle();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Restyle();
    }

    // ---------- Loading ----------

    private long FirstRow => (long)_y;
    private long LastRow => Math.Min((_file?.Rows ?? 0) - 1, (long)(_y + ViewportHeight));

    private async void Pump()
    {
        if (_loading) return;
        _loading = true;
        try
        {
            while (_file is { } file && NextMissing(file) is { } block)
            {
                var syntax = _syntax;
                int? state = block == 0 ? 0 : _states.TryGetValue(block, out var known) ? known : null;
                var expected = Expected(file, block);
                var (loaded, end) = await Task.Run(() => Load(file, syntax, block, state, expected));
                if (_file != file) continue;
                if (_blocks.Count >= MaxBlocks)
                    foreach (var far in _blocks.Keys.OrderByDescending(b => Math.Abs(b - block)).Take(MaxBlocks / 2).ToList()) _blocks.Remove(far);
                _blocks[block] = loaded;
                if (loaded.Rows.Length == BlockRows) _states[block + 1] = end;
                InvalidateVisual();
            }
        }
        finally { _loading = false; }
    }

    private static long Expected(TextFile file, long block) => Math.Min(BlockRows, file.Rows - block * BlockRows);

    private long? NextMissing(TextFile file)
    {
        if (file.Rows == 0) return null;
        bool Missing(long b) => b >= 0 && Expected(file, b) is > 0 and var n && (!_blocks.TryGetValue(b, out var have) || have.Expected < n);
        long first = FirstRow / BlockRows, last = Math.Max(first, LastRow / BlockRows);
        for (var b = first; b <= last; b++)
            if (Missing(b)) return b;
        return Missing(last + 1) ? last + 1 : Missing(first - 1) ? first - 1 : null;
    }

    private static (Block, int) Load(TextFile file, Syntax? syntax, long block, int? state, long expected)
    {
        var rows = file.ReadBlock(block);
        var tokens = new Token[rows.Length][];
        if (syntax is null)
        {
            Array.Fill(tokens, []);
            return (new Block(rows, tokens, expected), 0);
        }
        var list = new List<Token>();
        var now = state ?? 0;
        if (state is null)
        {
            // a comment or string may have begun above: read some way back
            for (var b = Math.Max(0, block - LookBack); b < block; b++)
                foreach (var row in file.ReadBlock(b)) now = syntax.Read(row, now, list);
        }
        for (var i = 0; i < rows.Length; i++)
        {
            now = syntax.Read(rows[i], now, list);
            tokens[i] = [.. list];
        }
        return (new Block(rows, tokens, expected), now);
    }

    private TextRow? RowAt(long row) =>
        row >= 0 && _blocks.TryGetValue(row / BlockRows, out var block) && row % BlockRows < block.Rows.Length ? block.Rows[row % BlockRows] : null;

    // ---------- Drawing ----------

    private void EnsureFormatter()
    {
        if (_formatter is not null) return;
        _formatter = TextFormatter.Create(TextOptions.GetTextFormattingMode(this));
        _palette = Palette.For(Foreground);
        _pixels = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        using var probe = Format("0", [], TokenKind.Text);
        (_lineHeight, _baseline, _charWidth) = (Math.Ceiling(probe.Height + 1), Math.Round(probe.Baseline), probe.WidthIncludingTrailingWhitespace);
    }

    private Brush Foreground => (Brush)GetValue(TextElement.ForegroundProperty);
    private double FontSize => (double)GetValue(TextElement.FontSizeProperty);
    private Palette _palette = Palette.For(Brushes.Black);
    private double _pixels = 1;

    private TextLine Format(string text, Token[] tokens, TokenKind fill) =>
        _formatter!.FormatLine(new Source(text, tokens, fill, this), 0, 0, new Paragraph(new Run(FontSize, _palette[TokenKind.Text], _pixels), _charWidth * 4), null);

    private Drawn? DrawnRow(long row)
    {
        if (_drawn.TryGetValue(row, out var drawn)) return drawn;
        if (RowAt(row) is not { } text) return null;
        EnsureFormatter();
        var tokens = _blocks[row / BlockRows].Tokens[row % BlockRows];
        var number = ShowNumbers && !text.IsContinued ? Format(text.Line.ToString(CultureInfo.InvariantCulture), [], TokenKind.Comment) : null;
        drawn = new Drawn(Format(Printable(text.Text), tokens, TokenKind.Text), number);
        _drawn[row] = drawn;
        if (drawn.Line.WidthIncludingTrailingWhitespace > _textWidth)
        {
            _textWidth = drawn.Line.WidthIncludingTrailingWhitespace;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ScrollOwner?.InvalidateScrollInfo());
        }
        return drawn;
    }

    // the same length, so columns stay right; the formatter would end the line at some of these
    private static string Printable(string s)
    {
        static bool Bad(char c) => c < ' ' && c != '\t' || c is '\x7f' or '\x85' or '\u2028' or '\u2029';
        if (!s.Any(Bad)) return s;
        var text = new StringBuilder(s);
        for (var i = 0; i < text.Length; i++)
            if (Bad(text[i])) text[i] = text[i] == '\r' ? ' ' : '·';
        return text.ToString();
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        if (_file is null) return;
        EnsureFormatter();
        MeasureGutter();
        long first = FirstRow, last = LastRow;
        foreach (var row in _drawn.Keys.Where(r => r < first || r > last).ToList())
        {
            _drawn.Remove(row, out var gone);
            gone!.Line.Dispose();
            gone.Number?.Dispose();
        }
        Reveal();

        var (from, to) = Selection;
        var match = FirstMatch(first - 1);
        dc.PushClip(new RectangleGeometry(new Rect(_gutter, 0, Math.Max(0, ActualWidth - _gutter), ActualHeight)));
        for (var row = first; row <= last; row++)
        {
            if (DrawnRow(row) is not { } drawn || RowAt(row) is not { } text) continue;
            var y = Top(row);
            while (match < _matches.Count && EndOf(_matches[match]).Row < row) match++;
            for (var m = match; m < _matches.Count && _matches[m].Row <= row; m++)
                Mark(dc, drawn.Line, text, row, y, new TextPoint(_matches[m].Row, _matches[m].Column), EndOf(_matches[m]), _palette.Match);
            if (from.CompareTo(to) < 0) Mark(dc, drawn.Line, text, row, y, from, to, _palette.Selection);
            drawn.Line.Draw(dc, new Point(_gutter - _x, y + _baseline - drawn.Line.Baseline), InvertAxes.None);
        }
        dc.Pop();
        for (var row = first; row <= last; row++)
            if (_drawn.TryGetValue(row, out var drawn) && drawn.Number is { } number)
                number.Draw(dc, new Point(_gutter - 14 - number.Width, Top(row) + _baseline - number.Baseline), InvertAxes.None);
    }

    private double Top(long row) => Math.Round((row - _y) * _lineHeight);

    private void MeasureGutter()
    {
        var digits = Math.Max(3, (_file?.Lines ?? 0).ToString(CultureInfo.InvariantCulture).Length);
        _gutter = ShowNumbers ? digits * _charWidth + 26 : 0;
    }

    private void Mark(DrawingContext dc, TextLine line, TextRow text, long row, double y, TextPoint from, TextPoint to, Brush brush)
    {
        if (row < from.Row || row > to.Row) return;
        var start = row == from.Row ? Math.Min(from.Column, text.Text.Length) : 0;
        var end = row == to.Row ? Math.Min(to.Column, text.Text.Length) : text.Text.Length;
        if (end > start)
            foreach (var bounds in line.GetTextBounds(start, end - start))
                dc.DrawRectangle(brush, null, new Rect(_gutter - _x + bounds.Rectangle.X, y, bounds.Rectangle.Width, _lineHeight));
        if (row < to.Row && !text.IsOpen)
            dc.DrawRectangle(brush, null, new Rect(_gutter - _x + line.WidthIncludingTrailingWhitespace, y, _charWidth, _lineHeight));
    }

    // ---------- Matches ----------

    public void SetMatches(List<TextMatch> matches)
    {
        _matches = matches;
        InvalidateVisual();
    }

    // a long line's match can run into its next part; short parts can't hold more than one row of it
    private TextPoint EndOf(TextMatch m)
    {
        if (RowAt(m.Row) is not { IsOpen: true } row || m.Column + m.Length <= row.Text.Length) return new(m.Row, m.Column + m.Length);
        return new(m.Row + 1, m.Column + m.Length - row.Text.Length);
    }

    private int FirstMatch(long row)
    {
        int low = 0, high = _matches.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (_matches[middle].Row < row) low = middle + 1; else high = middle;
        }
        return low;
    }

    public void Show(TextMatch match)
    {
        _anchor = new(match.Row, match.Column);
        _caret = new(match.Row, match.Column + match.Length);
        _toEnd = false;
        if (match.Row < _y || match.Row + 1 > _y + ViewportHeight) _y = match.Row - ViewportHeight / 2;
        _reveal = _anchor;
        Changed();
        SelectionChanged?.Invoke();
    }

    // sideways, once the row is there
    private void Reveal()
    {
        if (_reveal is not { } point || DrawnRow(point.Row) is not { } drawn || RowAt(point.Row) is not { } text) return;
        _reveal = null;
        // the match's end was set before its row was read
        if (_caret.Row == point.Row && _caret.Column > text.Text.Length && text.IsOpen) _caret = new(point.Row + 1, _caret.Column - text.Text.Length);
        double left = Distance(drawn.Line, text, point.Column), right = left + 12 * _charWidth;
        if (left >= _x && right <= _x + ViewportWidth) return;
        _x = right <= ViewportWidth ? 0 : left - ViewportWidth / 3;
        Clamp();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ScrollOwner?.InvalidateScrollInfo());
    }

    private static double Distance(TextLine line, TextRow text, int column) =>
        line.GetDistanceFromCharacterHit(new CharacterHit(Math.Min(column, text.Text.Length), 0));

    // ---------- Selection ----------

    public (TextPoint From, TextPoint To) Selection => _anchor.CompareTo(_caret) <= 0 ? (_anchor, _caret) : (_caret, _anchor);
    public bool HasSelection => _anchor != _caret;
    public TextPoint TopLeft => new((long)Math.Ceiling(_y), 0);

    public void SelectAll()
    {
        if (_file is not { Rows: > 0 } file) return;
        _anchor = default;
        _caret = new(file.Rows - 1, int.MaxValue);
        InvalidateVisual();
        SelectionChanged?.Invoke();
    }

    private void Select(TextPoint anchor, TextPoint caret)
    {
        if (_anchor == anchor && _caret == caret) return;
        (_anchor, _caret) = (anchor, caret);
        InvalidateVisual();
        SelectionChanged?.Invoke();
    }

    private TextPoint PointAt(Point p)
    {
        var rows = _file?.Rows ?? 0;
        if (rows == 0) return default;
        var row = (long)Math.Floor(_y + p.Y / _lineHeight);
        if (row < 0) return default;
        if (row >= rows) return new(rows - 1, RowAt(rows - 1)?.Text.Length ?? 0);
        if (DrawnRow(row) is not { } drawn || RowAt(row) is not { } text) return new(row, 0);
        var hit = drawn.Line.GetCharacterHitFromDistance(Math.Max(0, p.X - _gutter + _x));
        return new(row, Math.Clamp(hit.FirstCharacterIndex + hit.TrailingLength, 0, text.Text.Length));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        e.Handled = true;
        var at = PointAt(e.GetPosition(this));
        var text = RowAt(at.Row)?.Text ?? "";
        if (e.ClickCount == 2)
        {
            int from = Math.Min(at.Column, text.Length), to = from;
            while (from > 0 && IsWord(text[from - 1])) from--;
            while (to < text.Length && IsWord(text[to])) to++;
            Select(new(at.Row, from), new(at.Row, to));
            return;
        }
        if (e.ClickCount > 2)
        {
            Select(new(at.Row, 0), new(at.Row, text.Length));
            return;
        }
        Select((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? _anchor : at, at);
        _dragging = CaptureMouse();
    }

    private static bool IsWord(char c) => char.IsLetterOrDigit(c) || c == '_';

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_dragging) { Cursor = e.GetPosition(this).X < _gutter ? Cursors.Arrow : Cursors.IBeam; return; }
        var p = e.GetPosition(this);
        Select(_anchor, PointAt(p));
        _dragScroll.IsEnabled = !new Rect(_gutter, 0, Math.Max(0, ActualWidth - _gutter), ActualHeight).Contains(p);
    }

    private void DragScroll()
    {
        if (!_dragging) { _dragScroll.Stop(); return; }
        var p = Mouse.GetPosition(this);
        if (p.Y < 0) SetVerticalOffset(_y + p.Y / _lineHeight / 2);
        else if (p.Y > ActualHeight) SetVerticalOffset(_y + (p.Y - ActualHeight) / _lineHeight / 2);
        if (p.X < _gutter) SetHorizontalOffset(_x + (p.X - _gutter) / 2);
        else if (p.X > ActualWidth) SetHorizontalOffset(_x + (p.X - ActualWidth) / 2);
        Select(_anchor, PointAt(p));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _dragging = false;
        _dragScroll.Stop();
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        Focus();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var control = Keyboard.Modifiers == ModifierKeys.Control;
        if (!control && Keyboard.Modifiers != ModifierKeys.None) return;
        e.Handled = true;
        switch (e.Key)
        {
            case Key.Up: LineUp(); break;
            case Key.Down: LineDown(); break;
            case Key.Left: LineLeft(); break;
            case Key.Right: LineRight(); break;
            case Key.PageUp: PageUp(); break;
            case Key.PageDown: PageDown(); break;
            case Key.Home when control: SetVerticalOffset(0); SetHorizontalOffset(0); break;
            case Key.Home: SetHorizontalOffset(0); break;
            case Key.End when control: SetVerticalOffset(double.MaxValue); _toEnd = _file is { IsComplete: false }; break;
            case Key.End: SetHorizontalOffset(double.MaxValue); break;
            case Key.A when control: SelectAll(); break;
            default: e.Handled = false; break;
        }
    }

    // ---------- IScrollInfo ----------

    public ScrollViewer? ScrollOwner { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public double ExtentHeight => _file?.Rows ?? 0;
    public double ExtentWidth => _textWidth + 2 * _charWidth;
    public double ViewportHeight => _viewport.Height / _lineHeight;
    public double ViewportWidth => Math.Max(0, _viewport.Width - _gutter);
    public double VerticalOffset => _y;
    public double HorizontalOffset => _x;

    protected override Size MeasureOverride(Size available)
    {
        EnsureFormatter();
        MeasureGutter();
        return new Size(double.IsInfinity(available.Width) ? 0 : available.Width, double.IsInfinity(available.Height) ? 0 : available.Height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        if (_viewport != size)
        {
            // the sideways scroll bar coming up doesn't hide the last row
            var atEnd = _y > 0 && _y >= MaxY;
            _viewport = size;
            if (atEnd) _y = MaxY;
            Changed();
        }
        return size;
    }

    private double MaxY => Math.Max(0, ExtentHeight - Math.Floor(ViewportHeight));

    private void Clamp()
    {
        _y = Math.Clamp(_y, 0, MaxY);
        _x = Math.Clamp(_x, 0, Math.Max(0, ExtentWidth - ViewportWidth));
    }

    public void SetVerticalOffset(double offset)
    {
        if (double.IsNaN(offset)) return;
        _toEnd = false;
        _y = offset;
        Changed();
    }

    public void SetHorizontalOffset(double offset)
    {
        if (double.IsNaN(offset)) return;
        _x = offset;
        Changed();
    }

    public void LineUp() => SetVerticalOffset(_y - 1);
    public void LineDown() => SetVerticalOffset(_y + 1);
    public void LineLeft() => SetHorizontalOffset(_x - 4 * _charWidth);
    public void LineRight() => SetHorizontalOffset(_x + 4 * _charWidth);
    public void PageUp() => SetVerticalOffset(_y - Math.Max(1, ViewportHeight - 1));
    public void PageDown() => SetVerticalOffset(_y + Math.Max(1, ViewportHeight - 1));
    public void PageLeft() => SetHorizontalOffset(_x - ViewportWidth);
    public void PageRight() => SetHorizontalOffset(_x + ViewportWidth);
    public void MouseWheelLeft() => SetHorizontalOffset(_x - 12 * _charWidth);
    public void MouseWheelRight() => SetHorizontalOffset(_x + 12 * _charWidth);
    public void MouseWheelUp() => Wheel(-1);
    public void MouseWheelDown() => Wheel(1);
    public Rect MakeVisible(Visual visual, Rect rectangle) => rectangle;

    // Shift + wheel goes sideways
    private void Wheel(int direction)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) SetHorizontalOffset(_x + direction * 12 * _charWidth);
        else SetVerticalOffset(_y + direction * Math.Max(1, SystemParameters.WheelScrollLines));
    }

    // ---------- Accessibility ----------

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(TextView owner) : FrameworkElementAutomationPeer(owner), IValueProvider
    {
        private TextView View => (TextView)Owner;

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Document;
        protected override string GetClassNameCore() => nameof(TextView);
        protected override string GetNameCore() => View._file is { } file ? $"Text of {System.IO.Path.GetFileName(file.Path)}" : "Text";
        protected override bool IsKeyboardFocusableCore() => true;
        public override object GetPattern(PatternInterface pattern) => pattern == PatternInterface.Value ? this : base.GetPattern(pattern);

        public bool IsReadOnly => true;
        public string Value
        {
            get
            {
                var text = new StringBuilder();
                for (var row = View.FirstRow; row <= View.LastRow; row++)
                    if (View.RowAt(row) is { } r) text.Append(r.Text).Append(r.IsOpen ? "" : "\n");
                return text.ToString();
            }
        }
        public void SetValue(string value) => throw new InvalidOperationException();
    }

    // ---------- Text formatting ----------

    private sealed class Palette
    {
        private static Palette? _light, _dark;
        private readonly Brush[] _brushes = new Brush[Enum.GetValues<TokenKind>().Length];

        public Brush this[TokenKind kind] => _brushes[(int)kind];
        public required Brush Selection { get; init; }
        public required Brush Match { get; init; }

        public static Palette For(Brush text)
        {
            if (SystemParameters.HighContrast) return Make(text, null);
            var c = (text as SolidColorBrush)?.Color ?? Colors.Black;
            var dark = c.R + c.G + c.B > 380;
            ref var cached = ref dark ? ref _dark : ref _light;
            if (cached is not null && cached[TokenKind.Text] == text && ((SolidColorBrush)cached.Selection).Color == SystemColors.AccentColor) return cached;
            return cached = Make(text, dark
                ? ["#569CD6", "#4EC9B0", "#CE9178", "#7F9F6F", "#B5CEA8", "#9CDCFE", "#C8A0DC", "#6CB6FF", "#F48771", "#E2C08D", "#89D185", "#F48771"]
                : ["#0000D0", "#1C6E85", "#A31515", "#4A7A2C", "#098658", "#0451A5", "#7A3E9D", "#0451A5", "#C4281C", "#8F5F00", "#22863A", "#B31D28"]);
        }

        private static Palette Make(Brush text, string[]? colors)
        {
            var palette = new Palette { Selection = Tint(0.45), Match = Tint(0.22) };
            palette._brushes[0] = text;
            for (var i = 1; i < palette._brushes.Length; i++) palette._brushes[i] = colors is null ? text : Services.AccentColors.SwatchBrush(colors[i - 1]);
            return palette;
        }

        private static Brush Tint(double opacity)
        {
            var brush = new SolidColorBrush(SystemColors.AccentColor) { Opacity = opacity };
            brush.Freeze();
            return brush;
        }
    }

    private sealed class Source(string text, Token[] tokens, TokenKind fill, TextView view) : TextSource
    {
        private int _next;

        public override TextRun GetTextRun(int index)
        {
            if (index >= text.Length) return new TextEndOfParagraph(1);
            // asked in order, except for the odd step back
            if (_next > 0 && tokens[_next - 1].Start + tokens[_next - 1].Length > index) _next = 0;
            while (_next < tokens.Length && tokens[_next].Start + tokens[_next].Length <= index) _next++;
            var (kind, end) = _next == tokens.Length ? (fill, text.Length)
                : tokens[_next].Start > index ? (fill, tokens[_next].Start)
                : (tokens[_next].Kind, tokens[_next].Start + tokens[_next].Length);
            return new TextCharacters(text, index, Math.Min(end, text.Length) - index, new Run(view.FontSize, view._palette[kind], view._pixels));
        }

        public override TextSpan<CultureSpecificCharacterBufferRange> GetPrecedingText(int index) =>
            new(0, new CultureSpecificCharacterBufferRange(CultureInfo.InvariantCulture, CharacterBufferRange.Empty));

        public override int GetTextEffectCharacterIndexFromTextSourceCharacterIndex(int index) => index;
    }

    private sealed class Run : TextRunProperties
    {
        private readonly double _size;
        private readonly Brush _brush;

        public Run(double size, Brush brush, double pixels) { (_size, _brush) = (size, brush); PixelsPerDip = pixels; }

        public override Typeface Typeface => Face;
        public override double FontRenderingEmSize => _size;
        public override double FontHintingEmSize => _size;
        public override Brush ForegroundBrush => _brush;
        public override Brush? BackgroundBrush => null;
        public override TextDecorationCollection? TextDecorations => null;
        public override TextEffectCollection? TextEffects => null;
        public override CultureInfo CultureInfo => CultureInfo.InvariantCulture;
    }

    private sealed class Paragraph(Run run, double tab) : TextParagraphProperties
    {
        public override FlowDirection FlowDirection => FlowDirection.LeftToRight;
        public override TextAlignment TextAlignment => TextAlignment.Left;
        public override double LineHeight => 0;
        public override bool FirstLineInParagraph => false;
        public override TextRunProperties DefaultTextRunProperties => run;
        public override TextWrapping TextWrapping => TextWrapping.NoWrap;
        public override TextMarkerProperties? TextMarkerProperties => null;
        public override double Indent => 0;
        public override double DefaultIncrementalTab => tab;
    }
}
