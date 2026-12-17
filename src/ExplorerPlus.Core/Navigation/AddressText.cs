using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.Core.Navigation;

public static class AddressText
{
    // what the address bar edits: the path, or for shell places their names like Explorer ("This PC\Phone\DCIM")
    public static string For(ShellLocation location, IReadOnlyList<ShellLocation> chain)
    {
        if (!IsShellPlace(location)) return location.EditText;
        return string.Join('\\', ChainTo(location, chain).Select(l => l.DisplayName));
    }

    // the shell place whose names were typed (the shown text, or a part of it)
    public static ShellLocation? Match(string text, ShellLocation location, IReadOnlyList<ShellLocation> chain)
    {
        text = text.Trim().TrimEnd('\\');
        if (text.Length == 0) return null;
        var names = "";
        foreach (var l in ChainTo(location, chain))
        {
            names = names.Length == 0 ? l.DisplayName : names + "\\" + l.DisplayName;
            if (IsShellPlace(l) && string.Equals(names, text, StringComparison.OrdinalIgnoreCase)) return l;
        }
        return null;
    }

    private static bool IsShellPlace(ShellLocation l) =>
        l.FileSystemPath is null && l.ParsingName.StartsWith("::", StringComparison.Ordinal);

    // the breadcrumb loads late, so it may still be the last folder's
    private static IReadOnlyList<ShellLocation> ChainTo(ShellLocation location, IReadOnlyList<ShellLocation> chain) =>
        chain.Count > 0 && string.Equals(chain[^1].ParsingName, location.ParsingName, StringComparison.OrdinalIgnoreCase)
            ? chain
            : [location];
}
