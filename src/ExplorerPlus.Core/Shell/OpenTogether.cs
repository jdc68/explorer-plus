namespace ExplorerPlus.Core.Shell;

public static class OpenTogether
{
    // a shortcut's type is its target's, so each goes on its own
    private static readonly HashSet<string> OneByOne = new(StringComparer.OrdinalIgnoreCase) { ".lnk", ".url" };

    // groups of files that share a folder and a type; a group of one opens the old way
    public static IReadOnlyList<IReadOnlyList<FolderEntry>> Group(IEnumerable<FolderEntry> items, Func<string, string?> typeOf)
    {
        var groups = new List<List<FolderEntry>>();
        var byKey = new Dictionary<(string Folder, string Type), List<FolderEntry>>();
        foreach (var item in items)
        {
            var key = KeyOf(item, typeOf);
            if (key is null) { groups.Add([item]); continue; }
            if (!byKey.TryGetValue(key.Value, out var group))
            {
                group = [];
                byKey[key.Value] = group;
                groups.Add(group);
            }
            group.Add(item);
        }
        return groups;
    }

    private static (string, string)? KeyOf(FolderEntry item, Func<string, string?> typeOf)
    {
        if (item.IsFolder || item.Path is null || OneByOne.Contains(item.Extension)) return null;
        var folder = Path.GetDirectoryName(item.Path);
        if (string.IsNullOrEmpty(folder)) return null;
        var type = typeOf(item.Extension) ?? item.Extension;
        return (folder.TrimEnd('\\').ToUpperInvariant(), type.ToUpperInvariant());
    }
}
