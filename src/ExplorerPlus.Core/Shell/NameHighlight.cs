using System.Globalization;
using System.Text.RegularExpressions;
using ExplorerPlus.Indexing;

namespace ExplorerPlus.Core.Shell;

/// <summary>Which letters of a name the filter or the search matched.</summary>
public sealed partial record NameHighlight(string Filter, string Query)
{
    private readonly IndexQuery _query = IndexQuery.Parse(Query);

    [GeneratedRegex(@"[^\s:""]+:(""[^""]*""?|\S*)|\b(AND|OR|NOT)\b", RegexOptions.CultureInvariant)]
    private static partial Regex NotNamesRegex();

    public static NameHighlight? Create(string filter, ShellLocation? location)
    {
        var query = location?.SearchQuery ?? "";
        if (location is { IsContentSearch: true }) query = ContentSearch.Split(query).Names;
        else if (location is { IsIndexSearch: false }) query = NotNamesRegex().Replace(query, " ");
        return filter.Length == 0 && string.IsNullOrWhiteSpace(query) ? null : new NameHighlight(filter, query.Trim());
    }

    public bool Equals(NameHighlight? other) => other is not null && Filter == other.Filter && Query == other.Query;

    public override int GetHashCode() => HashCode.Combine(Filter, Query);

    // in order, never touching each other
    public IReadOnlyList<(int Start, int Length)> In(string name)
    {
        var found = _query.FindIn(name);
        var compare = CultureInfo.CurrentCulture.CompareInfo;
        for (var from = 0; Filter.Length > 0 && from < name.Length;)
        {
            var at = compare.IndexOf(name.AsSpan(from), Filter, CompareOptions.IgnoreCase, out var length);
            if (at < 0 || length == 0) break;
            found.Add((from + at, length));
            from += at + length;
        }
        if (found.Count < 2) return found;

        found.Sort();
        var merged = new List<(int Start, int Length)> { found[0] };
        foreach (var (start, length) in found.Skip(1))
        {
            var last = merged[^1];
            if (start > last.Start + last.Length) merged.Add((start, length));
            else merged[^1] = (last.Start, Math.Max(last.Length, start + length - last.Start));
        }
        return merged;
    }
}
