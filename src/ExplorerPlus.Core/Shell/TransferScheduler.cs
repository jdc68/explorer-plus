namespace ExplorerPlus.Core.Shell;

public sealed class TransferScheduler<T> where T : class
{
    private sealed class Entry(T job)
    {
        public T Job { get; } = job;
        public HashSet<string>? Keys { get; set; }
        public bool Ready { get; set; }
        public bool Running { get; set; }
    }

    private readonly List<Entry> _entries = [];

    public int RunningCount => _entries.Count(e => e.Running);

    public int QueuedCount => _entries.Count(e => !e.Running);

    public bool IsQueued(T job) => _entries.Any(e => e.Job == job && !e.Running);

    public void Add(T job) => _entries.Add(new Entry(job));

    // null keys: unknown disks, runs alone
    public void Resolve(T job, HashSet<string>? keys)
    {
        if (Find(job) is not { } entry) return;
        entry.Keys = keys is { Count: > 0 } ? keys : null;
        entry.Ready = true;
    }

    public bool Cancel(T job)
    {
        if (Find(job) is not { Running: false } entry) return false;
        _entries.Remove(entry);
        return true;
    }

    public bool RunNow(T job)
    {
        if (Find(job) is not { Running: false } entry) return false;
        entry.Running = true;
        return true;
    }

    public void Finish(T job)
    {
        if (Find(job) is { } entry) _entries.Remove(entry);
    }

    // line order: a job can't overtake an earlier waiting job on the same disk
    public IReadOnlyList<T> TakeStartable()
    {
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var blocked = false;
        foreach (var e in _entries.Where(e => e.Running))
        {
            if (!e.Ready || e.Keys is null) blocked = true;
            else claimed.UnionWith(e.Keys);
        }

        var started = new List<T>();
        foreach (var e in _entries.Where(e => !e.Running).ToList())
        {
            if (!e.Ready) { blocked = true; continue; }
            bool conflict;
            if (e.Keys is null)
            {
                conflict = blocked || claimed.Count > 0;
                blocked = true;
            }
            else
            {
                conflict = blocked || claimed.Overlaps(e.Keys);
                claimed.UnionWith(e.Keys);
            }
            if (conflict) continue;
            e.Running = true;
            started.Add(e.Job);
        }
        return started;
    }

    private Entry? Find(T job) => _entries.FirstOrDefault(e => e.Job == job);
}
