using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ExplorerPlus.App.Services;
using ExplorerPlus.App.ViewModels;
using ExplorerPlus.App.Views;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.Core.Tests;

// tabs on several test threads would share one ShellChangeWatcher, and it answers on the thread that made it
[CollectionDefinition(nameof(TreeViewTests), DisableParallelization = true)]
[Collection(nameof(TreeViewTests))]
public sealed class TreeViewTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tree").FullName;
    private readonly bool _before = AppSettings.Current.ExpandFolders;

    public TreeViewTests()
    {
        AppSettings.Current.ExpandFolders = true;
        Make("a\\x.txt", "a\\y10.txt", "a\\y2.txt", "a\\deep\\d.txt", "b\\z.txt", "file.txt");
    }

    public void Dispose()
    {
        AppSettings.Current.ExpandFolders = _before;
        Directory.Delete(_root, true);
    }

    [Fact]
    public void Expanded_folders_are_sorted_level_by_level() => WithTab(tab =>
    {
        Assert.True(tab.IsTree);
        Expand(tab, "a");
        Assert.Equal("a|-deep|-x.txt|-y2.txt|-y10.txt|b|file.txt", Shown(tab));
        Assert.StartsWith("3 items", tab.ItemCountText);
        Expand(tab, "deep");
        Assert.Equal("a|-deep|--d.txt|-x.txt|-y2.txt|-y10.txt|b|file.txt", Shown(tab));
        tab.SortBy("Name", ascending: false);
        Assert.Equal("file.txt|b|a|-y10.txt|-y2.txt|-x.txt|-deep|--d.txt", Shown(tab));

        Wait(tab.CollapseAsync(Row(tab, "a")));
        Assert.Equal("file.txt|b|a", Shown(tab));
        Expand(tab, "a");
        Assert.DoesNotContain("--", Shown(tab)); // what was open inside is forgotten
    });

    [Fact]
    public void Filtering_shows_the_plain_list_and_clearing_it_the_tree() => WithTab(tab =>
    {
        Expand(tab, "a");
        var tree = Shown(tab);
        tab.FilterText = "deep";
        Assert.False(tab.IsTree);
        Assert.Equal("", Shown(tab));
        tab.FilterText = "";
        Assert.True(tab.IsTree);
        Assert.Equal(tree, Shown(tab));
    });

    [Fact]
    public void A_folder_arrives_from_the_side_it_was_reached_from() => WithTab(tab =>
    {
        var seen = new List<TabViewModel.Arrival>();
        tab.Arrived += seen.Add;
        void Step(Func<Task> go, TabViewModel.Arrival expected)
        {
            seen.Clear();
            Wait(Task.Delay(350));
            Wait(go());
            Assert.Equal([expected], seen);
        }
        Step(() => Navigate(tab, Path.Combine(_root, "a")), TabViewModel.Arrival.Deeper);
        Step(tab.GoBackAsync, TabViewModel.Arrival.Back);
        Step(tab.GoForwardAsync, TabViewModel.Arrival.Deeper);
        Step(tab.GoUpAsync, TabViewModel.Arrival.Up);
        Step(tab.GoBackAsync, TabViewModel.Arrival.Back);
        PumpUntil(() => tab.Breadcrumb.Count > 1 && tab.Breadcrumb[^1].Location.IsSameAs(tab.Location));
        Step(() => Navigate(tab, _root), TabViewModel.Arrival.Up); // a click in the address bar

        seen.Clear();
        Wait(tab.RefreshAsync());
        Assert.Empty(seen);
        Wait(tab.GoBackAsync());
        Wait(tab.GoForwardAsync());
        Assert.Equal(TabViewModel.Arrival.None, seen[^1]); // too fast to follow
    });

    private static async Task Navigate(TabViewModel tab, string path) => await tab.NavigateAsync((await ShellLocation.ResolveAsync(path))!);

    [Fact]
    public void Leaving_details_grouping_or_the_folder_forgets_what_was_open() => WithTab(tab =>
    {
        Expand(tab, "a");
        tab.SetViewMode(ViewMode.LargeIcons);
        Assert.False(tab.IsTree);
        Assert.Equal("a|b|file.txt", Shown(tab));
        tab.SetViewMode(ViewMode.Details);
        Assert.Equal("a|b|file.txt", Shown(tab));

        Expand(tab, "a");
        tab.SetGroupBy(ColumnCatalog.Type);
        Assert.False(tab.IsTree);
        Assert.Equal(3, tab.Items.Count);
        tab.SetGroupBy(null);

        Expand(tab, "a");
        Go(tab, Path.Combine(_root, "b"));
        Go(tab, _root);
        Assert.Equal("a|b|file.txt", Shown(tab));

        Expand(tab, "a");
        AppSettings.Current.ExpandFolders = false;
        tab.OnSettingsChanged();
        Assert.Equal("a|b|file.txt", Shown(tab));
    });

    [Fact]
    public void A_refresh_reads_every_open_folder_again_and_keeps_the_selection() => WithTab(tab =>
    {
        Expand(tab, "a");
        Expand(tab, "deep");
        IReadOnlyList<ItemViewModel> selected = [];
        tab.SelectionRequested += items => selected = items;
        tab.SelectedItems = [Row(tab, "d.txt")];
        Make("a\\deep\\new.txt");
        Directory.Delete(Path.Combine(_root, "b"), true);
        Wait(tab.RefreshAsync());
        Assert.Equal("a|-deep|--d.txt|--new.txt|-x.txt|-y2.txt|-y10.txt|file.txt", Shown(tab));
        Assert.Same(Row(tab, "d.txt"), Assert.Single(selected));

        Directory.Delete(Path.Combine(_root, "a"), true);
        Wait(tab.RefreshAsync());
        Assert.Equal("file.txt", Shown(tab));
    });

    [Fact]
    public void Changes_on_the_disk_reach_open_folders() => WithTab(tab =>
    {
        Expand(tab, "a");
        Expand(tab, "deep");
        Make("a\\deep\\e.txt", "a\\m.txt");
        PumpUntil(() => Shown(tab).Contains("--e.txt") && Shown(tab).Contains("|-m.txt"));
        File.Delete(Path.Combine(_root, "a", "x.txt"));
        PumpUntil(() => !Shown(tab).Contains("x.txt|-y"));
        Directory.Move(Path.Combine(_root, "a"), Path.Combine(_root, "c"));
        PumpUntil(() => Shown(tab) == "b|c|-deep|--d.txt|--e.txt|-m.txt|-y2.txt|-y10.txt|file.txt");
        Assert.Equal(Path.Combine(_root, "c", "deep", "d.txt"), Row(tab, "d.txt").Entry.Path, ignoreCase: true);
        Directory.Delete(Path.Combine(_root, "c"), true);
        PumpUntil(() => Shown(tab) == "b|file.txt");
    });

    [Fact]
    public void A_renamed_row_inside_stays_selected() => WithTab(tab =>
    {
        Expand(tab, "a");
        IReadOnlyList<ItemViewModel> selected = [];
        tab.SelectionRequested += items => selected = items;
        tab.SelectedItems = [Row(tab, "x.txt")];
        File.Move(Path.Combine(_root, "a", "x.txt"), Path.Combine(_root, "a", "z.txt"));
        PumpUntil(() => selected.Count > 0);
        Assert.Same(Row(tab, "z.txt"), Assert.Single(selected));
    });

    [Fact]
    public void A_folder_too_big_for_the_list_stays_closed() => WithTab(tab =>
    {
        var limit = TabViewModel.MaxTreeRows;
        string? notice = null;
        tab.Notice += text => notice = text;
        try
        {
            TabViewModel.MaxTreeRows = 4;
            Expand(tab, "a");
            Expand(tab, "b");
        }
        finally { TabViewModel.MaxTreeRows = limit; }
        Assert.Contains("too many", notice);
        Assert.False(Row(tab, "b").IsExpanded);
        Assert.Equal("a|-deep|-x.txt|-y2.txt|-y10.txt|b|file.txt", Shown(tab));
    });

    [Fact]
    public void Collapsing_around_the_selection_selects_the_folder() => WithTab(tab =>
    {
        IReadOnlyList<ItemViewModel> selected = [];
        tab.SelectionRequested += items => selected = items;
        Expand(tab, "a");
        tab.SelectedItems = [Row(tab, "x.txt"), Row(tab, "file.txt")];
        Wait(tab.CollapseAsync(Row(tab, "a")));
        Assert.Equal(["a", "file.txt"], selected.Select(i => i.Name).Order());
    });

    [Fact]
    public void A_folder_stands_for_the_rows_inside_it() => WithTab(tab =>
    {
        Expand(tab, "a");
        Expand(tab, "deep");
        var picked = new[] { "d.txt", "a", "x.txt", "file.txt" }.Select(n => Row(tab, n)).ToList();
        Assert.Equal(["a", "file.txt"], ItemViewModel.Outermost(picked).Select(i => i.Name));
        Assert.Equal(["d.txt", "x.txt"], ItemViewModel.Outermost([picked[0], picked[2]]).Select(i => i.Name));
    });

    [Fact]
    public void A_plain_list_has_no_tree_with_the_setting_off()
    {
        AppSettings.Current.ExpandFolders = false;
        WithTab(tab =>
        {
            Assert.False(tab.IsTree);
            Expand(tab, "a");
            Assert.Equal("a|b|file.txt", Shown(tab));
        });
    }

    [Theory]
    [InlineData(ScrollUnit.Item)]
    [InlineData(ScrollUnit.Pixel)]
    public void Rows_coming_and_going_above_do_not_move_the_list(ScrollUnit unit)
    {
        Make([.. Enumerable.Range(0, 60).Select(i => $"b\\n{i:00}.txt"), .. Enumerable.Range(0, 200).Select(i => $"row{i:000}.txt")]);
        WithTab(tab =>
        {
            var list = new FileListView { DataContext = tab, ItemsSource = tab.Items, View = new GridView { Columns = { new GridViewColumn { DisplayMemberBinding = new System.Windows.Data.Binding("Name") } } } };
            VirtualizingPanel.SetIsVirtualizing(list, true);
            VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
            VirtualizingPanel.SetScrollUnit(list, unit);
            var window = new Window { Content = list, Width = 400, Height = 400, Left = -20000, Top = -20000, ShowInTaskbar = false, ShowActivated = false };
            window.Show();
            try
            {
                Pump();
                tab.HoldScroll = () => ScrollHold.Take(list);
                var sv = Find<ScrollViewer>(list)!;
                var row = unit == ScrollUnit.Item ? 1 : Find<ListViewItem>(sv)!.ActualHeight;
                sv.ScrollToVerticalOffset(100 * row);
                Pump();
                string Top() => tab.Items[(int)Math.Round(sv.VerticalOffset / row)].Name;
                var top = Top();
                Expand(tab, "b");
                Pump();
                Assert.Equal(top, Top());
                Make("b\\n00a.txt");
                PumpUntil(() => Shown(tab).Contains("n00a"));
                Pump();
                Assert.Equal(top, Top());
                Wait(tab.RefreshAsync());
                Pump();
                Assert.Equal(top, Top());
                Wait(tab.CollapseAsync(Row(tab, "b")));
                Pump();
                Assert.Equal(top, Top());
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Screen_readers_can_expand_a_folder() => WithTab(tab =>
    {
        var list = new FileListView { DataContext = tab, ItemsSource = tab.Items, View = new GridView { Columns = { new GridViewColumn { DisplayMemberBinding = new System.Windows.Data.Binding("Name") } } } };
        var window = new Window { Content = list, Width = 400, Height = 400, Left = -20000, Top = -20000, ShowInTaskbar = false, ShowActivated = false };
        window.Show();
        try
        {
            Pump();
            AutomationPeer Peer(string name)
            {
                var peer = UIElementAutomationPeer.CreatePeerForElement(list);
                peer.ResetChildrenCache();
                return peer.GetChildren().OfType<ItemAutomationPeer>().Single(p => ((ItemViewModel)p.Item).Name == name);
            }
            Assert.Null(Peer("file.txt").GetPattern(PatternInterface.ExpandCollapse));
            var folder = (IExpandCollapseProvider)Peer("a").GetPattern(PatternInterface.ExpandCollapse);
            Assert.Equal(ExpandCollapseState.Collapsed, folder.ExpandCollapseState);
            folder.Expand();
            PumpUntil(() => Shown(tab).Contains("-x.txt"));
            Pump();
            Assert.Equal(ExpandCollapseState.Expanded, folder.ExpandCollapseState);
            Assert.Equal("Level 2", Peer("x.txt").GetItemStatus());
            folder.Collapse();
            PumpUntil(() => Shown(tab) == "a|b|file.txt");
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Rows_slide_to_their_new_places_and_come_to_rest() => WithMotion(ViewMode.Details, (tab, list, motion) =>
    {
        double Shift(string name) => RowOf(list, tab, name).RenderTransform is TranslateTransform t ? t.Y : 0;
        var height = RowOf(list, tab, "b").ActualHeight;

        Expand(tab, "a");
        list.UpdateLayout();
        Assert.InRange(Shift("b"), -4 * height - 0.1, -2 * height); // a frame or two may have run
        Assert.Equal(0, Shift("a"));
        Assert.InRange(RowOf(list, tab, "x.txt").Opacity, 0, 0.5);
        PumpUntil(() => !motion.IsRunning);
        Assert.Equal(0, Shift("b"));
        Assert.Equal(1, RowOf(list, tab, "x.txt").Opacity);

        Wait(tab.CollapseAsync(Row(tab, "a")));
        list.UpdateLayout();
        Assert.InRange(Shift("b"), 2 * height, 4 * height + 0.1);
        motion.Stop();
        Assert.Equal(0, Shift("b"));

        tab.SortBy("Name", ascending: false);
        list.UpdateLayout();
        Assert.True(motion.IsRunning);
        motion.Stop();

        // typing a filter and opening a folder show the result at once
        tab.FilterText = "b";
        list.UpdateLayout();
        Assert.False(motion.IsRunning);
        tab.FilterText = "";
        list.UpdateLayout();
        Assert.False(motion.IsRunning);
        Go(tab, Path.Combine(_root, "a"));
        list.UpdateLayout();
        Assert.False(motion.IsRunning);
    });

    [Fact]
    public void Icons_slide_when_the_list_gets_narrower_but_not_when_it_opens() => WithMotion(ViewMode.SmallIcons, (tab, list, motion) =>
    {
        Assert.False(motion.IsRunning);
        list.Width = 250;
        list.UpdateLayout();
        Assert.True(motion.IsRunning);
        var shift = (TranslateTransform)RowOf(list, tab, "file.txt").RenderTransform;
        Assert.Equal(200, shift.X, 1);
        Assert.Equal(-30, shift.Y, 1);
        PumpUntil(() => !motion.IsRunning);
        Assert.Equal(0, shift.X);
    });

    private void WithMotion(ViewMode mode, Action<TabViewModel, FileListView, ListMotion> test) => WithTab(tab =>
    {
        var icons = mode != ViewMode.Details;
        var panel = new FrameworkElementFactory(icons ? typeof(VirtualizingWrapPanel) : typeof(VirtualizingStackPanel));
        if (icons)
        {
            panel.SetValue(VirtualizingWrapPanel.ItemWidthProperty, 100.0);
            panel.SetValue(VirtualizingWrapPanel.ItemHeightProperty, 30.0);
        }
        var list = new FileListView { ItemsSource = tab.Items, DisplayMemberPath = "Name", ItemsPanel = new ItemsPanelTemplate(panel), Width = 380 };
        var motion = new ListMotion(list);
        tab.ItemsChanging = () => motion.BeforeChange();
        list.AddHandler(VirtualizingWrapPanel.ReflowingEvent, new RoutedEventHandler((_, _) => motion.BeforeChange(resized: true)));
        var window = new Window { Content = list, Width = 500, Height = 500, Left = -20000, Top = -20000, ShowInTaskbar = false, ShowActivated = false };
        window.Show();
        try
        {
            Pump();
            test(tab, list, motion);
        }
        finally { window.Close(); }
    });

    private static ListViewItem RowOf(ListView list, TabViewModel tab, string name) =>
        (ListViewItem)list.ItemContainerGenerator.ContainerFromItem(Row(tab, name));

    private void Make(params string[] files)
    {
        foreach (var f in files)
        {
            var path = Path.Combine(_root, f);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "");
        }
    }

    private static string Shown(TabViewModel tab) => string.Join("|", tab.Items.Select(i => new string('-', i.Depth) + i.Name));

    private static ItemViewModel Row(TabViewModel tab, string name) => tab.Items.First(i => i.Name == name);

    private static void Expand(TabViewModel tab, string name) => Wait(tab.ExpandAsync(Row(tab, name)));

    private static void Go(TabViewModel tab, string path)
    {
        var at = ShellLocation.ResolveAsync(path);
        Wait(at);
        Wait(tab.NavigateAsync(at.Result!));
    }

    private void WithTab(Action<TabViewModel> test)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try
            {
                using var tab = new TabViewModel();
                Go(tab, _root);
                test(tab);
            }
            catch (Exception ex) { error = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }

    private static void Wait(Task task)
    {
        PumpUntil(() => task.IsCompleted);
        task.GetAwaiter().GetResult();
    }

    private static void PumpUntil(Func<bool> done)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < until, "timed out");
            Pump();
            Thread.Sleep(5);
        }
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static T? Find<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if ((child as T ?? Find<T>(child)) is { } hit) return hit;
        }
        return null;
    }
}
