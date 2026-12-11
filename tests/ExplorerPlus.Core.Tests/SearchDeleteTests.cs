using System.Diagnostics;
using System.Windows.Threading;
using ExplorerPlus.App.Services;
using ExplorerPlus.App.ViewModels;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.Core.Tests;

public class SearchDeleteTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("epp-searchdel-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void Deleted_files_leave_search_results() => WithResults(3, (tab, tag) =>
    {
        Delete(tab, [$"{tag}1.txt"]);
        Assert.Equal([$"{tag}0.txt", $"{tag}2.txt"], tab.Items.Select(i => i.Name).Order());
    });

    // the shell sends one "everything changed" for a burst like this, and no single deletes
    [Fact]
    public void Many_files_deleted_at_once_leave_search_results() => WithResults(15, (tab, tag) =>
    {
        Delete(tab, Enumerable.Range(0, 12).Select(i => $"{tag}{i}.txt").ToList());
        Assert.Equal(["12", "13", "14"], tab.Items.Select(i => i.Name[tag.Length..^4]).Order());
    });

    [Fact]
    public void Deletes_the_app_reports_leave_search_results() => WithResults(3, (tab, tag) =>
    {
        // no shell event at all, only the app's own report
        var path = Path.Combine(_root, $"{tag}0.txt");
        File.Delete(path);
        DeletedPaths.Report([path]);
        Pump(() => tab.Items.Count == 2, 5);
        Assert.Equal([$"{tag}1.txt", $"{tag}2.txt"], tab.Items.Select(i => i.Name).Order());
    });

    private void Delete(TabViewModel tab, IReadOnlyList<string> names)
    {
        var pidls = names.Select(n => ShellNative.TryParse(Path.Combine(_root, n))!).ToList();
        var left = tab.Items.Count - names.Count;
        var delete = FileOperations.DeleteAsync(pidls, IntPtr.Zero, permanent: true, confirm: false);
        Pump(() => delete.IsCompleted && tab.Items.Count == left, 5);
    }

    private void WithResults(int count, Action<TabViewModel, string> test)
    {
        var tag = "q" + Guid.NewGuid().ToString("N")[..10];
        for (var i = 0; i < count; i++) File.WriteAllText(Path.Combine(_root, $"{tag}{i}.txt"), "x");
        var scope = ShellLocation.ResolveAsync(_root).GetAwaiter().GetResult()!;
        // only with an index service that answers for the temp folder
        if (!IndexSearch.CanSearchAsync(scope).GetAwaiter().GetResult()) return;

        Exception? error = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try
            {
                using var tab = new TabViewModel();
                // the service sees new files a moment later
                for (var wait = Stopwatch.StartNew(); tab.Items.Count < count && wait.Elapsed < TimeSpan.FromSeconds(10);)
                {
                    var load = tab.NavigateAsync(IndexSearch.Create(tag, scope));
                    Pump(() => load.IsCompleted, 5);
                    if (tab.Items.Count < count) Pump(() => false, 0.3);
                }
                Assert.Equal(count, tab.Items.Count);
                test(tab, tag);
            }
            catch (Exception ex) { error = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }

    private static void Pump(Func<bool> done, double seconds)
    {
        for (var sw = Stopwatch.StartNew(); !done() && sw.Elapsed < TimeSpan.FromSeconds(seconds);)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (s, _) =>
            {
                ((DispatcherTimer)s!).Stop();
                frame.Continue = false;
            }, Dispatcher.CurrentDispatcher);
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
    }
}
