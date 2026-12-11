using System.Globalization;

namespace ExplorerPlus.Core.Shell;

public sealed class FileUsage
{
    public const int Limit = 500;

    private readonly Dictionary<string, FolderVisit> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    public int Count
    {
        get { lock (_gate) return _files.Count; }
    }

    public void Record(string path, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        lock (_gate)
        {
            if (!_files.TryGetValue(path, out var visit)) _files[path] = visit = new FolderVisit { Path = path };
            visit.Count++;
            visit.LastVisit = now;
            Trim(now, visit);
        }
    }

    // ranked like frequent folders: opens weighted by how recent the last one was, 0 when never opened
    public double Score(string path, DateTime now)
    {
        lock (_gate) return _files.TryGetValue(path, out var visit) ? FolderHistory.Score(visit, now) : 0;
    }

    public void Clear()
    {
        lock (_gate) _files.Clear();
    }

    // saved entries come in after the app may have recorded opens already, so counts add up
    public void Add(IEnumerable<FolderVisit> saved, DateTime now)
    {
        lock (_gate)
        {
            foreach (var s in saved)
            {
                if (string.IsNullOrWhiteSpace(s.Path) || s.Count <= 0) continue;
                if (_files.TryGetValue(s.Path, out var known))
                {
                    known.Count += s.Count;
                    if (s.LastVisit > known.LastVisit) known.LastVisit = s.LastVisit;
                }
                else _files[s.Path] = new FolderVisit { Path = s.Path, Count = s.Count, LastVisit = s.LastVisit };
            }
            Trim(now, null);
        }
    }

    private void Trim(DateTime now, FolderVisit? keep)
    {
        while (_files.Count > Limit)
            _files.Remove(_files.Values.Where(v => v != keep).MinBy(v => FolderHistory.Score(v, now))!.Path);
    }

    // one line per file: count, last open (UTC ticks), path
    public static List<FolderVisit> Read(string file)
    {
        var list = new List<FolderVisit>();
        try
        {
            foreach (var line in File.ReadLines(file))
            {
                var parts = line.Split('\t', 3);
                if (parts.Length == 3 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var count) &&
                    long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) &&
                    ticks is >= 0 and <= 3155378975999999999)
                    list.Add(new FolderVisit { Path = parts[2], Count = count, LastVisit = new DateTime(ticks, DateTimeKind.Utc).ToLocalTime() });
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return list;
    }

    public void Write(string file)
    {
        List<string> lines;
        lock (_gate)
            lines = _files.Values.Select(v => string.Create(CultureInfo.InvariantCulture,
                $"{v.Count}\t{v.LastVisit.ToUniversalTime().Ticks}\t{v.Path}")).ToList();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var tmp = file + ".tmp";
            File.WriteAllLines(tmp, lines);
            File.Move(tmp, file, overwrite: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
