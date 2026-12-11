namespace ExplorerPlus.Core.Shell;

public static class GitWatcher
{
    internal static TimeSpan Delay { get; set; } = TimeSpan.FromMilliseconds(500);

    private static readonly Dictionary<string, Repository> Watched = new(StringComparer.OrdinalIgnoreCase);

    internal static int Count
    {
        get { lock (Watched) return Watched.Count; }
    }

    // reads the disk, so not on the UI thread; changed runs on a pool thread
    public static IDisposable? Watch(string root, Action changed)
    {
        lock (Watched)
        {
            if (!Watched.TryGetValue(root, out var repository))
            {
                if (GitStatus.GitDir(root) is not { } dir) return null;
                try { repository = new Repository(root, dir); }
                catch { return null; }
                Watched[root] = repository;
            }
            var subscription = new Subscription(repository, changed);
            repository.Subscribers.Add(subscription);
            return subscription;
        }
    }

    private static void Release(Subscription subscription)
    {
        Repository repository;
        lock (Watched)
        {
            repository = subscription.Repository;
            if (!repository.Subscribers.Remove(subscription) || repository.Subscribers.Count > 0) return;
            Watched.Remove(repository.Root);
        }
        Task.Run(repository.Dispose);
    }

    private sealed class Subscription(Repository repository, Action changed) : IDisposable
    {
        private int _disposed;

        public Repository Repository { get; } = repository;
        public Action Changed { get; } = changed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Release(this);
        }
    }

    private sealed class Repository : IDisposable
    {
        private readonly FileSystemWatcher _watcher;
        private readonly Timer _timer;

        public string Root { get; }
        public List<Subscription> Subscribers { get; } = [];

        public Repository(string root, string gitDir)
        {
            Root = root;
            _timer = new Timer(_ => Fire());
            // git renames index.lock over index, and HEAD.lock over HEAD
            _watcher = new FileSystemWatcher(gitDir)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            _watcher.Changed += OnChange;
            _watcher.Created += OnChange;
            _watcher.Deleted += OnChange;
            _watcher.Renamed += OnChange;
            _watcher.Error += (_, _) => Schedule();
            _watcher.EnableRaisingEvents = true;
        }

        private void OnChange(object sender, FileSystemEventArgs e)
        {
            if (e.Name is { } name && (name.Equals("index", StringComparison.OrdinalIgnoreCase) || name.Equals("HEAD", StringComparison.OrdinalIgnoreCase)))
                Schedule();
        }

        private void Schedule()
        {
            try { _timer.Change(Delay, Timeout.InfiniteTimeSpan); }
            catch (ObjectDisposedException) { }
        }

        private void Fire()
        {
            GitStatus.Invalidate(Root);
            Action[] changed;
            lock (Watched) changed = Subscribers.Select(s => s.Changed).ToArray();
            foreach (var c in changed)
            {
                try { c(); }
                catch { }
            }
        }

        public void Dispose()
        {
            _watcher.Dispose();
            _timer.Dispose();
        }
    }
}
