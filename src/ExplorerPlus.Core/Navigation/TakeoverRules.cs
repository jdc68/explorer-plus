using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.Core.Navigation;

public static class TakeoverRules
{
    // The command line that shows this File Explorer window in Explorer+, or null to leave the window alone
    public static string[]? ArgumentsFor(ShellLocation folder, string? selected)
    {
        if (folder.IsHome || folder.ParsingName.Equals(ShellLocation.Known.QuickAccess, StringComparison.OrdinalIgnoreCase))
            return [ShellLocation.Known.Home];
        if (folder.IsThisPC || folder.IsRecycleBin) return [folder.ParsingName];
        if (!folder.IsFileSystemFolder || folder.FileSystemPath is not { } path) return null;
        return selected is not null && IsDirectlyIn(selected, path) ? ["/select," + selected] : [path];
    }

    private static bool IsDirectlyIn(string item, string folder) =>
        Path.GetDirectoryName(item.TrimEnd('\\')) is { } parent &&
        parent.TrimEnd('\\').Equals(folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
}
