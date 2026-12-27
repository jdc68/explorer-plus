using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ExplorerPlus.App.Infrastructure;
using ExplorerPlus.App.Services;
using ExplorerPlus.App.ViewModels;
using ExplorerPlus.App.Views;
using ExplorerPlus.Core.Shell;

namespace ExplorerPlus.Core.Tests;

public class ViewTests
{
    private static FolderEntry AFile(string name) => new() { Name = name, DisplayName = name, TypeName = "File" };
    private static FolderEntry Folder(string name) => new() { Name = name, DisplayName = name, TypeName = "File folder", IsFolder = true };

    private static FolderContent Classify(params FolderEntry[] entries) => ContentViewRules.Classify(entries, ContentViewRules.Defaults());

    [Fact]
    public void Videos_with_some_folders_open_as_videos()
    {
        var entries = Enumerable.Range(0, 11).Select(i => Folder($"f{i}"))
            .Concat(Enumerable.Range(0, 600).Select(i => AFile($"clip {i}.mp4")))
            .Concat([AFile("notes.txt"), AFile("cover.jpg")]).ToArray();
        Assert.Equal(FolderContent.Videos, Classify(entries));
    }

    [Fact]
    public void Pictures_and_a_few_clips_count_together()
    {
        var entries = Enumerable.Range(0, 5).Select(i => AFile($"p{i}.jpg"))
            .Concat(Enumerable.Range(0, 2).Select(i => AFile($"v{i}.mov")))
            .Concat([AFile("a.txt"), AFile("b.txt")]).ToArray();
        Assert.Equal(FolderContent.Pictures, Classify(entries));
    }

    [Fact]
    public void A_sidebar_row_takes_and_loses_the_drop_mark() => RunSta(() =>
    {
        var item = new TreeViewItem { Header = "Downloads", ItemsSource = new[] { "child" } };
        var window = new Window { Content = new TreeView { Items = { item } }, Width = 400, Height = 400, Left = -20000, Top = -20000, ShowInTaskbar = false, ShowActivated = false };
        window.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/PresentationFramework.Fluent;component/Themes/Fluent.Dark.xaml"),
        });
        window.Show();
        try
        {
            window.UpdateLayout();
            var row = (Grid)((Border)item.Template.FindName("Border", item)).Child;
            var before = row.Children.Count;
            DropMark.SetIsOn(item, true);
            window.UpdateLayout();
            Assert.Equal(before + 1, row.Children.Count);
            var mark = (Border)row.Children[before];
            Assert.Equal(row.ActualWidth, mark.ActualWidth, 1);
            Assert.Same(window.FindResource("AccentFillColorDefaultBrush"), mark.BorderBrush);
            DropMark.SetIsOn(item, false);
            Assert.Equal(before, row.Children.Count);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Mixed_and_folder_only_folders_get_the_general_view()
    {
        Assert.Equal(FolderContent.General, Classify(AFile("a.mp3"), AFile("b.pdf"), AFile("c.jpg"), AFile("d.exe"), AFile("e.zip")));
        Assert.Equal(FolderContent.General, Classify(Folder("a"), Folder("b"), Folder("c"), AFile("x.jpg")));
        Assert.Equal(FolderContent.General, Classify());
    }

    [Fact]
    public void Code_folders_are_documents_and_ts_is_not_video()
    {
        Assert.Equal(FolderContent.Documents, Classify(AFile("a.ts"), AFile("b.tsx"), AFile("c.json"), AFile("d.md")));
        Assert.Equal(FolderContent.Music, Classify(AFile("1.flac"), AFile("2.flac"), AFile("3.flac"), AFile("cover.jpg")));
    }

    [Fact]
    public void Rules_from_settings_decide_extensions_and_view()
    {
        var rules = ContentViewRules.Complete(
        [
            new ViewRule { Content = FolderContent.Music, View = ViewMode.List, Extensions = [".XYZ", "*.abc", "abc"] },
        ]);
        Assert.Equal(ContentViewRules.Kinds.Length, rules.Count);
        var music = rules.Single(r => r.Content == FolderContent.Music);
        Assert.Equal(["xyz", "abc"], music.Extensions);
        Assert.Equal(FolderContent.Music, ContentViewRules.Classify([AFile("a.xyz"), AFile("b.abc"), AFile("c.abc")], rules));
        Assert.Equal(ViewMode.List, ContentViewRules.ModeFor(FolderContent.Music, rules));
        Assert.Equal(ViewMode.LargeIcons, ContentViewRules.ModeFor(FolderContent.Videos, rules));
    }

    [Fact]
    public void Music_and_picture_folders_get_their_columns()
    {
        var music = ColumnCatalog.DefaultFor(FolderContent.Music, LocationKind.Folder);
        Assert.Equal([ColumnCatalog.Name, "System.Media.Duration", ColumnCatalog.Modified, ColumnCatalog.Type, ColumnCatalog.Size], music);
        foreach (var dropped in new[] { "System.Music.TrackNumber", "System.Title", "System.Music.Artist", "System.Music.AlbumTitle" })
            Assert.NotNull(ColumnCatalog.Get(dropped)); // still in the column picker

        var pictures = ColumnCatalog.DefaultFor(FolderContent.Pictures, LocationKind.Folder);
        Assert.Contains(ColumnCatalog.PictureDate, pictures);
        Assert.DoesNotContain(ColumnCatalog.DateTaken, pictures);
        Assert.Equal("Date", ColumnCatalog.Get(ColumnCatalog.PictureDate)!.Header);
    }

    [Fact]
    public void Columns_saved_by_a_resize_follow_the_new_defaults()
    {
        var resized = new FolderViewState
        {
            Columns = ["Name", "System.Music.TrackNumber", "System.Title|73", "System.Music.Artist|167", "System.Music.AlbumTitle|84", "System.Media.Duration", "Size"],
        };
        FolderViewStore.ForgetOldDefaultColumns(resized);
        Assert.Null(resized.Columns);
        Assert.Equal(73, resized.Widths!["System.Title"]);

        var chosen = new FolderViewState { Columns = ["Name", "System.Music.Artist", "Size|90"] };
        FolderViewStore.ForgetOldDefaultColumns(chosen);
        Assert.Equal(3, chosen.Columns!.Count);
        Assert.Null(chosen.Widths);
    }

    // #4: the icon view stayed empty until the window was resized
    public enum Order { ItemsBeforeLayout, ItemsAfterLayout, FromScrolledDetails, OpensInIcons }

    [Theory]
    [InlineData(Order.OpensInIcons)]
    [InlineData(Order.ItemsBeforeLayout)]
    [InlineData(Order.ItemsAfterLayout)]
    [InlineData(Order.FromScrolledDetails)]
    public void Icon_view_draws_items_after_a_view_switch(Order order) => RunSta(() =>
    {
        var items = new RangeObservableCollection<string>();
        var list = new ListBox { ItemsSource = items };
        VirtualizingPanel.SetIsVirtualizing(list, true);
        var wrap = new FrameworkElementFactory(typeof(VirtualizingWrapPanel));
        wrap.SetValue(VirtualizingWrapPanel.ItemWidthProperty, 124.0);
        wrap.SetValue(VirtualizingWrapPanel.ItemHeightProperty, 156.0);
        var icons = new ItemsPanelTemplate(wrap);
        var newItems = Enumerable.Range(0, 639).Select(i => $"new {i}").ToList();
        var opensInIcons = order == Order.OpensInIcons;
        list.ItemsPanel = opensInIcons ? icons : new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
        if (opensInIcons) items.ReplaceAll(newItems);
        var window = new Window
        {
            Content = list, Width = 900, Height = 600, Left = -20000, Top = -20000,
            ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
        };
        window.Show();
        try
        {
            if (!opensInIcons)
            {
                items.ReplaceAll(Enumerable.Range(0, 300).Select(i => $"old {i}"));
                Pump();
                if (order == Order.FromScrolledDetails)
                {
                    FindChild<ScrollViewer>(list)!.ScrollToVerticalOffset(250);
                    Pump();
                }

                // a new folder: the list is cleared, the content rules pick icons, then the items arrive
                items.ReplaceAll([]);
                list.ItemsPanel = icons;
                if (order != Order.ItemsBeforeLayout) Pump();
                items.ReplaceAll(newItems);
            }
            Pump();

            var panel = FindChild<VirtualizingWrapPanel>(list);
            Assert.NotNull(panel);
            Assert.True(panel.Children.Count > 0, "no items realized");
            var first = (FrameworkElement)panel.Children[0];
            Assert.Equal("new 0", first.DataContext);
            Assert.True(first.IsVisible && first.ActualHeight > 0, "first item not laid out");
            var origin = first.TranslatePoint(new Point(0, 0), panel);
            Assert.Equal(0, origin.Y);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Tabs_slide_to_their_new_places() => RunSta(() =>
    {
        if (!Motion.IsOn) return; // animation effects off, or no GPU
        var template = new ControlTemplate(typeof(ListBoxItem));
        var root = new FrameworkElementFactory(typeof(Border));
        root.SetValue(FrameworkElement.WidthProperty, 100.0);
        root.SetValue(FrameworkElement.HeightProperty, 20.0);
        template.VisualTree = root;
        var tabs = new System.Collections.ObjectModel.ObservableCollection<string> { "a", "b", "c" };
        var row = new FrameworkElementFactory(typeof(StackPanel));
        row.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        var strip = new ListBox
        {
            ItemsSource = tabs, SelectedItem = "a", ItemsPanel = new ItemsPanelTemplate(row),
            ItemContainerStyle = new Style(typeof(ListBoxItem)) { Setters = { new Setter(Control.TemplateProperty, template) } },
        };
        var motion = new TabMotion(strip);
        var window = new Window { Content = strip, Width = 600, Height = 200, Left = -20000, Top = -20000, ShowInTaskbar = false, ShowActivated = false };
        window.Show();
        try
        {
            Pump();
            ListBoxItem Row(string tab) => (ListBoxItem)strip.ItemContainerGenerator.ContainerFromItem(tab);
            double Shift(string tab) => Row(tab).RenderTransform is TranslateTransform t ? t.X : 0;

            motion.BeforeMove();
            tabs.Move(0, 1);
            strip.UpdateLayout();
            Pump(); // the first frame
            Assert.InRange(Shift("b"), 5, 101);
            Assert.InRange(Shift("a"), -101, -5);
            Assert.Equal(0, Shift("c"));
            PumpFor(TimeSpan.FromMilliseconds(500));
            Assert.Equal(0, Shift("b"));
        }
        finally { window.Close(); }
    });

    [Fact]
    public void A_drop_mark_fades_in_and_leaves_the_border_as_it_was() => RunSta(() =>
    {
        var border = new Border();
        border.Resources["SubtleFillColorTertiaryBrush"] = Brushes.Gray;
        border.Resources["AccentFillColorDefaultBrush"] = Brushes.Blue;
        DropMark.SetIsOn(border, true);
        if (Motion.IsOn) Assert.Equal(Colors.Blue, ((SolidColorBrush)border.BorderBrush).Color);
        DropMark.SetIsOn(border, false);
        Assert.Null(border.BorderBrush);
        Assert.Null(border.Background);
    });

    [Fact]
    public void Smooth_scrolling_extends_moves_and_slides_back_to_rest() => RunSta(() =>
    {
        var list = new ListBox { ItemsSource = Enumerable.Range(0, 2000).Select(i => $"item {i}").ToList() };
        VirtualizingPanel.SetIsVirtualizing(list, true);
        VirtualizingPanel.SetScrollUnit(list, ScrollUnit.Pixel);
        var window = new Window
        {
            Content = list, Width = 600, Height = 400, Left = -20000, Top = -20000,
            ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
        };
        window.Show();
        try
        {
            Pump();
            var sv = FindChild<ScrollViewer>(list)!;
            var scroller = SmoothScroller.For(sv);

            scroller.ScrollBy(-500, false, animate: false);
            Pump();
            Assert.Equal(0, sv.VerticalOffset);

            // a second tick while the first one still moves goes on from where the first was going
            scroller.ScrollBy(120, false, animate: true);
            scroller.ScrollBy(120, false, animate: true);
            PumpFor(TimeSpan.FromMilliseconds(500));
            Assert.Equal(240, sv.VerticalOffset, 3);

            // a page jump: the rows start a screen back and slide into place
            var content = (UIElement)sv.Content;
            var shownFrom = sv.VerticalOffset;
            sv.ScrollToVerticalOffset(shownFrom + sv.ViewportHeight);
            list.UpdateLayout();
            scroller.TakeSnapshot();
            scroller.GlideFrom(shownFrom, false);
            Assert.Equal(sv.ViewportHeight, ((TranslateTransform)content.RenderTransform).Y, 3);
            Assert.Equal(shownFrom, scroller.Shown().Y, 3);
            PumpFor(TimeSpan.FromMilliseconds(500));
            Assert.Equal(0, ((TranslateTransform)content.RenderTransform).Y);
            Assert.Null(System.Windows.Documents.AdornerLayer.GetAdornerLayer(content)?.GetAdorners(content));

            // a folder arriving: a scroll reset leaves the slide alone, a stop ends it
            var shift = (TranslateTransform)content.RenderTransform;
            scroller.EnterFrom(14, 0);
            scroller.StopScrolling();
            Assert.Equal(14, shift.X);
            PumpFor(TimeSpan.FromMilliseconds(600));
            Assert.Equal(0, shift.X);
            scroller.EnterFrom(0, -14);
            Assert.Equal(-14, shift.Y);
            scroller.Stop();
            Assert.Equal(0, shift.Y);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void The_address_bar_opens_at_the_end_and_the_wheel_reaches_the_root() => RunSta(() =>
    {
        static List<Button> Segments(int count, double width) =>
            Enumerable.Range(0, count).Select(i => new Button { Content = $"{i}", Width = width, Height = 26 }).ToList();
        var row = new FrameworkElementFactory(typeof(StackPanel));
        row.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        var path = new ItemsControl { ItemsPanel = new ItemsPanelTemplate(row), HorizontalAlignment = HorizontalAlignment.Left };
        var bar = new CrumbScroller { Content = path, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        var host = new Grid { Width = 400, HorizontalAlignment = HorizontalAlignment.Left, Children = { bar } };
        var window = new Window
        {
            Content = host, Width = 900, Height = 200, Left = -20000, Top = -20000,
            ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
        };
        void Open(List<Button> segments)
        {
            path.ItemsSource = segments;
            bar.ShowEnd();
            Pump();
        }
        window.Show();
        try
        {
            Open(Segments(3, 100));
            bar.Wheel(120, animate: false);
            Pump();
            Assert.Equal(0, bar.HorizontalOffset);

            var segments = Segments(10, 100);
            Open(segments);
            Assert.Equal(600, bar.HorizontalOffset, 1);

            bar.Wheel(120, animate: false);
            Pump();
            Assert.InRange(bar.HorizontalOffset, 0, 599);
            host.Width = 420;
            Pump();
            Assert.InRange(bar.HorizontalOffset, 0, 579); // a resize leaves a scrolled path alone
            host.Width = 400;
            bar.Wheel(120 * 50, animate: false);
            Pump();
            Assert.Equal(0, bar.HorizontalOffset);
            Assert.Same(segments[0], FindParent<Button>(bar.InputHitTest(new Point(20, 13)) as DependencyObject));

            // as long as the last path, so nothing changes size
            Open(Segments(10, 100));
            Assert.Equal(600, bar.HorizontalOffset, 1);
            host.Width = 300;
            Pump();
            Assert.Equal(700, bar.HorizontalOffset, 1);

            bar.Wheel(120 * 50, animate: true);
            Pump();
            Open(Segments(10, 100)); // in the middle of a move
            PumpFor(TimeSpan.FromMilliseconds(400));
            Assert.Equal(700, bar.HorizontalOffset, 1);
            bar.Wheel(120 * 50, animate: true);
            Assert.Equal(700, bar.HorizontalOffset, 1);
            PumpFor(TimeSpan.FromMilliseconds(400));
            Assert.Equal(0, bar.HorizontalOffset);
            bar.Wheel(-120 * 50, animate: true);
            PumpFor(TimeSpan.FromMilliseconds(400));
            Assert.Equal(700, bar.HorizontalOffset, 1);

            // a folder name wider than the bar shows its start
            Open([.. Segments(2, 100), .. Segments(1, 500)]);
            Assert.Equal(200, bar.HorizontalOffset, 1);
        }
        finally { window.Close(); }
    });

    private static T? FindParent<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null and not T) d = VisualTreeHelper.GetParent(d);
        return d as T;
    }

    [Fact]
    public void Filtering_keeps_the_sort_order_and_follows_a_new_sort() => RunSta(() =>
    {
        var dir = Path.Combine(Path.GetTempPath(), "ExplorerPlusFilter-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // above 3,000 items, so the view is computed off the UI thread
            for (var i = 0; i < 3200; i++) File.WriteAllBytes(Path.Combine(dir, $"x{i}.txt"), []);
            foreach (var name in new[] { "b10.txt", "b2.txt", "a1.txt", "b1.txt" }) File.WriteAllBytes(Path.Combine(dir, name), []);
            using var tab = new TabViewModel();
            Wait(tab.NavigateAsync(Wait(ShellLocation.ResolveAsync(dir))!));
            Assert.Equal(3204, tab.Items.Count);

            string[] Shown() => tab.Items.Select(i => i.Name).ToArray();
            tab.FilterText = "b";
            PumpUntil(() => tab.Items.Count == 3);
            Assert.Equal(["b1.txt", "b2.txt", "b10.txt"], Shown());

            tab.SortBy(ColumnCatalog.Name, ascending: false);
            PumpUntil(() => tab.Items.FirstOrDefault()?.Name == "b10.txt");
            Assert.Equal(["b10.txt", "b2.txt", "b1.txt"], Shown());

            tab.FilterText = "";
            PumpUntil(() => tab.Items.Count == 3204);
            tab.FilterText = "a";
            PumpUntil(() => tab.Items.Count == 1);
            Assert.Equal(["a1.txt"], Shown());
        }
        finally { Directory.Delete(dir, recursive: true); }
    });

    [Fact]
    public void Rows_on_screen_read_their_columns_in_one_go() => RunSta(() =>
    {
        var items = Enumerable.Range(0, 30).Select(i => new ItemViewModel(AFile($"{i}.txt"))).ToList();
        var posted = 0;
        Dispatcher.CurrentDispatcher.Hooks.OperationPosted += (_, e) =>
        {
            if (e.Operation.Priority == DispatcherPriority.Background) posted++;
        };
        foreach (var item in items) Assert.Equal("", item[ColumnCatalog.Tags]);
        Assert.Equal(1, posted);

        PumpUntil(() => items.All(i => i.HasProperty(ColumnCatalog.Tags)));
        Assert.All(items, i => Assert.True(i.HasProperty(ColumnCatalog.Tags)));
    });

    [Fact]
    public void Selecting_a_new_item_leaves_its_rename_box_focused() => RunSta(() =>
    {
        var template = (DataTemplate)System.Windows.Markup.XamlReader.Parse(
            "<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><Grid><TextBlock Text='{Binding}' /></Grid></DataTemplate>");
        var items = Enumerable.Range(0, 50).Select(i => $"item {i}").ToList();
        var list = new FileListView { ItemsSource = items, ItemTemplate = template };
        var window = new Window { Content = list, Width = 400, Height = 400, Left = -20000, Top = -20000, ShowInTaskbar = false, WindowStyle = WindowStyle.None };
        window.Show();
        try
        {
            window.Activate();
            Pump();
            var item = items[3];

            // what New does: the tab asks for the selection, then for the rename
            list.SelectedItem = item;
            list.ScrollIntoView(item);
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => list.FocusItem(item));
            var row = (ListViewItem)list.ItemContainerGenerator.ContainerFromItem(item);
            var box = new TextBox { Text = item };
            box.Loaded += (_, _) => Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Input, () => box.Focus());
            ((Panel)FindChild<TextBlock>(row)!.Parent).Children.Add(box);
            PumpFor(TimeSpan.FromMilliseconds(100));

            Assert.True(box.IsKeyboardFocused);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void File_list_exposes_only_its_realized_rows_to_ui_automation() => RunSta(() =>
    {
        var grid = new GridView();
        grid.Columns.Add(new GridViewColumn { Header = "Name", Width = 200, DisplayMemberBinding = new System.Windows.Data.Binding() });
        var rowStyle = new Style(typeof(ListViewItem));
        rowStyle.Setters.Add(new Setter(System.Windows.Automation.AutomationProperties.AutomationIdProperty, new System.Windows.Data.Binding()));
        var items = Enumerable.Range(0, 10000).Select(i => $"item {i}").ToList();
        var list = new FileListView { View = grid, ItemsSource = items, ItemContainerStyle = rowStyle };
        VirtualizingPanel.SetIsVirtualizing(list, true);
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        VirtualizingPanel.SetCacheLength(list, new VirtualizationCacheLength(0));
        var window = new Window
        {
            Content = list, Width = 400, Height = 400, Left = -20000, Top = -20000,
            ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
        };
        window.Show();
        try
        {
            Pump();
            var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(list);
            var children = peer.GetChildren();
            Assert.IsType<System.Windows.Automation.Peers.GridViewHeaderRowPresenterAutomationPeer>(children[0]);
            var rows = children.OfType<System.Windows.Automation.Peers.ItemAutomationPeer>().ToList();
            Assert.InRange(rows.Count, 5, 40);
            Assert.Equal("item 0", rows[0].GetAutomationId());
            Assert.NotNull(rows[0].GetPattern(System.Windows.Automation.Peers.PatternInterface.SelectionItem));
            // cells only while a screen reader runs (I36)
            if (Interop.User32.IsScreenReaderOn()) Assert.NotEmpty(rows[0].GetChildren());
            else Assert.Null(rows[0].GetChildren());

            list.ScrollIntoView(items[^1]);
            PumpFor(TimeSpan.FromMilliseconds(100));
            rows = peer.GetChildren().OfType<System.Windows.Automation.Peers.ItemAutomationPeer>().ToList();
            Assert.InRange(rows.Count, 5, 40);
            Assert.Equal("item 9999", rows[^1].GetAutomationId());
        }
        finally { window.Close(); }
    });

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
        Pump();
    }

    private static void Pump()
    {
        for (var n = 0; n < 5; n++)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
        }
    }

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found) return found;
            if (FindChild<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Disk_charts_give_screen_readers_their_cells(bool sunburst) => RunSta(() =>
    {
        DiskNode Node(string name, long size, DiskNode? parent, bool folder = false) =>
            new() { Name = name, Path = $@"C:\x\{name}", IsFolder = folder, Parent = parent, Size = size };
        var root = Node("root", 1000, null, folder: true);
        var sub = Node("sub", 600, root, folder: true);
        sub._children = [Node("a.jpg", 400, sub), Node("b.txt", 200, sub)];
        root._children = [sub, Node("c.mp3", 400, root)];
        DiskChart chart = sunburst ? new SunburstView() : new TreemapView();
        chart.Root = root;
        DiskNode? clicked = null;
        chart.NodeClicked += n => clicked = n;
        var window = new Window
        {
            Content = chart, Width = 600, Height = 600, Left = -20000, Top = -20000,
            ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
        };
        window.Show();
        try
        {
            Pump();
            var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(chart);
            Assert.Equal("Disk usage of root", peer.GetName());
            var cells = peer.GetChildren();
            Assert.Equal(["sub, ", "c.mp3, "], cells.Select(c => c.GetName()[..(c.GetName().IndexOf(',') + 2)]));
            Assert.Contains("60% of root", cells[0].GetName());
            Assert.EndsWith("40% of root, Music", cells[1].GetName());
            Assert.Equal(["a.jpg", "b.txt"], cells[0].GetChildren().Select(c => c.GetName().Split(',')[0]));
            Assert.Null(cells[1].GetChildren());
            Assert.False(cells[1].GetBoundingRectangle().IsEmpty);

            var invoke = (System.Windows.Automation.Provider.IInvokeProvider)cells[1].GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke);
            invoke.Invoke();
            Assert.Equal("c.mp3", clicked?.Name);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("narrow", false)]
    [InlineData("widen", false)]
    [InlineData("both", false)]
    [InlineData("reorder", true)]
    [InlineData("many", true)]
    public void Update_reaches_the_target_with_single_changes_or_one_reset(string change, bool reset)
    {
        var all = Enumerable.Range(0, 3000).Select(i => $"item {i}").ToList();
        var start = change == "widen" ? all.Where((_, i) => i % 3 == 0).ToList() : all;
        var target = change switch
        {
            "narrow" => all.Where((_, i) => i % 5 != 0).ToList(),
            "widen" => all,
            "both" => start.Where((_, i) => i % 7 != 0).Append("new at the end").Prepend("new at the start").ToList(),
            "reorder" => Enumerable.Reverse(all).ToList(),
            _ => all.Take(10).ToList(),
        };
        var items = new RangeObservableCollection<string>();
        items.ReplaceAll(start);
        var actions = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        items.CollectionChanged += (_, e) => actions.Add(e.Action);

        items.Update(target, 2000);

        Assert.Equal(target, items);
        Assert.Equal(reset, actions.Contains(System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
        if (reset) Assert.Single(actions);
    }

    [Fact]
    public void List_view_reuses_rows_and_shows_the_right_items_after_scrolling() => RunSta(() =>
    {
        var items = new RangeObservableCollection<string>();
        items.ReplaceAll(Enumerable.Range(0, 5000).Select(i => $"item {i}"));
        var list = new ListBox { ItemsSource = items };
        VirtualizingPanel.SetIsVirtualizing(list, true);
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Auto);
        var wrap = new FrameworkElementFactory(typeof(VirtualizingWrapPanel));
        wrap.SetValue(VirtualizingWrapPanel.ItemWidthProperty, 260.0);
        wrap.SetValue(VirtualizingWrapPanel.ItemHeightProperty, 30.0);
        wrap.SetValue(VirtualizingWrapPanel.OrientationProperty, Orientation.Vertical);
        list.ItemsPanel = new ItemsPanelTemplate(wrap);
        var window = new Window
        {
            Content = list, Width = 900, Height = 600, Left = -20000, Top = -20000,
            ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
        };
        window.Show();
        try
        {
            Pump();
            var panel = FindChild<VirtualizingWrapPanel>(list)!;
            var scroller = FindChild<ScrollViewer>(list)!;
            var seen = new HashSet<UIElement>(panel.Children.Cast<UIElement>());
            var made = 0;
            for (var step = 0; step < 20; step++)
            {
                scroller.ScrollToHorizontalOffset(scroller.HorizontalOffset + 260);
                Pump();
                foreach (UIElement child in panel.Children)
                {
                    // the screen kept on the left fills up over the first steps
                    if (seen.Add(child) && step >= 6) made++;
                    var index = list.ItemContainerGenerator.IndexFromContainer(child);
                    Assert.Equal($"item {index}", ((FrameworkElement)child).DataContext);
                    var at = child.TranslatePoint(new Point(0, 0), panel);
                    var rect = panel.GetItemRect(index);
                    Assert.Equal(rect.X - panel.Offset.X, at.X, 3);
                    Assert.Equal(rect.Y, at.Y, 3);
                }
            }
            // the rows that left were reused for every column that came in
            Assert.Equal(0, made);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Toggling_through_ui_automation_clicks_like_the_mouse() => RunSta(() =>
    {
        static (int Clicks, bool? Checked) Toggle(System.Windows.Controls.Primitives.ToggleButton button)
        {
            var clicks = 0;
            button.Click += (_, _) => clicks++;
            var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(button);
            var toggle = (System.Windows.Automation.Provider.IToggleProvider)peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Toggle);
            toggle.Toggle();
            return (clicks, button.IsChecked);
        }

        Assert.Equal((0, true), Toggle(new System.Windows.Controls.Primitives.ToggleButton()));
        Assert.Equal((1, true), Toggle(new ClickToggleButton()));
        Assert.Equal((1, true), Toggle(new ClickCheckBox()));

        // the theme's styles are keyed by the base type
        var themed = new Style(typeof(CheckBox));
        var box = new ClickCheckBox();
        var panel = new StackPanel { Resources = { [typeof(CheckBox)] = themed }, Children = { box } };
        Assert.Same(themed, box.Style);
        var own = new Style(typeof(CheckBox));
        var styled = new ClickCheckBox { Style = own };
        panel.Children.Add(styled);
        Assert.Same(own, styled.Style);
    });

    private static void RunSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }
}
