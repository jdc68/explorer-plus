using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.Core.Tests;

public class TransferSchedulerTests
{
    private static HashSet<string> Disks(params string[] keys) => new(keys);

    private static string Job(TransferScheduler<string> s, string name, params string[]? keys)
    {
        s.Add(name);
        s.Resolve(name, keys is null ? null : Disks(keys));
        return name;
    }

    [Fact]
    public void Jobs_on_different_disks_start_together()
    {
        var s = new TransferScheduler<string>();
        Job(s, "a", "disk:0");
        Job(s, "b", "disk:1");
        Assert.Equal(["a", "b"], s.TakeStartable());
        Assert.Equal(2, s.RunningCount);
    }

    [Fact]
    public void A_job_on_a_busy_disk_waits_until_the_running_one_finishes()
    {
        var s = new TransferScheduler<string>();
        Job(s, "a", "disk:0");
        Job(s, "b", "disk:0");
        Assert.Equal(["a"], s.TakeStartable());
        Assert.Empty(s.TakeStartable());
        s.Finish("a");
        Assert.Equal(["b"], s.TakeStartable());
    }

    [Fact]
    public void A_job_touching_two_disks_waits_for_either()
    {
        var s = new TransferScheduler<string>();
        Job(s, "a", "disk:0");
        Job(s, "b", "disk:1");
        s.TakeStartable();
        Job(s, "c", "disk:0", "disk:1");
        Assert.Empty(s.TakeStartable());
        s.Finish("a");
        Assert.Empty(s.TakeStartable());
        s.Finish("b");
        Assert.Equal(["c"], s.TakeStartable());
    }

    [Fact]
    public void A_job_with_unknown_disks_runs_alone()
    {
        var s = new TransferScheduler<string>();
        Job(s, "a", "disk:0");
        Job(s, "x", null!);
        Job(s, "b", "disk:1");
        Assert.Equal(["a"], s.TakeStartable());
        s.Finish("a");
        Assert.Equal(["x"], s.TakeStartable());
        Assert.Empty(s.TakeStartable());
        s.Finish("x");
        Assert.Equal(["b"], s.TakeStartable());
    }

    [Fact]
    public void Nothing_starts_next_to_a_running_unknown_job()
    {
        var s = new TransferScheduler<string>();
        Job(s, "x", null!);
        Assert.Equal(["x"], s.TakeStartable());
        Job(s, "a", "disk:0");
        Assert.Empty(s.TakeStartable());
        s.Finish("x");
        Assert.Equal(["a"], s.TakeStartable());
    }

    [Fact]
    public void An_empty_key_set_counts_as_unknown()
    {
        var s = new TransferScheduler<string>();
        Job(s, "a", "disk:0");
        s.Add("e");
        s.Resolve("e", []);
        Assert.Equal(["a"], s.TakeStartable());
        s.Finish("a");
        Assert.Equal(["e"], s.TakeStartable());
    }

    [Fact]
    public void A_later_job_does_not_overtake_an_earlier_one_waiting_on_the_same_disk()
    {
        var s = new TransferScheduler<string>();
        Job(s, "a", "disk:0");
        Job(s, "b", "disk:0", "disk:1");
        Job(s, "c", "disk:1");
        Job(s, "d", "disk:2");
        Assert.Equal(["a", "d"], s.TakeStartable());
        s.Finish("a");
        Assert.Equal(["b"], s.TakeStartable());
        s.Finish("b");
        Assert.Equal(["c"], s.TakeStartable());
    }

    [Fact]
    public void A_waiting_unknown_job_holds_back_the_jobs_behind_it()
    {
        var s = new TransferScheduler<string>();
        Job(s, "a", "disk:0");
        Job(s, "x", null!);
        Job(s, "b", "disk:1");
        s.TakeStartable();
        Assert.Equal(1, s.RunningCount);
        Assert.Equal(2, s.QueuedCount);
    }

    [Fact]
    public void A_job_that_is_not_resolved_yet_waits_and_holds_back_the_line()
    {
        var s = new TransferScheduler<string>();
        s.Add("a");
        Job(s, "b", "disk:1");
        Assert.Empty(s.TakeStartable());
        s.Resolve("a", Disks("disk:0"));
        Assert.Equal(["a", "b"], s.TakeStartable());
    }

    [Fact]
    public void Cancel_removes_a_queued_job_and_frees_the_line()
    {
        var s = new TransferScheduler<string>();
        Job(s, "a", "disk:0");
        Job(s, "b", "disk:0");
        Job(s, "c", "disk:0");
        s.TakeStartable();
        Assert.True(s.Cancel("b"));
        Assert.False(s.Cancel("b"));
        Assert.False(s.Cancel("a"));
        s.Finish("a");
        Assert.Equal(["c"], s.TakeStartable());
    }

    [Fact]
    public void Cancelling_a_waiting_unknown_job_releases_the_jobs_behind_it()
    {
        var s = new TransferScheduler<string>();
        Job(s, "a", "disk:0");
        Job(s, "x", null!);
        Job(s, "b", "disk:1");
        s.TakeStartable();
        s.Cancel("x");
        Assert.Equal(["b"], s.TakeStartable());
    }

    [Fact]
    public void Run_now_starts_a_waiting_job_next_to_the_running_one()
    {
        var s = new TransferScheduler<string>();
        Job(s, "a", "disk:0");
        Job(s, "b", "disk:0");
        s.TakeStartable();
        Assert.True(s.RunNow("b"));
        Assert.False(s.RunNow("b"));
        Assert.Equal(2, s.RunningCount);
        Assert.False(s.IsQueued("b"));
        Job(s, "c", "disk:0");
        s.Finish("a");
        Assert.Empty(s.TakeStartable());
        s.Finish("b");
        Assert.Equal(["c"], s.TakeStartable());
    }

    [Fact]
    public void Finishing_a_running_job_never_started_twice()
    {
        var s = new TransferScheduler<string>();
        Job(s, "a", "disk:0");
        Assert.Single(s.TakeStartable());
        Assert.Empty(s.TakeStartable());
        s.Finish("a");
        Assert.Equal(0, s.RunningCount);
        Assert.Equal(0, s.QueuedCount);
    }
}

public class DiskKeysTests
{
    private static readonly string SystemRoot = Path.GetPathRoot(Environment.SystemDirectory)!;

    [Fact]
    public void The_system_drive_has_a_disk_number_and_folders_on_it_share_it()
    {
        var key = DiskKeys.KeyOf(SystemRoot);
        Assert.NotNull(key);
        Assert.StartsWith("disk:", key);
        Assert.Equal(key, DiskKeys.KeyOf(Environment.SystemDirectory));
        Assert.Equal(key, DiskKeys.KeyOf(Path.GetTempPath()));
        Assert.Equal(key, DiskKeys.KeyOf(Path.Combine(SystemRoot, "no", "such", "folder")));
    }

    [Fact]
    public void The_key_ignores_case_and_a_trailing_slash()
    {
        var folder = Environment.SystemDirectory;
        Assert.Equal(DiskKeys.KeyOf(folder), DiskKeys.KeyOf(folder.ToUpperInvariant() + "\\"));
    }

    [Fact]
    public void Every_fixed_drive_that_answers_gets_a_key_and_drives_on_one_disk_share_it()
    {
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
        {
            var key = DiskKeys.KeyOf(drive.RootDirectory.FullName);
            if (key is not null) Assert.StartsWith("disk:", key);
        }
    }

    [Fact]
    public void Network_paths_key_by_host()
    {
        Assert.Equal("net:nas", DiskKeys.KeyOf(@"\\NAS\share\folder\file.txt"));
        Assert.Equal("net:nas", DiskKeys.KeyOf(@"\\nas\other"));
        Assert.Equal("net:nas", DiskKeys.KeyOf(@"\\?\UNC\Nas\share"));
        Assert.NotEqual(DiskKeys.KeyOf(@"\\nas\a"), DiskKeys.KeyOf(@"\\other\a"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("shell:RecycleBinFolder")]
    [InlineData("relative\\folder")]
    [InlineData(@"\\")]
    public void Places_that_are_not_drives_have_no_key(string path)
    {
        Assert.Null(DiskKeys.KeyOf(path));
    }

    [Fact]
    public void Resolve_gives_null_when_any_path_is_unknown()
    {
        Assert.Null(DiskKeys.Resolve([SystemRoot, null]));
        Assert.Null(DiskKeys.Resolve([SystemRoot, "shell:Foo"]));
        Assert.Null(DiskKeys.Resolve([]));
        var keys = DiskKeys.Resolve([SystemRoot, Environment.SystemDirectory, @"\\nas\x"]);
        Assert.NotNull(keys);
        Assert.Equal(2, keys.Count);
    }
}
