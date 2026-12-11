namespace ExplorerPlus.App.Services;

// the shell merges or drops its delete events when many items go at once, so our own deletes say so directly
public static class DeletedPaths
{
    public static event Action<IReadOnlyList<string>>? Reported;

    public static void Report(IEnumerable<string?> paths)
    {
        var list = paths.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count > 0) Reported?.Invoke(list);
    }
}
