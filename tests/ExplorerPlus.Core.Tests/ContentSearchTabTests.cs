using System.Diagnostics;
using System.Windows.Threading;
using ExplorerPlus.App.ViewModels;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.Core.Tests;

public sealed class ContentSearchTabTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("epp-contenttab-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void A_second_search_typed_over_results_starts_by_itself()
    {
        File.WriteAllText(Path.Combine(_root, "a.txt"), "apple");
        File.WriteAllText(Path.Combine(_root, "g.txt"), "ground");
        var scope = ShellLocation.ResolveAsync(_root).GetAwaiter().GetResult()!;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try
            {
                using var tab = new TabViewModel();
                bool Shows(string name) => !tab.IsLoading && tab.Items.Select(i => i.Name).SequenceEqual([name]);
                _ = tab.NavigateAsync(scope);
                Pump(() => !tab.IsLoading && tab.Items.Count == 2);
                _ = tab.SearchAsync("content:apple");
                Pump(() => Shows("a.txt"));

                tab.FilterText = "content:ground";
                Assert.Single(tab.Items); // the old results stay until the new ones come
                Pump(() => Shows("g.txt"));
                Assert.Equal("content:ground", tab.FilterText);

                tab.FilterText = "";
                Pump(() => Shows("a.txt"));

                tab.FilterText = "content:ground";
                Pump(() => Shows("g.txt"));
                _ = tab.SearchAsync("content:ground");
                Assert.Equal("", tab.FilterText);
                _ = tab.GoBackAsync();
                Pump(() => Shows("a.txt"));
                _ = tab.GoBackAsync();
                Pump(() => !tab.IsLoading && tab.Items.Count == 2);
            }
            catch (Exception ex) { error = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(error);
    }

    private static void Pump(Func<bool> done)
    {
        var watch = Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(watch.Elapsed.TotalSeconds < 10, "timed out");
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Thread.Sleep(5);
        }
    }
}
