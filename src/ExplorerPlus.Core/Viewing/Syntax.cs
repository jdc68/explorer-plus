using System.Buffers;

namespace ExplorerPlus.Core.Viewing;

public enum TokenKind : byte { Text, Keyword, Type, String, Comment, Number, Name, Attribute, Heading, Error, Warning, Added, Removed }

public readonly record struct Token(int Start, int Length, TokenKind Kind);

// Colours one row at a time. The state carries comments, strings and long lines over to the next row.
public abstract partial class Syntax
{
    private const int MidLine = 1 << 30;

    public int Read(TextRow row, int state, List<Token> tokens)
    {
        tokens.Clear();
        state = Read(row.Text, state & ~MidLine, (state & MidLine) == 0, row.IsOpen, tokens);
        return row.IsOpen ? state | MidLine : state;
    }

    protected abstract int Read(string s, int state, bool starts, bool open, List<Token> tokens);

    protected static void Add(List<Token> tokens, int start, int end, TokenKind kind)
    {
        if (end > start) tokens.Add(new Token(start, end - start, kind));
    }

    protected static int SkipSpace(string s, int i)
    {
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        return i;
    }

    protected static bool At(string s, int i, string part, StringComparison comparison = StringComparison.Ordinal) =>
        string.Compare(s, i, part, 0, part.Length, comparison) == 0;

    protected static bool IsWord(char c) => char.IsLetterOrDigit(c) || c == '_';

    protected sealed record Quote(string Open, string Close, bool ManyLines = false, char Escape = '\\');

    protected sealed class Code : Syntax
    {
        public string[] LineComments { get; init; } = [];
        public string? BlockOpen { get; init; }
        public string BlockClose { get; init; } = "";
        public Quote[] Quotes { get; init; } = [new("\"", "\""), new("'", "'")];
        public HashSet<string> Keywords { get; init; } = [];
        public HashSet<string> Types { get; init; } = [];
        public string WordChars { get; init; } = "";
        /// <summary>A "#" is a comment only after a space, as in a shell's $#.</summary>
        public bool CommentNeedsSpace { get; init; }
        /// <summary>Comments that count only at the start of a line.</summary>
        public string[] StartComments { get; init; } = [];
        public bool Directives { get; init; }
        public bool NamesBeforeColon { get; init; }
        /// <summary>'x' is a character and 'x alone isn't a string (Rust).</summary>
        public bool Lifetimes { get; init; }

        private const int InBlock = 1, InLine = 2, InQuote = 3;

        protected override int Read(string s, int mode, bool starts, bool open, List<Token> tokens)
        {
            var words = Keywords.GetAlternateLookup<ReadOnlySpan<char>>();
            var types = Types.GetAlternateLookup<ReadOnlySpan<char>>();
            int i = 0, from = 0, first = starts ? SkipSpace(s, 0) : -1;
            if (first >= 0)
                foreach (var c in StartComments)
                    if (At(s, first, c, StringComparison.OrdinalIgnoreCase)) { Add(tokens, first, s.Length, TokenKind.Comment); return open ? InLine : 0; }

            while (i < s.Length || mode != 0)
            {
                if (mode == InLine)
                {
                    Add(tokens, from, s.Length, TokenKind.Comment);
                    return open ? InLine : 0;
                }
                if (mode == InBlock)
                {
                    var end = s.IndexOf(BlockClose, i, StringComparison.Ordinal);
                    if (end < 0) { Add(tokens, from, s.Length, TokenKind.Comment); return InBlock; }
                    i = end + BlockClose.Length;
                    Add(tokens, from, i, TokenKind.Comment);
                    mode = 0;
                    continue;
                }
                if (mode >= InQuote)
                {
                    var quote = Quotes[mode - InQuote];
                    var end = EndOf(s, i, quote);
                    if (end < 0)
                    {
                        Add(tokens, from, s.Length, TokenKind.String);
                        return open || quote.ManyLines || quote.Escape != 0 && s.Length > 0 && s[^1] == quote.Escape ? mode : 0;
                    }
                    i = end;
                    var next = SkipSpace(s, i);
                    Add(tokens, from, i, NamesBeforeColon && next < s.Length && s[next] == ':' ? TokenKind.Name : TokenKind.String);
                    mode = 0;
                    continue;
                }

                var ch = s[i];
                if (char.IsWhiteSpace(ch)) { i++; continue; }
                if (StartsComment(s, i)) { (from, mode) = (i, InLine); continue; }
                if (BlockOpen is { } b && At(s, i, b)) { (from, mode) = (i, InBlock); i += b.Length; continue; }
                if (QuoteAt(s, i) is var q and >= 0) { (from, mode) = (i, InQuote + q); i += Quotes[q].Open.Length; continue; }

                if (Directives && ch == '#' && i == first)
                {
                    from = i;
                    i = SkipSpace(s, i + 1);
                    while (i < s.Length && IsWord(s[i])) i++;
                    Add(tokens, from, i, TokenKind.Attribute);
                    continue;
                }
                if (char.IsAsciiDigit(ch))
                {
                    from = i;
                    while (i < s.Length && (IsWord(s[i]) || s[i] == '.' && i + 1 < s.Length && char.IsAsciiDigit(s[i + 1]))) i++;
                    Add(tokens, from, i, TokenKind.Number);
                    continue;
                }
                if (IsWord(ch) || ch is '$' or '@' || WordChars.Contains(ch))
                {
                    from = i++;
                    while (i < s.Length && (IsWord(s[i]) || WordChars.Contains(s[i]))) i++;
                    var word = s.AsSpan(from, i - from);
                    if (words.Contains(word)) Add(tokens, from, i, TokenKind.Keyword);
                    else if (types.Contains(word)) Add(tokens, from, i, TokenKind.Type);
                    else if (ch == '$' && word.Length > 1) Add(tokens, from, i, TokenKind.Name);
                    else if (ch == '@' && word.Length > 1) Add(tokens, from, i, TokenKind.Attribute);
                    else if (NamesBeforeColon && SkipSpace(s, i) is var next && next < s.Length && s[next] == ':') Add(tokens, from, i, TokenKind.Name);
                    continue;
                }
                i++;
            }
            return 0;
        }

        private bool StartsComment(string s, int i)
        {
            if (CommentNeedsSpace && i > 0 && !char.IsWhiteSpace(s[i - 1]) && s[i - 1] != ';') return false;
            foreach (var c in LineComments)
                if (At(s, i, c)) return true;
            return false;
        }

        private int QuoteAt(string s, int i)
        {
            for (var q = 0; q < Quotes.Length; q++)
            {
                if (!At(s, i, Quotes[q].Open)) continue;
                if (Lifetimes && s[i] == '\'' && !(i + 2 < s.Length && (s[i + 1] == '\\' || s[i + 2] == '\''))) return -1;
                return q;
            }
            return -1;
        }

        private static int EndOf(string s, int i, Quote quote)
        {
            for (; i < s.Length; i++)
            {
                if (quote.Escape != 0 && s[i] == quote.Escape) i++;
                else if (At(s, i, quote.Close)) return i + quote.Close.Length;
            }
            return -1;
        }
    }

    // INI, TOML, YAML, .properties, .env, .reg
    protected sealed class KeyValue(char[] separators, string comments) : Syntax
    {
        protected override int Read(string s, int state, bool starts, bool open, List<Token> tokens)
        {
            if (state != 0) { Add(tokens, 0, s.Length, (TokenKind)state); return open ? state : 0; }
            var i = 0;
            if (starts)
            {
                i = SkipSpace(s, 0);
                if (i == s.Length) return 0;
                if (comments.Contains(s[i])) { Add(tokens, i, s.Length, TokenKind.Comment); return open ? (int)TokenKind.Comment : 0; }
                if (s[i] == '[' && !separators.Contains(':')) { Add(tokens, i, s.Length, TokenKind.Heading); return 0; }
                while (i + 1 < s.Length && s[i] == '-' && s[i + 1] == ' ') i = SkipSpace(s, i + 1);
                var end = Separator(s, i);
                if (end > i) { Add(tokens, i, end, TokenKind.Name); i = end + 1; }
            }
            while (i < s.Length)
            {
                var c = s[i];
                if (c is '"' or '\'')
                {
                    var close = i + 1;
                    while (close < s.Length && s[close] != c) close += s[close] == '\\' && c == '"' ? 2 : 1;
                    close = Math.Min(close + 1, s.Length);
                    Add(tokens, i, close, TokenKind.String);
                    i = close;
                }
                else if (c == '#' && comments.Contains(c) && i > 0 && char.IsWhiteSpace(s[i - 1]))
                {
                    Add(tokens, i, s.Length, TokenKind.Comment);
                    return open ? (int)TokenKind.Comment : 0;
                }
                else if (IsWord(c))
                {
                    var from = i;
                    while (i < s.Length && (IsWord(s[i]) || s[i] is '.' or '-' or ':')) i++;
                    var word = s.AsSpan(from, i - from);
                    if (char.IsAsciiDigit(c)) Add(tokens, from, i, TokenKind.Number);
                    else if (word is "true" or "false" or "null" or "True" or "False" or "yes" or "no" or "on" or "off") Add(tokens, from, i, TokenKind.Keyword);
                }
                else i++;
            }
            return 0;
        }

        private int Separator(string s, int i)
        {
            if (i < s.Length && s[i] is '"' or '\'' && s.IndexOf(s[i], i + 1) is var close and > 0) i = close + 1;
            for (; i < s.Length; i++)
                if (separators.Contains(s[i]) && (s[i] != ':' || separators.Length > 1 || i + 1 == s.Length || s[i + 1] == ' ')) return i;
            return -1;
        }
    }

    // XML and HTML
    protected sealed class Markup : Syntax
    {
        private const int InComment = 1, InTag = 2, InDouble = 3, InSingle = 4, InData = 5, InRaw = 6, Raw = 8;

        protected override int Read(string s, int state, bool starts, bool open, List<Token> tokens)
        {
            int mode = state & 7, raw = state & Raw, i = 0;
            while (i < s.Length)
            {
                var from = i;
                switch (mode)
                {
                    case InComment:
                    case InData:
                        var close = mode == InComment ? "-->" : "]]>";
                        var end = s.IndexOf(close, i, StringComparison.Ordinal);
                        i = end < 0 ? s.Length : end + close.Length;
                        Add(tokens, from, i, mode == InComment ? TokenKind.Comment : TokenKind.String);
                        if (end >= 0) mode = 0;
                        break;
                    case InDouble:
                    case InSingle:
                        end = s.IndexOf(mode == InDouble ? '"' : '\'', i);
                        i = end < 0 ? s.Length : end + 1;
                        Add(tokens, from, i, TokenKind.String);
                        if (end >= 0) mode = InTag;
                        break;
                    case InTag:
                        var c = s[i];
                        if (c == '>') { Add(tokens, i, ++i, TokenKind.Keyword); mode = raw != 0 ? InRaw : 0; raw = 0; }
                        else if (c is '/' or '?') { Add(tokens, i, ++i, TokenKind.Keyword); if (c == '/' && i < s.Length && s[i] == '>') raw = 0; }
                        else if (c is '"' or '\'')
                        {
                            end = s.IndexOf(c, i + 1);
                            i = end < 0 ? s.Length : end + 1;
                            Add(tokens, from, i, TokenKind.String);
                            if (end < 0) mode = c == '"' ? InDouble : InSingle;
                        }
                        else if (IsName(c))
                        {
                            while (i < s.Length && IsName(s[i])) i++;
                            Add(tokens, from, i, TokenKind.Attribute);
                        }
                        else i++;
                        break;
                    case InRaw:
                        end = s.IndexOf("</", i, StringComparison.Ordinal);
                        i = end < 0 ? s.Length : end;
                        if (end >= 0) mode = 0;
                        break;
                    default:
                        i = s.AsSpan(i).IndexOfAny('<', '&') is var next and >= 0 ? i + next : s.Length;
                        if (i == s.Length) break;
                        from = i;
                        if (s[i] == '&')
                        {
                            i++;
                            while (i < s.Length && (IsWord(s[i]) || s[i] == '#')) i++;
                            if (i < s.Length && s[i] == ';') Add(tokens, from, ++i, TokenKind.Number);
                        }
                        else if (At(s, i, "<!--")) mode = InComment;
                        else if (At(s, i, "<![CDATA[")) mode = InData;
                        else if (i + 1 < s.Length && (char.IsLetter(s[i + 1]) || s[i + 1] is '/' or '?' or '!' or '_'))
                        {
                            i += s[i + 1] is '/' or '?' or '!' ? 2 : 1;
                            var name = i;
                            while (i < s.Length && IsName(s[i])) i++;
                            Add(tokens, from, i, TokenKind.Keyword);
                            if (name == from + 1 && s.AsSpan(name, i - name) is var tag &&
                                (tag.Equals("script", StringComparison.OrdinalIgnoreCase) || tag.Equals("style", StringComparison.OrdinalIgnoreCase))) raw = Raw;
                            mode = InTag;
                        }
                        else i++;
                        break;
                }
            }
            return mode | raw;
        }

        private static bool IsName(char c) => IsWord(c) || c is '-' or ':' or '.' or '@' or '*';
    }

    protected sealed class Markdown : Syntax
    {
        protected override int Read(string s, int state, bool starts, bool open, List<Token> tokens)
        {
            var i = starts ? SkipSpace(s, 0) : 0;
            if (starts && (At(s, i, "```") || At(s, i, "~~~"))) { Add(tokens, i, s.Length, TokenKind.Comment); return state ^ 1; }
            if (state != 0) { Add(tokens, 0, s.Length, TokenKind.String); return state; }
            if (starts && i < s.Length)
            {
                if (s[i] == '#' && s.AsSpan(i).TrimStart('#') is [' ', ..]) { Add(tokens, i, s.Length, TokenKind.Heading); return 0; }
                if (s[i] == '>') { Add(tokens, i, s.Length, TokenKind.Comment); return 0; }
                var mark = i;
                while (mark < s.Length && char.IsAsciiDigit(s[mark])) mark++;
                if (mark + 1 < s.Length && (mark == i ? s[mark] is '-' or '*' or '+' : s[mark] == '.') && s[mark + 1] == ' ')
                {
                    Add(tokens, i, mark + 1, TokenKind.Keyword);
                    i = mark + 1;
                }
            }
            for (; i < s.Length; i++)
            {
                if (s[i] == '`' && s.IndexOf('`', i + 1) is var end and > 0) { Add(tokens, i, end + 1, TokenKind.String); i = end; }
                else if (s[i] == '[' && s.IndexOf("](", i, StringComparison.Ordinal) is var text and > 0 && s.IndexOf(')', text) is var link and > 0)
                {
                    Add(tokens, i, text + 1, TokenKind.Name);
                    Add(tokens, text + 1, link + 1, TokenKind.Comment);
                    i = link;
                }
            }
            return 0;
        }
    }

    protected sealed class Diff : Syntax
    {
        protected override int Read(string s, int state, bool starts, bool open, List<Token> tokens)
        {
            var kind = !starts ? (TokenKind)state : s.Length == 0 ? TokenKind.Text
                : At(s, 0, "+++") || At(s, 0, "---") || At(s, 0, "diff ") || At(s, 0, "index ") ? TokenKind.Heading
                : At(s, 0, "@@") ? TokenKind.Keyword
                : s[0] == '+' ? TokenKind.Added
                : s[0] == '-' ? TokenKind.Removed : TokenKind.Text;
            if (kind != TokenKind.Text) Add(tokens, 0, s.Length, kind);
            return open ? (int)kind : 0;
        }
    }

    protected sealed class Log : Syntax
    {
        private static readonly SearchValues<char> Stamp = SearchValues.Create("0123456789-:.,/TZ+[] \t");

        private static readonly Dictionary<string, TokenKind> Levels = new(StringComparer.OrdinalIgnoreCase)
        {
            ["fatal"] = TokenKind.Error, ["critical"] = TokenKind.Error, ["severe"] = TokenKind.Error, ["error"] = TokenKind.Error,
            ["err"] = TokenKind.Error, ["fail"] = TokenKind.Error, ["failed"] = TokenKind.Error, ["exception"] = TokenKind.Error,
            ["warn"] = TokenKind.Warning, ["warning"] = TokenKind.Warning,
            ["info"] = TokenKind.Name, ["notice"] = TokenKind.Name,
            ["debug"] = TokenKind.Keyword, ["trace"] = TokenKind.Keyword, ["verbose"] = TokenKind.Keyword,
        };

        protected override int Read(string s, int state, bool starts, bool open, List<Token> tokens)
        {
            var levels = Levels.GetAlternateLookup<ReadOnlySpan<char>>();
            var i = 0;
            if (starts)
            {
                i = s.AsSpan().IndexOfAnyExcept(Stamp);
                if (i < 0) i = s.Length;
                while (i > 0 && s[i - 1] is '[' or ' ' or '\t' or 'T' or '-') i--;
                if (i < 5) i = 0;
                Add(tokens, 0, i, TokenKind.Comment);
            }
            while (i < s.Length)
            {
                var from = i;
                if (s[i] == '"')
                {
                    var end = s.IndexOf('"', i + 1);
                    if (end < 0) { i++; continue; }
                    i = end + 1;
                    Add(tokens, from, i, TokenKind.String);
                }
                else if (IsWord(s[i]))
                {
                    while (i < s.Length && IsWord(s[i])) i++;
                    var word = s.AsSpan(from, i - from);
                    // "info" and "trace" are ordinary words too, so those have to look like a level
                    if (levels.TryGetValue(word, out var kind) && (kind is TokenKind.Error or TokenKind.Warning || char.IsUpper(word[0]) || from > 0 && s[from - 1] == '['))
                        Add(tokens, from, i, kind);
                }
                else i++;
            }
            return 0;
        }
    }
}
