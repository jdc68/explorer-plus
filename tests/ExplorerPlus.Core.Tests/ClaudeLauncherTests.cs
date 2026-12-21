using Microsoft.Win32;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.Core.Tests;

public class ClaudeLauncherTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("epp-claude-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void Claude_exe_is_found_before_claude_cmd()
    {
        var cmdDir = Directory.CreateDirectory(Path.Combine(_root, "npm")).FullName;
        File.WriteAllText(Path.Combine(cmdDir, "claude.cmd"), "");
        var exeDir = Directory.CreateDirectory(Path.Combine(_root, "native")).FullName;
        File.WriteAllText(Path.Combine(exeDir, "claude.exe"), "");

        Assert.Equal(Path.Combine(exeDir, "claude.exe"), ShellLauncher.FindClaudeIn([cmdDir, exeDir]));
    }

    [Fact]
    public void Claude_cmd_is_found_when_there_is_no_exe()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "npm2")).FullName;
        File.WriteAllText(Path.Combine(dir, "claude.cmd"), "");

        Assert.Equal(Path.Combine(dir, "claude.cmd"), ShellLauncher.FindClaudeIn([dir]));
    }

    [Fact]
    public void Claude_is_not_found_when_it_is_missing() => Assert.Null(ShellLauncher.FindClaudeIn([_root]));

    [Fact]
    public void Path_entries_are_trimmed_and_broken_ones_are_skipped()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "ok")).FullName;
        File.WriteAllText(Path.Combine(dir, "claude.exe"), "");

        Assert.Equal(Path.Combine(dir, "claude.exe"), ShellLauncher.FindClaudeIn([dir + "  ", @"C:\|broken"]));
    }

    [Fact]
    public async Task Launch_throws_when_claude_is_not_installed() =>
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await ShellLauncher.OpenClaudeAsync(_root, null, IntPtr.Zero));

    [Theory]
    [InlineData(@"C:\Users\denis", @"C:\Users\denis\.")]
    [InlineData(@"C:\Users\denis\", @"C:\Users\denis\.")]
    [InlineData(@"E:\", @"E:\.")]
    [InlineData(@"C:\My Projects", @"C:\My Projects\.")]
    [InlineData(@"C:\папка и проект", @"C:\папка и проект\.")]
    public void Wt_arguments_quote_the_folder_with_the_trailing_dot(string directory, string expected) =>
        Assert.Equal($"-d \"{expected}\" powershell.exe -NoLogo -NoExit -Command \"& 'C:\\claude.exe'\"", ShellLauncher.ClaudeWtArguments(directory, @"C:\claude.exe"));

    [Fact]
    public void PowerShell_command_runs_the_full_claude_path() =>
        Assert.Equal(@"-NoLogo -NoExit -Command ""& 'C:\Users\denis\.local\bin\claude.exe'""",
            ShellLauncher.ClaudePowerShellArguments(@"C:\Users\denis\.local\bin\claude.exe"));

    [Fact]
    public void PowerShell_command_escapes_single_quotes_in_the_claude_path() =>
        Assert.Equal(@"-NoLogo -NoExit -Command ""& 'C:\claude''s.exe'""",
            ShellLauncher.ClaudePowerShellArguments(@"C:\claude's.exe"));

    [Fact]
    public void Wt_arguments_run_an_npm_cmd_from_powershell_and_escape_semicolons() =>
        Assert.Equal(@"-d ""C:\work\."" powershell.exe -NoLogo -NoExit -Command ""& 'C:\n\;pm\claude.cmd'""",
            ShellLauncher.ClaudeWtArguments(@"C:\work", @"C:\n;pm\claude.cmd"));

    [Fact]
    public void PowerShell_command_starts_remote_control() =>
        Assert.Equal(@"-NoLogo -NoExit -Command ""& 'C:\claude.exe' remote-control""",
            ShellLauncher.ClaudePowerShellArguments(@"C:\claude.exe", remoteControl: true));

    [Fact]
    public void Wt_arguments_start_remote_control_in_powershell() =>
        Assert.Equal(@"-d ""C:\work\."" powershell.exe -NoLogo -NoExit -Command ""& 'C:\claude.exe' remote-control""",
            ShellLauncher.ClaudeWtArguments(@"C:\work", @"C:\claude.exe", remoteControl: true));

    [Fact]
    public void Wt_folder_escapes_semicolons() =>
        Assert.Equal("\"C:\\a\\;b\\.\"", ShellLauncher.WtFolderArgument(@"C:\a;b\"));

    [Fact]
    public void Quoted_path_entries_are_found()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "quoted")).FullName;
        File.WriteAllText(Path.Combine(dir, "claude.exe"), "");

        Assert.Equal(Path.Combine(dir, "claude.exe"), ShellLauncher.FindClaudeIn([$"\"{dir}\""]));
    }

    [Fact]
    public void Registry_path_dirs_reads_the_machine_path_before_the_user_path()
    {
        var expected = new List<string>();
        foreach (var (hive, subKey) in new[]
        {
            (Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment"),
            (Registry.CurrentUser, "Environment"),
        })
        {
            using var key = hive.OpenSubKey(subKey);
            if (key?.GetValue("Path") is string value)
                expected.AddRange(value.Split(';', StringSplitOptions.RemoveEmptyEntries));
        }

        Assert.Equal(expected.Select(Environment.ExpandEnvironmentVariables), ShellLauncher.RegistryPathDirs());
    }
}