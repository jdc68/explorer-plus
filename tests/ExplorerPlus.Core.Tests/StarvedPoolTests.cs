using System.Diagnostics;
using System.Windows.Threading;
using ExplorerPlus.App.ViewModels;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.Core.Tests;

[CollectionDefinition(nameof(StarvedPoolTests), DisableParallelization = true)]
public class StarvedPoolCollection;

[Collection(nameof(StarvedPoolTests))]
public class StarvedPoolTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("epp-starved-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void Folder_loads_finish_while_the_thread_pool_is_busy()
    {
        // above 3,000 items, so the view is computed off the UI thread as well
        for (var i = 0; i < 3200; i++) File.WriteAllBytes(Path.Combine(_root, $"f{i}.dat"), []);
        var location = ShellLocation.ResolveAsync(_root).GetAwaiter().GetResult()!;

        Exception? error = null;
        var thread = new Thread(() =>
        {
            using var release = new ManualResetEventSlim();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try
            {
                using var tab = new TabViewModel();
                var blockers = ThreadPool.ThreadCount + 256;
                for (var i = 0; i < blockers; i++) ThreadPool.UnsafeQueueUserWorkItem(_ => release.Wait(), null);

                var load = tab.NavigateAsync(location);
                var until = Stopwatch.StartNew();
                while (!load.IsCompleted && until.Elapsed < TimeSpan.FromSeconds(5)) Pump();
                var state = $"{tab.Items.Count} items, loading {tab.IsLoading}";
                release.Set();

                Assert.True(load.IsCompleted, "the load waited for the thread pool: " + state);
                load.GetAwaiter().GetResult();
                Assert.Equal(3200, tab.Items.Count);
                Assert.False(tab.IsLoading);
            }
            catch (Exception ex) { error = ex; }
            finally
            {
                release.Set();
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(20), DispatcherPriority.Background, (s, _) =>
        {
            ((DispatcherTimer)s!).Stop();
            frame.Continue = false;
        }, Dispatcher.CurrentDispatcher);
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
}
