using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using ExplorerPlus.App.Services;
using ExplorerPlus.App.ViewModels;
using ExplorerPlus.Core.Shell;
using Xunit;

namespace ExplorerPlus.Core.Tests;

public class GitStatusTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ExplorerPlusGit-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch { }
    }

    private static readonly string Output = string.Join('\0',
        " M src/App.cs",
        "M  src/Staged.cs",
        "A  src/New.cs",
        "R  src/Renamed.cs", "src/Old.cs",
        "?? notes.txt",
        "?? scratch/",
        "!! bin/",
        "!! src/obj/",
        "UU src/Conflict.cs",
        " D docs/Gone.md",
        "");

    [Fact]
    public void Files_get_their_own_state()
    {
        var s = GitStatus.Parse(Output);
        Assert.Equal(GitState.Modified, GitStatus.StateOf(s, "src/App.cs", false));
        Assert.Equal(GitState.Staged, GitStatus.StateOf(s, "src/Staged.cs", false));
        Assert.Equal(GitState.Added, GitStatus.StateOf(s, "src/New.cs", false));
        Assert.Equal(GitState.Renamed, GitStatus.StateOf(s, "src/Renamed.cs", false));
        Assert.Equal(GitState.Untracked, GitStatus.StateOf(s, "notes.txt", false));
        Assert.Equal(GitState.Conflict, GitStatus.StateOf(s, "src/Conflict.cs", false));
        Assert.Equal(GitState.Deleted, GitStatus.StateOf(s, "docs/Gone.md", false));
        Assert.Equal(GitState.Clean, GitStatus.StateOf(s, "src/Other.cs", false));
        Assert.False(s.Files.ContainsKey("src/Old.cs"));
    }

    [Fact]
    public void Untracked_and_ignored_folders_cover_their_contents()
    {
        var s = GitStatus.Parse(Output);
        Assert.Equal(GitState.Untracked, GitStatus.StateOf(s, "scratch", true));
        Assert.Equal(GitState.Untracked, GitStatus.StateOf(s, "scratch/a/b.txt", false));
        Assert.Equal(GitState.Ignored, GitStatus.StateOf(s, "bin", true));
        Assert.Equal(GitState.Ignored, GitStatus.StateOf(s, "src/obj/x.dll", false));
    }

    [Fact]
    public void Folders_show_the_most_pressing_change_inside()
    {
        var s = GitStatus.Parse(Output);
        Assert.Equal(GitState.Conflict, GitStatus.StateOf(s, "src", true));
        Assert.Equal(GitState.Modified, GitStatus.StateOf(s, "docs", true));
        Assert.Equal(GitState.Clean, GitStatus.StateOf(s, "tests", true));
        Assert.Equal(GitState.Clean, GitStatus.StateOf(s, "sr", true));
    }

    [Fact]
    public void Git_dir_of_a_repository_and_of_a_worktree()
    {
        var repo = NewRepository("repo");
        Directory.CreateDirectory(Path.Combine(repo, "src"));
        Git(repo, "commit", "-q", "--allow-empty", "--no-verify", "-m", "first");
        var worktree = Path.Combine(_root, "wt");
        Git(repo, "worktree", "add", "-q", "-b", "wt", worktree);

        Assert.Equal(Path.Combine(repo, ".git"), GitStatus.GitDir(repo), ignoreCase: true);
        var dir = GitStatus.GitDir(worktree);
        Assert.Equal(Path.Combine(repo, ".git", "worktrees", "wt"), dir, ignoreCase: true);
        Assert.True(File.Exists(Path.Combine(dir!, "HEAD")));

        Assert.Equal(repo, GitStatus.RepositoryOf(Path.Combine(repo, "src")), ignoreCase: true);
        Assert.Equal(worktree, GitStatus.RepositoryOf(worktree), ignoreCase: true);
        Assert.Null(GitStatus.RepositoryOf(Path.Combine(repo, ".git")));
        Assert.Null(GitStatus.RepositoryOf(Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName));
        Assert.Null(GitStatus.GitDir(Path.Combine(_root, "outside")));
    }

    [Fact]
    public void The_column_is_never_added_on_a_drive_root_or_a_network_path()
    {
        Assert.True(GitStatus.ShowsColumnIn(@"D:\repo\src", @"D:\repo"));
        Assert.True(GitStatus.ShowsColumnIn(@"D:\repo", @"D:\repo"));
        Assert.False(GitStatus.ShowsColumnIn(@"D:\repo", null));
        Assert.False(GitStatus.ShowsColumnIn(@"D:\", @"D:\"));
        Assert.False(GitStatus.ShowsColumnIn(@"D:\src", @"D:\"));
        Assert.Null(GitStatus.RepositoryOf(@"\\server\share\repo"));
        Assert.Null(GitStatus.RepositoryOf(Path.GetPathRoot(_root)!));

        Assert.DoesNotContain(ColumnCatalog.Git, ColumnCatalog.DefaultFor(FolderContent.General, LocationKind.Folder));
        Assert.Equal(ColumnCatalog.Git, ColumnCatalog.DefaultFor(FolderContent.Music, LocationKind.Folder, git: true)[^1]);
        Assert.DoesNotContain(ColumnCatalog.Git, ColumnCatalog.DefaultFor(FolderContent.General, LocationKind.Search, git: true));
    }

    [Fact]
    public async Task Watcher_fires_after_add_and_commit_and_drops_the_cache()
    {
        var repo = NewRepository("repo");
        var file = Path.Combine(repo, "a.txt");
        File.WriteAllText(file, "a");
        Assert.Equal(GitState.Untracked, await GitStatus.GetAsync(file, false));

        var before = GitWatcher.Count;
        var fired = new SemaphoreSlim(0);
        var watch = GitWatcher.Watch(repo, () => fired.Release());
        var second = GitWatcher.Watch(repo, () => { });
        Assert.NotNull(watch);
        Assert.Equal(before + 1, GitWatcher.Count); // shared
        try
        {
            Git(repo, "add", "a.txt");
            Assert.True(await fired.WaitAsync(TimeSpan.FromSeconds(10)), "no change after git add");
            Assert.Equal(GitState.Added, await GitStatus.GetAsync(file, false));

            await Settle(fired);
            Git(repo, "commit", "-q", "--no-verify", "-m", "a");
            Assert.True(await fired.WaitAsync(TimeSpan.FromSeconds(10)), "no change after git commit");
            Assert.Equal(GitState.Clean, await GitStatus.GetAsync(file, false));

            await Settle(fired);
            Git(repo, "checkout", "-q", "-b", "other");
            Assert.True(await fired.WaitAsync(TimeSpan.FromSeconds(10)), "no change after git checkout");
        }
        finally
        {
            watch?.Dispose();
            second?.Dispose();
        }
        Assert.Equal(before, GitWatcher.Count);
    }

    [Fact]
    public async Task Watcher_on_a_worktree_follows_its_own_index()
    {
        var repo = NewRepository("repo");
        Git(repo, "commit", "-q", "--allow-empty", "--no-verify", "-m", "first");
        var worktree = Path.Combine(_root, "wt");
        Git(repo, "worktree", "add", "-q", "-b", "wt", worktree);
        var file = Path.Combine(worktree, "b.txt");
        File.WriteAllText(file, "b");
        Assert.Equal(GitState.Untracked, await GitStatus.GetAsync(file, false));

        var fired = new SemaphoreSlim(0);
        using var watch = GitWatcher.Watch(worktree, () => fired.Release());
        Assert.NotNull(watch);
        Git(worktree, "add", "b.txt");
        Assert.True(await fired.WaitAsync(TimeSpan.FromSeconds(10)), "no change after git add in the worktree");
        Assert.Equal(GitState.Added, await GitStatus.GetAsync(file, false));
    }

    [Fact]
    public async Task Missing_git_is_tried_again_after_a_while()
    {
        var repo = NewRepository("repo");
        var file = Path.Combine(repo, "a.txt");
        File.WriteAllText(file, "a");
        try
        {
            GitStatus.Executable = "explorerplus-no-such-git";
            GitStatus.Invalidate();
            Assert.Null(await GitStatus.GetAsync(file, false));

            GitStatus.Executable = "git";
            GitStatus.Invalidate();
            Assert.Null(await GitStatus.GetAsync(file, false)); // not asked again yet

            GitStatus.NoGitRetry = TimeSpan.Zero;
            Assert.Equal(GitState.Untracked, await GitStatus.GetAsync(file, false));
        }
        finally
        {
            GitStatus.Executable = "git";
            GitStatus.NoGitRetry = TimeSpan.FromMinutes(1);
        }
    }

    [Fact]
    public void Tab_shows_the_column_in_a_repository_and_reads_it_again_after_git_add() => RunSta(() =>
    {
        var repo = NewRepository("repo");
        var src = Directory.CreateDirectory(Path.Combine(repo, "src")).FullName;
        var docs = Directory.CreateDirectory(Path.Combine(repo, "docs")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        File.WriteAllText(Path.Combine(src, "a.txt"), "a");
        var before = GitWatcher.Count;
        FolderViewStore.Set(docs, new FolderViewState { Columns = [ColumnCatalog.Name, ColumnCatalog.Size] });
        try
        {
            using var tab = new TabViewModel();
            Wait(tab.NavigateAsync(Wait(ShellLocation.ResolveAsync(src))!));
            PumpUntil(() => tab.Columns.Contains(ColumnCatalog.Git));
            Assert.Equal(before + 1, GitWatcher.Count);

            var row = tab.Items.Single(i => i.Name == "a.txt");
            Wait(row.LoadPropertiesAsync([ColumnCatalog.Git]));
            Assert.Equal("Untracked", row.GetPropertyText(ColumnCatalog.Git));
            Git(repo, "add", ".");
            PumpUntil(() => !row.HasProperty(ColumnCatalog.Git));
            Wait(row.LoadPropertiesAsync([ColumnCatalog.Git]));
            Assert.Equal("Added", row.GetPropertyText(ColumnCatalog.Git));

            AppSettings.Current.ShowGitStatus = false;
            tab.OnSettingsChanged();
            Assert.DoesNotContain(ColumnCatalog.Git, tab.Columns);
            AppSettings.Current.ShowGitStatus = true;
            tab.OnSettingsChanged();
            Assert.Contains(ColumnCatalog.Git, tab.Columns);

            // its own columns win
            Wait(tab.NavigateAsync(Wait(ShellLocation.ResolveAsync(docs))!));
            PumpFor(TimeSpan.FromSeconds(1));
            Assert.Equal([ColumnCatalog.Name, ColumnCatalog.Size], tab.Columns);
            Assert.Equal(before + 1, GitWatcher.Count);

            Wait(tab.NavigateAsync(Wait(ShellLocation.ResolveAsync(outside))!));
            PumpFor(TimeSpan.FromSeconds(1));
            Assert.DoesNotContain(ColumnCatalog.Git, tab.Columns);
            Assert.Equal(before, GitWatcher.Count);
        }
        finally
        {
            AppSettings.Current.ShowGitStatus = true;
            FolderViewStore.Remove(docs);
        }
    });

    // a late second event of the last command must not count for the next one
    private static async Task Settle(SemaphoreSlim fired)
    {
        await Task.Delay(GitWatcher.Delay * 2);
        while (fired.CurrentCount > 0) fired.Wait(0);
    }

    private string NewRepository(string name)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        Git(dir, "init", "-q", "-b", "main");
        return dir;
    }

    private static void Git(string dir, params string[] args)
    {
        var info = new ProcessStartInfo("git") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-C", dir, "-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false" }.Concat(args))
            info.ArgumentList.Add(a);
        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEndAsync();
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {error.Result}");
    }

    private static void RunSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try { action(); }
            catch (Exception ex) { error = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }

    private static T Wait<T>(Task<T> task)
    {
        Wait((Task)task);
        return task.Result;
    }

    private static void Wait(Task task)
    {
        PumpUntil(() => task.IsCompleted);
        task.GetAwaiter().GetResult();
    }

    private static void PumpUntil(Func<bool> done)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (!done())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException();
            PumpFor(TimeSpan.FromMilliseconds(20));
        }
    }

    private static void PumpFor(TimeSpan time)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(time, DispatcherPriority.Normal, (s, _) => { ((DispatcherTimer)s!).Stop(); frame.Continue = false; }, Dispatcher.CurrentDispatcher);
        Dispatcher.PushFrame(frame);
    }
}
