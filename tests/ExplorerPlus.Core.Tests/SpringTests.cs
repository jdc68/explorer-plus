using System.IO;
using System.Windows.Threading;
using ExplorerPlus.App.Services;
using ExplorerPlus.App.ViewModels;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.Core.Tests;

public sealed class SpringTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("spring").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void Staying_on_a_target_keeps_the_countdown_and_moving_restarts_it()
    {
        var s = new SpringState();
        Assert.True(s.Over("a", null, 0, 0));
        Assert.False(s.Over("a", null, 50, 0));
        Assert.True(s.Over("b", null, 60, 0));
        Assert.True(s.IsCounting);
        Assert.True(s.Over(null, null, 90, 0));
        Assert.False(s.IsCounting);
    }

    [Fact]
    public void Leaving_a_target_never_opens_it()
    {
        var s = new SpringState();
        var opened = 0;
        s.Over("a", () => opened++, 0, 0);
        s.Over(null, null, 90, 0);
        s.Fire(90, 0);
        s.Over("a", () => opened++, 0, 0);
        s.End(keep: false);
        s.Fire(0, 0);
        Assert.Equal(0, opened);
    }

    [Fact]
    public void A_still_pointer_does_not_open_what_appears_under_it()
    {
        var s = new SpringState();
        var opened = "";
        s.Over("a", () => opened += "a", 100, 100);
        s.Fire(100, 100);
        Assert.False(s.Over("b", () => opened += "b", 100 + SpringState.Slack, 100));
        Assert.False(s.IsCounting);
        Assert.True(s.Over("b", () => opened += "b", 101 + SpringState.Slack, 100));
        s.Fire(110, 100);
        Assert.Equal("ab", opened);
    }

    [Fact]
    public void Cancel_puts_back_in_reverse_with_the_first_state_of_each()
    {
        var s = new SpringState();
        var log = "";
        s.Remember("tab", () => log += "1");
        s.Remember("front", () => log += "2");
        s.Remember("tab", () => log += "3");
        var session = s.Session;
        s.End(keep: false);
        s.End(keep: false);
        Assert.Equal("21", log);
        Assert.NotEqual(session, s.Session);
    }

    [Fact]
    public void After_a_drop_everything_stays()
    {
        var s = new SpringState();
        var undone = false;
        s.Remember("tab", () => undone = true);
        s.End(keep: true);
        s.End(keep: false); // the end of the drag itself
        Assert.False(undone);
    }

    [Theory]
    [InlineData(300, 100, 0)]   // the middle
    [InlineData(5, 0, 0)]       // already at the top
    [InlineData(595, 1000, 0)]  // already at the bottom
    [InlineData(5, 100, -1)]
    [InlineData(-10, 100, -1)]  // over the column header
    [InlineData(595, 100, 1)]
    public void Scrolls_only_near_an_edge_with_more_behind_it(double at, double offset, int direction) =>
        Assert.Equal(direction, Math.Sign(EdgeScroll.Speed(at, 600, offset, 1000)));

    [Fact]
    public void Scrolls_faster_closer_to_the_edge() =>
        Assert.True(EdgeScroll.Speed(598, 600, 0, 1000) > EdgeScroll.Speed(565, 600, 0, 1000));

    [Fact]
    public void A_tab_returns_to_its_place_with_its_history_filter_and_selection()
    {
        var one = Directory.CreateDirectory(Path.Combine(_root, "one")).FullName;
        Directory.CreateDirectory(Path.Combine(one, "two"));
        File.WriteAllText(Path.Combine(one, "file.txt"), "");
        ShellLocation At(string path) => ShellLocation.ResolveAsync(path).GetAwaiter().GetResult()!;
        var (root, first, second) = (At(_root), At(one), At(Path.Combine(one, "two")));

        Exception? error = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try
            {
                using var tab = new TabViewModel();
                Run(tab.NavigateAsync(root));
                Run(tab.NavigateAsync(second));
                Run(tab.NavigateAsync(first));
                Run(tab.GoBackAsync());
                Run(tab.GoBackAsync());
                Run(tab.GoForwardAsync());
                Run(tab.GoForwardAsync());
                Run(tab.GoBackAsync());
                Run(tab.GoForwardAsync());
                tab.SelectedItems = tab.Items.Where(i => i.Name == "file.txt").ToList();
                var place = tab.MarkPlace()!;

                Run(tab.GoBackAsync());
                Run(tab.NavigateAsync(root));
                IReadOnlyList<ItemViewModel> selected = [];
                double? scrolled = null;
                tab.SelectionRequested += items => selected = items;
                tab.ScrollToOffsetRequested += offset => scrolled = offset;
                Run(tab.ReturnToAsync(place with { Scroll = 12 }));

                Assert.Same(first, tab.Location);
                Assert.Equal([root, second], tab.BackHistory);
                Assert.Empty(tab.ForwardHistory);
                Assert.Equal("file.txt", Assert.Single(selected).Name);
                Assert.Equal(12, scrolled);

                var filtered = place with { FilterText = "file", Forward = [second] };
                Run(tab.NavigateAsync(root));
                Run(tab.ReturnToAsync(filtered));
                Assert.Equal("file", tab.FilterText);
                Assert.Equal("file.txt", Assert.Single(tab.Items).Name);
                Assert.True(tab.CanGoForward);
            }
            catch (Exception ex) { error = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }

    [Fact]
    public void A_load_left_behind_does_not_overwrite_the_next_folder()
    {
        var slow = Directory.CreateDirectory(Path.Combine(_root, "slow")).FullName;
        var next = Directory.CreateDirectory(Path.Combine(_root, "next")).FullName;
        File.WriteAllText(Path.Combine(slow, "old.txt"), "");
        File.WriteAllText(Path.Combine(next, "new.txt"), "");
        var from = ShellLocation.ResolveAsync(slow).GetAwaiter().GetResult()!;
        var to = ShellLocation.ResolveAsync(next).GetAwaiter().GetResult()!;

        Exception? error = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            try
            {
                using var tab = new TabViewModel();
                Task? first = null, second = null;
                // the first load's rows wait in the queue behind everything the second one does
                Run(dispatcher.InvokeAsync(() =>
                {
                    first = tab.NavigateAsync(from);
                    Thread.Sleep(200);
                    dispatcher.InvokeAsync(() =>
                    {
                        second = tab.NavigateAsync(to);
                        Thread.Sleep(200);
                    }, DispatcherPriority.Normal);
                }, DispatcherPriority.Background).Task);
                while (second is null) Run(Task.Delay(10));
                Run(second);
                Run(first!);
                Assert.Equal("new.txt", Assert.Single(tab.Items).Name);
            }
            catch (Exception ex) { error = ex; }
            finally { dispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }

    private static void Run(Task task)
    {
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => frame.Continue = false, TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }
}
