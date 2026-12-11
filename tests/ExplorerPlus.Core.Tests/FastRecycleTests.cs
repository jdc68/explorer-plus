using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using ExplorerPlus.App.Services;
using ExplorerPlus.Core.Shell;
using ExplorerPlus.Core.Threading;
using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Tests;

public class FastRecycleTests : IDisposable
{
    private static readonly Regex BinEntry = new(@"^[A-Z]:\\\$Recycle\.Bin\\S-[0-9-]+\\\$R[A-Z0-9]{6}", RegexOptions.IgnoreCase);
    private static readonly BinSettings Roomy = new(false, long.MaxValue / 4);

    private readonly string _root = Directory.CreateTempSubdirectory("epp-fastbin-").FullName;
    private readonly List<string> _bin = [];

    // only the bin entries these tests made, never the rest of the bin
    public void Dispose()
    {
        foreach (var entry in _bin)
        {
            if (!BinEntry.IsMatch(entry)) continue;
            var info = Path.Combine(Path.GetDirectoryName(entry)!, "$I" + Path.GetFileName(entry)[2..]);
            try
            {
                if (Directory.Exists(entry)) Directory.Delete(entry, true);
                else File.Delete(entry);
                File.Delete(info);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        Directory.Delete(_root, true);
    }

    private string Folder(params string[] parts) => Directory.CreateDirectory(Path.Combine([_root, .. parts])).FullName;

    private static string File1(string folder, string name, int length)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, new string('x', length));
        return path;
    }

    private IReadOnlyList<Recycled> Run(IReadOnlyList<string> sources, BinSettings? settings = null, FileOpLog? log = null)
    {
        var done = FastRecycle.Run(sources, confirm: false, log, _ => settings ?? Roomy);
        _bin.AddRange(done.Select(d => d.BinPath));
        return done;
    }

    private static (long Version, long Size, DateTime Deleted, string Path) ReadInfo(string binPath)
    {
        var bytes = File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(binPath)!, "$I" + Path.GetFileName(binPath)[2..]));
        var chars = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(24));
        Assert.Equal(28 + chars * 2, bytes.Length);
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(bytes.Length - 2)));
        return (BinaryPrimitives.ReadInt64LittleEndian(bytes), BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(8)),
            DateTime.FromFileTimeUtc(BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(16))), Encoding.Unicode.GetString(bytes, 28, (chars - 1) * 2));
    }

    private static string PathOf(Pidl pidl, SIGDN kind = SIGDN.FILESYSPATH)
    {
        using var native = pidl.ToNative();
        return ShellNative.GetName(native.Ptr, kind)!;
    }

    private static Pidl Simple(string path) => Pidl.TakeNative(Shell32.SHSimpleIDListFromPath(path));

    [Fact]
    public async Task A_file_and_a_folder_are_listed_by_the_bin_with_their_path_size_and_date()
    {
        var file = File1(_root, "report.txt", 1000);
        var folder = Folder("Photos.old");
        File1(folder, "a.txt", 1000);
        File1(Folder("Photos.old", "inner"), "b.txt", 2345);
        var before = DateTime.UtcNow.AddSeconds(-1);

        var done = Run([file, folder]);

        Assert.Equal([0, 1], done.Select(d => d.Index));
        Assert.False(File.Exists(file));
        Assert.False(Directory.Exists(folder));
        Assert.EndsWith(".txt", done[0].BinPath);
        Assert.EndsWith(".old", done[1].BinPath);
        Assert.True(File.Exists(done[0].BinPath));
        Assert.True(File.Exists(Path.Combine(done[1].BinPath, "inner", "b.txt")));

        foreach (var (item, path, size) in new[] { (done[0], file, 1000L), (done[1], folder, 3345L) })
        {
            var info = ReadInfo(item.BinPath);
            Assert.Equal(2, info.Version);
            Assert.Equal(size, info.Size);
            Assert.Equal(path, info.Path);
            Assert.InRange(info.Deleted, before, DateTime.UtcNow.AddSeconds(1));
        }

        var listed = await StaWorkerPool.General.Run(() => RecycleBin.BinItemsFor(done.Select(d => Simple(d.BinPath)).ToList()).Select(item =>
        {
            using var native = item.ToNative();
            var shellItem = ShellNative.TryCreateItem2(native.Ptr)!;
            try
            {
                var key = PropertyKeys.Size;
                var deletedKey = new PROPERTYKEY(new Guid("9b174b33-40ff-11d2-a27e-00c04fc30871"), 3);
                shellItem.GetUInt64(ref key, out var bytes);
                shellItem.GetFileTime(ref deletedKey, out var deleted);
                return (Name: ShellNative.GetName(native.Ptr, SIGDN.NORMALDISPLAY), Size: (long)bytes, Deleted: DateTime.FromFileTimeUtc(deleted));
            }
            finally { ShellNative.Release(shellItem); }
        }).ToList());

        Assert.Equal(file, listed[0].Name);
        Assert.Equal(folder, listed[1].Name);
        Assert.Equal(1000, listed[0].Size);
        Assert.Equal(3345, listed[1].Size);
        Assert.InRange(listed[0].Deleted, before, DateTime.UtcNow.AddSeconds(1));
    }

    [Fact]
    public async Task Restore_puts_an_item_back_and_deleting_a_bin_item_takes_it_out_of_the_bin()
    {
        var keep = File1(_root, "keep me.txt", 10);
        var gone = File1(_root, "drop me.txt", 20);
        var done = Run([keep, gone]);
        Assert.Equal(2, done.Count);

        var items = await StaWorkerPool.General.Run(() => RecycleBin.BinItemsFor(done.Select(d => Simple(d.BinPath)).ToList()));
        var restored = await StaWorkerPool.RunDedicated(() =>
        {
            using var menu = ShellContextMenu.ForItems([items[0]], IntPtr.Zero, null);
            return menu?.InvokeVerb("undelete", IntPtr.Zero) == true;
        }, "test");

        Assert.True(restored);
        Assert.Equal(10, new FileInfo(keep).Length);
        // the shell leaves the $I file here, also for its own bin items, and the bin doesn't list it; Dispose takes it
        Assert.False(File.Exists(done[0].BinPath));

        Assert.Equal(FileOpResult.Succeeded, await FileOperations.DeleteAsync([items[1]], IntPtr.Zero, permanent: true, confirm: false));
        Assert.False(File.Exists(done[1].BinPath));
        var probe = Simple(done[1].BinPath);
        Assert.Same(probe, Assert.Single(await StaWorkerPool.General.Run(() => RecycleBin.BinItemsFor([probe]))));
        Assert.False(File.Exists(gone));
    }

    [Fact]
    public void Too_big_for_the_bin_a_bin_that_is_off_and_unknown_settings_are_left_to_the_shell()
    {
        var file = File1(_root, "big.bin", 1000);

        Assert.Empty(Run([file], new BinSettings(false, 100)));
        Assert.Empty(Run([file], new BinSettings(true, long.MaxValue / 4)));
        Assert.Empty(FastRecycle.Run([file], confirm: false, null, _ => null));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void A_file_in_use_and_a_folder_with_one_inside_are_left_to_the_shell_and_the_rest_goes()
    {
        var free = File1(_root, "free.txt", 5);
        var locked = File1(_root, "locked.txt", 5);
        var busy = Folder("busy");
        var inside = File1(busy, "open.txt", 5);
        var started = DateTime.Now.AddSeconds(-1);

        IReadOnlyList<Recycled> done;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (new FileStream(inside, FileMode.Open, FileAccess.Read, FileShare.Read))
            done = Run([free, locked, busy]);

        Assert.Equal([0], done.Select(d => d.Index));
        Assert.True(File.Exists(locked));
        Assert.True(File.Exists(inside));
        Assert.False(File.Exists(free));

        // no $I is left behind for the ones that stayed
        var bin = Path.GetDirectoryName(done[0].BinPath)!;
        var mine = new DirectoryInfo(bin).EnumerateFiles("$I*").Where(f => f.LastWriteTime >= started)
            .Select(f => Encoding.Unicode.GetString(File.ReadAllBytes(f.FullName).AsSpan(28)).TrimEnd('\0'))
            .Where(p => p.StartsWith(_root, StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Equal([free], mine);
    }

    [Fact]
    public void A_repeated_or_nested_selection_and_paths_outside_a_drive_are_not_taken()
    {
        var folder = Folder("top");
        var file = File1(folder, "a.txt", 5);

        Assert.Empty(Run([folder, file]));
        Assert.Empty(Run([file, file]));
        Assert.Empty(Run([Path.Combine(_root, "missing.txt")]));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task Delete_logs_the_bin_items_and_undo_and_redo_restore_and_recycle_again()
    {
        var file = File1(_root, "a.txt", 7);
        var folder = Folder("Docs");
        File1(folder, "b.txt", 3);
        var pidls = await StaWorkerPool.General.Run(() => new[] { ShellNative.Parse(file), ShellNative.Parse(folder) });
        var log = new FileOpLog();
        var progress = new List<double>();
        log.Progress += progress.Add;

        Assert.Equal(FileOpResult.Succeeded, await FileOperations.DeleteAsync(pidls, IntPtr.Zero, permanent: false, confirm: false, log: log));

        var entries = log.TopLevel(FileOpKind.Delete);
        Assert.Equal([file, folder], entries.Select(e => e.Source));
        var binPaths = await StaWorkerPool.General.Run(() => entries.Select(e => PathOf(e.RecycledItem!)).ToList());
        _bin.AddRange(binPaths);
        Assert.All(binPaths, p => Assert.Matches(BinEntry, p));
        Assert.Equal([0.5, 1.0], progress);
        Assert.False(File.Exists(file));

        var undo = new RecycledRecord(entries.Select(e => e.RecycledItem!).ToList(), entries.Select(e => e.Source!).ToList(), "Delete");
        var redo = OnSta(() => undo.RevertAsync(IntPtr.Zero));
        Assert.IsType<CreatedRecord>(redo);
        Assert.Equal(7, new FileInfo(file).Length);
        Assert.True(File.Exists(Path.Combine(folder, "b.txt")));

        var again = Assert.IsType<RecycledRecord>(OnSta(() => redo!.RevertAsync(IntPtr.Zero)));
        _bin.AddRange(await StaWorkerPool.General.Run(() => again.BinItems.Select(p => PathOf(p)).ToList()));
        Assert.False(File.Exists(file));
        Assert.False(Directory.Exists(folder));

        Assert.NotNull(OnSta(() => again.RevertAsync(IntPtr.Zero)));
        Assert.True(File.Exists(file));
        Assert.True(File.Exists(Path.Combine(folder, "b.txt")));
    }

    [Fact]
    public void A_watcher_hears_each_delete_and_the_Recycle_Bin_update()
    {
        var file = File1(_root, "watched.txt", 5);
        var folder = Folder("watched");
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var watcher = (ShellChangeWatcher)Activator.CreateInstance(typeof(ShellChangeWatcher), nonPublic: true)!;
                var seen = new List<ShellChange>();
                var binSeen = new List<ShellChange>();
                using var watch = watcher.Watch(ShellNative.Parse(_root), false, SHCNE.ALLEVENTS, c => { lock (seen) seen.Add(c); });
                using var binWatch = watcher.Watch(ShellNative.Parse(ShellLocation.Known.RecycleBin), false, SHCNE.UPDATEDIR, c => { lock (binSeen) binSeen.Add(c); });

                Assert.Equal(2, Run([file, folder]).Count);
                ShellNotify.RecycleBinChanged();

                bool Has(SHCNE kind, string path) { lock (seen) return seen.Any(c => c.Event == kind && string.Equals(c.Path1, path, StringComparison.OrdinalIgnoreCase)); }
                bool BinHas() { lock (binSeen) return binSeen.Count > 0; }
                for (var wait = Stopwatch.StartNew(); !(Has(SHCNE.DELETE, file) && Has(SHCNE.RMDIR, folder) && BinHas()) && wait.Elapsed < TimeSpan.FromSeconds(10);)
                    Pump(TimeSpan.FromMilliseconds(50));
                lock (seen)
                {
                    Assert.True(Has(SHCNE.DELETE, file) && Has(SHCNE.RMDIR, folder), string.Join("; ", seen.Select(c => $"{c.Event} {c.Path1}")));
                    Assert.True(BinHas());
                }
            }
            catch (Exception ex) { error = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }

    // RecycledRecord invokes the bin's verb on the calling thread, which is the UI thread in the app
    private static T OnSta<T>(Func<Task<T>> work)
    {
        T result = default!;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            var frame = new DispatcherFrame();
            async void Go()
            {
                try { result = await work(); }
                catch (Exception ex) { error = ex; }
                finally { frame.Continue = false; }
            }
            Go();
            Dispatcher.PushFrame(frame);
            Dispatcher.CurrentDispatcher.InvokeShutdown();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
        return result;
    }

    private static void Pump(TimeSpan time)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(time, DispatcherPriority.Background, (s, _) =>
        {
            ((DispatcherTimer)s!).Stop();
            frame.Continue = false;
        }, Dispatcher.CurrentDispatcher);
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
}
