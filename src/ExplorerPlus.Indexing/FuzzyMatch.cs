namespace ExplorerPlus.Indexing;

public static class FuzzyMatch
{
    // one letter off in a shorter word leaves two or three letters to match, which nearly every name has
    public const int MinTypoLength = 4;
    public const int MaxTypoLength = 63;

    /// <summary>
    /// Scores <paramref name="text"/> against what was typed, or returns null when the letters of the query don't all
    /// appear in order. Higher is better: a prefix beats a word start, a word start beats a run in the middle, and a
    /// run beats scattered letters. Case is ignored.
    /// </summary>
    public static int? Score(string query, string text)
    {
        query = query.Trim();
        if (query.Length == 0) return 0;
        if (text.Length == 0) return null;

        var contiguous = text.IndexOf(query, StringComparison.CurrentCultureIgnoreCase);
        if (contiguous == 0) return 10_000 - text.Length;
        if (contiguous > 0 && IsWordStart(text, contiguous)) return 8_000 - text.Length;
        if (contiguous > 0) return 6_000 - contiguous * 10 - text.Length;

        // Letters in order: reward each one that starts a word or follows the previous match.
        var score = 0;
        var last = -2;
        var t = 0;
        foreach (var q in query)
        {
            if (char.IsWhiteSpace(q)) continue;
            var found = -1;
            for (; t < text.Length; t++)
            {
                if (char.ToUpperInvariant(text[t]) != char.ToUpperInvariant(q)) continue;
                found = t++;
                break;
            }
            if (found < 0) return null;
            score += found == last + 1 ? 30 : IsWordStart(text, found) ? 40 : 1;
            last = found;
        }
        return score * 10 - text.Length;
    }

    // a and b are equal or one wrong, missing, extra or swapped adjacent letter apart, case ignored
    public static bool WithinOneEdit(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        if (a.Length > b.Length)
        {
            var t = a;
            a = b;
            b = t;
        }
        if (b.Length - a.Length > 1) return false;
        var i = 0;
        while (i < a.Length && Same(a[i], b[i])) i++;
        if (i == a.Length) return true;
        if (a.Length < b.Length) return a[i..].Equals(b[(i + 1)..], StringComparison.OrdinalIgnoreCase);
        if (a[(i + 1)..].Equals(b[(i + 1)..], StringComparison.OrdinalIgnoreCase)) return true;
        return i + 1 < a.Length && Same(a[i], b[i + 1]) && Same(a[i + 1], b[i]) &&
               a[(i + 2)..].Equals(b[(i + 2)..], StringComparison.OrdinalIgnoreCase);
    }

    public static TypoPattern? Typos(string word) =>
        word.Length is >= MinTypoLength and <= MaxTypoLength ? new TypoPattern(word) : null;

    internal static bool Same(char a, char b) => a == b || char.ToUpperInvariant(a) == char.ToUpperInvariant(b);

    private static bool IsWordStart(string text, int i) =>
        i == 0 || !char.IsLetterOrDigit(text[i - 1]) || char.IsUpper(text[i]) && char.IsLower(text[i - 1]);
}

public sealed class TypoPattern
{
    private readonly ulong[] _ascii = new ulong[128];
    private readonly (char Upper, ulong Mask)[] _other;
    private readonly ulong _last;
    private readonly int _length;

    internal TypoPattern(string word)
    {
        _length = word.Length;
        _last = 1UL << (word.Length - 1);
        var other = new List<(char, ulong)>();
        for (var i = 0; i < word.Length; i++)
        {
            var bit = 1UL << i;
            var upper = char.ToUpperInvariant(word[i]);
            var lower = char.ToLowerInvariant(word[i]);
            if (upper < 128) _ascii[upper] |= bit;
            if (lower < 128) _ascii[lower] |= bit;
            if (word[i] < 128) _ascii[word[i]] |= bit;
            if (upper >= 128)
            {
                var at = other.FindIndex(o => o.Item1 == upper);
                if (at < 0) other.Add((upper, bit));
                else other[at] = (upper, other[at].Item2 | bit);
            }
        }
        _other = [.. other];
    }

    // Shift-and with one error (Wu-Manber) plus a swapped pair: bit i of r0 means the word's first i+1 letters
    // end here exactly, of r1 with one edit
    public bool IsNear(ReadOnlySpan<char> text)
    {
        if (text.Length < _length - 1) return false;
        // r1 starts with the first letter left out, so a name may start with the second
        ulong r0 = 0, r1 = 1, before = 1, previous = 0;
        foreach (var c in text)
        {
            var mask = Mask(c);
            var e0 = (r0 << 1) | 1;
            var n0 = e0 & mask;
            var n1 = (((r1 << 1) | 1) & mask) | e0 | r0 | (n0 << 1) | ((before & (previous >> 1) & mask) << 1);
            if (((n0 | n1) & _last) != 0) return true;
            before = e0;
            previous = mask;
            r0 = n0;
            r1 = n1;
        }
        return false;
    }

    private ulong Mask(char c)
    {
        if (c < 128) return _ascii[c];
        var upper = char.ToUpperInvariant(c);
        if (upper < 128) return _ascii[upper];
        foreach (var (u, mask) in _other)
            if (u == upper) return mask;
        return 0;
    }
}
