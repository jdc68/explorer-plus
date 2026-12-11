using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Shell;

internal static class FastMove
{
    private const int MaxPath = 240;

    // all or nothing: a failed rename back is the only way items stay moved
    public static IReadOnlyList<int> Run(IReadOnlyList<string> sources, string destination, FileOpLog? log)
    {
        var plan = Plan(sources, destination);
        if (plan is null) return [];

        var done = new List<Item>();
        foreach (var item in plan)
        {
            if (!Kernel32.MoveFileExW(item.Source, item.Target, 0)) return RollBack(done);
            done.Add(item);
            log?.ReportProgress((double)done.Count / plan.Count);
        }

        foreach (var item in done)
        {
            log?.RecordMove(item.Source, item.Target);
            ShellNotify.Renamed(item.Source, item.Target, item.IsFolder);
        }
        foreach (var folder in done.Select(i => i.Parent).Append(destination).Distinct(StringComparer.OrdinalIgnoreCase))
            ShellNotify.UpdateDir(folder);
        return done.Select(i => i.Index).ToList();
    }

    private static IReadOnlyList<int> RollBack(List<Item> done)
    {
        var stuck = new List<Item>();
        for (var i = done.Count - 1; i >= 0; i--)
            if (!Kernel32.MoveFileExW(done[i].Target, done[i].Source, 0)) stuck.Add(done[i]);
        return stuck.Select(i => i.Index).ToList();
    }

    private static List<Item>? Plan(IReadOnlyList<string> sources, string destination)
    {
        if (sources.Count == 0) return null;
        try
        {
            var folder = Normal(destination);
            if (!Directory.Exists(folder) || folder.Length > MaxPath) return null;
            var known = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var volume = VolumeOf(folder, known);
            if (volume is null) return null;

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var plan = new List<Item>();
            for (var index = 0; index < sources.Count; index++)
            {
                var raw = sources[index];
                var source = Normal(raw);
                var name = Path.GetFileName(source);
                var parent = Path.GetDirectoryName(source);
                if (name.Length == 0 || parent is null || source.Length > MaxPath) return null;
                var target = Path.Combine(folder, name);
                if (target.Length > MaxPath || !names.Add(name) || Path.Exists(target)) return null;
                var isFolder = File.GetAttributes(source).HasFlag(FileAttributes.Directory);
                if (isFolder && (folder.Equals(source, StringComparison.OrdinalIgnoreCase) ||
                                 folder.StartsWith(source + "\\", StringComparison.OrdinalIgnoreCase))) return null;
                if (!string.Equals(VolumeOf(parent, known), volume, StringComparison.OrdinalIgnoreCase)) return null;
                plan.Add(new Item(index, source, target, parent, isFolder));
            }
            return plan;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string Normal(string path)
    {
        var full = Path.GetFullPath(path);
        return full.Length > 3 ? full.TrimEnd('\\') : full;
    }

    internal static string? VolumeOf(string folder, Dictionary<string, string?>? known = null)
    {
        if (known is not null && known.TryGetValue(folder, out var cached)) return cached;
        var volume = Query(folder);
        if (known is not null) known[folder] = volume;
        return volume;
    }

    private static string? Query(string path)
    {
        var root = new char[260];
        if (!Kernel32.GetVolumePathNameW(path, root, (uint)root.Length)) return null;
        var mount = new string(root).TrimEnd('\0');
        if (Kernel32.GetDriveTypeW(mount) == 4) return null;
        var id = new char[64];
        return Kernel32.GetVolumeNameForVolumeMountPointW(mount, id, (uint)id.Length) ? new string(id).TrimEnd('\0') : null;
    }

    private sealed record Item(int Index, string Source, string Target, string Parent, bool IsFolder);
}
