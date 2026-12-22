namespace ExplorerPlus.Indexing;

/// <summary>
/// A parsed instant-search query. Words separated by spaces must all match (AND), case-insensitively:
/// a plain word matches anywhere in the name, a word with <c>*</c> or <c>?</c> must match the whole name,
/// a word containing <c>\</c> is matched against the full path instead, <c>"quoted text"</c> keeps its spaces,
/// and a leading <c>!</c> excludes what the word matches.
/// </summary>
public sealed class IndexQuery
{
    // decided with the user: the typo pass runs only when the exact one finds fewer than this
    public const int TypoThreshold = 5;

    // typo hits rank below every exact one, keeping whole name, prefix and other among themselves
    public const int SimilarRank = 3;

    private readonly Term[] _nameTerms;
    private readonly Term[] _pathTerms;

    private IndexQuery(Term[] nameTerms, Term[] pathTerms)
    {
        _nameTerms = nameTerms;
        _pathTerms = pathTerms;
    }

    /// <summary>True when nothing would be searched for (empty text, or only exclusions).</summary>
    public bool IsEmpty => !_nameTerms.Concat(_pathTerms).Any(t => !t.Negate);

    public bool HasPathTerms => _pathTerms.Length > 0;

    // a plain name word long enough to forgive a typo in; wildcards, path words and exclusions stay exact
    public bool CanForgiveTypos => _nameTerms.Any(t => t.Typos is not null);

    public static IndexQuery Parse(string text)
    {
        var names = new List<Term>();
        var paths = new List<Term>();
        foreach (var (word, quoted) in Split(text))
        {
            var negate = !quoted && word.Length > 1 && word[0] == '!';
            var body = negate ? word[1..] : word;
            if (body.Length == 0) continue;
            var isPath = body.Contains('\\') || body.Contains('/');
            if (isPath) body = body.Replace('/', '\\');
            var wildcard = body.AsSpan().IndexOfAny('*', '?') >= 0;
            var term = new Term(body, wildcard, negate, wildcard || negate || isPath ? null : FuzzyMatch.Typos(body));
            (isPath ? paths : names).Add(term);
        }
        return new IndexQuery([.. names], [.. paths]);
    }

    private static IEnumerable<(string Word, bool Quoted)> Split(string text)
    {
        var i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            if (i >= text.Length) yield break;
            if (text[i] == '"')
            {
                var end = text.IndexOf('"', i + 1);
                if (end < 0) end = text.Length;
                var word = text[(i + 1)..end];
                if (word.Length > 0) yield return (word, true);
                i = end + 1;
                continue;
            }
            var start = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
            yield return (text[start..i], false);
        }
    }

    /// <summary>
    /// Whether <paramref name="name"/> passes every name word. <paramref name="rank"/> orders the hits: 0 when the
    /// first word is the whole name (with or without its extension), 1 when the name starts with it, 2 otherwise.
    /// </summary>
    public bool MatchesName(ReadOnlySpan<char> name, out int rank)
    {
        rank = 2;
        var ranked = false;
        foreach (var term in _nameTerms)
        {
            if (term.Matches(name) == term.Negate) return false;
            if (ranked || term.Negate) continue;
            ranked = true;
            rank = term.Wildcard ? 1 : RankOf(name, term.Text);
        }
        return true;
    }

    // passes with a typo in at least one word, so never what MatchesName passes; ranks from SimilarRank up
    public bool MatchesNameWithTypos(ReadOnlySpan<char> name, out int rank)
    {
        rank = SimilarRank + 2;
        var ranked = false;
        var typo = false;
        foreach (var term in _nameTerms)
        {
            var exact = term.Matches(name);
            if (term.Negate)
            {
                if (exact) return false;
                continue;
            }
            if (!exact)
            {
                if (term.Typos is null || !term.Typos.IsNear(name)) return false;
                typo = true;
            }
            if (ranked) continue;
            ranked = true;
            rank = SimilarRank + (term.Wildcard ? 1 : exact ? RankOf(name, term.Text) : NearRankOf(name, term.Text));
        }
        return typo;
    }

    // the tier a returned name falls in, as the service ranked it: exact 0 to 2, with a typo 3 to 5
    public int TierOf(ReadOnlySpan<char> name)
    {
        if (MatchesName(name, out var rank)) return rank;
        return MatchesNameWithTypos(name, out rank) ? rank : 2;
    }

    public bool MatchesPath(ReadOnlySpan<char> path)
    {
        foreach (var term in _pathTerms)
            if (term.Matches(path) == term.Negate) return false;
        return true;
    }

    // where the words are in a name, for showing them; a word with a typo gives the part it stands for
    public List<(int Start, int Length)> FindIn(string name)
    {
        var found = new List<(int, int)>();
        foreach (var term in _nameTerms)
        {
            if (term.Negate) continue;
            if (term.Wildcard) AddPieces(name, term.Text, found);
            else if (!AddAll(name, term.Text, found) && term.Typos is not null && NearIn(name, term.Text) is { } near) found.Add(near);
        }
        foreach (var term in _pathTerms)
        {
            var last = term.Text[(term.Text.LastIndexOf('\\') + 1)..];
            if (term.Negate || last.Length == 0) continue;
            if (term.Wildcard) AddPieces(name, last, found);
            else if (name.StartsWith(last, StringComparison.OrdinalIgnoreCase)) found.Add((0, last.Length));
        }
        return found;
    }

    private static bool AddAll(string name, string word, List<(int, int)> found)
    {
        var any = false;
        for (var at = name.IndexOf(word, StringComparison.OrdinalIgnoreCase); at >= 0;
             at = name.IndexOf(word, at + word.Length, StringComparison.OrdinalIgnoreCase))
        {
            found.Add((at, word.Length));
            any = true;
        }
        return any;
    }

    private static void AddPieces(string name, string pattern, List<(int, int)> found)
    {
        var from = 0;
        var pieces = pattern.Split('*', '?');
        for (var i = 0; i < pieces.Length; i++)
        {
            var piece = pieces[i];
            if (piece.Length == 0) continue;
            // the last one ends the name, and may come earlier in it too
            var at = i == pieces.Length - 1 && name.EndsWith(piece, StringComparison.OrdinalIgnoreCase) && name.Length - piece.Length >= from
                ? name.Length - piece.Length : name.IndexOf(piece, from, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return;
            found.Add((at, piece.Length));
            from = at + piece.Length;
        }
    }

    private static (int, int)? NearIn(string name, string word)
    {
        foreach (var length in new[] { word.Length, word.Length + 1, word.Length - 1 })
            for (var i = 0; i + length <= name.Length; i++)
                if (FuzzyMatch.WithinOneEdit(name.AsSpan(i, length), word)) return (i, length);
        return null;
    }

    private static int RankOf(ReadOnlySpan<char> name, string word)
    {
        if (!name.StartsWith(word, StringComparison.OrdinalIgnoreCase)) return 2;
        if (name.Length == word.Length) return 0;
        var dot = name.LastIndexOf('.');
        return dot == word.Length ? 0 : 1;
    }

    private static int NearRankOf(ReadOnlySpan<char> name, string word)
    {
        var dot = name.LastIndexOf('.');
        if (FuzzyMatch.WithinOneEdit(name, word) || dot > 0 && FuzzyMatch.WithinOneEdit(name[..dot], word)) return 0;
        for (var length = word.Length - 1; length <= word.Length + 1 && length <= name.Length; length++)
            if (FuzzyMatch.WithinOneEdit(name[..length], word)) return 1;
        return 2;
    }

    private sealed record Term(string Text, bool Wildcard, bool Negate, TypoPattern? Typos)
    {
        public bool Matches(ReadOnlySpan<char> text) =>
            Wildcard ? Glob.IsMatch(Text, text) : text.Contains(Text, StringComparison.OrdinalIgnoreCase);
    }
}

public static class Glob
{
    /// <summary>Case-insensitive match of the whole <paramref name="text"/> against <c>*</c> and <c>?</c> wildcards.</summary>
    public static bool IsMatch(ReadOnlySpan<char> pattern, ReadOnlySpan<char> text)
    {
        int p = 0, t = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && pattern[p] != '*' && (pattern[p] == '?' || Same(pattern[p], text[t])))
            {
                p++;
                t++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = t;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++mark;
            }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }

    private static bool Same(char a, char b) => a == b || char.ToUpperInvariant(a) == char.ToUpperInvariant(b);
}
