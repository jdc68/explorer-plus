using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ExplorerPlus.App.Services;
using ExplorerPlus.Core.Shell;
using ExplorerPlus.Core.Threading;
using ExplorerPlus.Interop;

namespace ExplorerPlus.Core.Tests;

public class PasteDataTests : IDisposable
{
    private static readonly Regex BinEntry = new(@"^[A-Z]:\\\$Recycle\.Bin\\S-[0-9-]+\\\$R[A-Z0-9]{6}", RegexOptions.IgnoreCase);

    private readonly string _root = Directory.CreateTempSubdirectory("epp-paste-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void Name_is_Pasted_with_the_local_time_and_gets_a_number_when_taken()
    {
        var name = PasteData.BaseName(new DateTime(2026, 12, 11, 15, 30, 12));
        Assert.Equal("Pasted 2026-12-11 153012", name);
        Assert.Equal("Pasted 2026-12-11 153012.png", FileOperations.UniqueName(_root, name, ".png"));

        File.WriteAllText(Path.Combine(_root, "Pasted 2026-12-11 153012.png"), "");
        Assert.Equal("Pasted 2026-12-11 153012 (2).png", FileOperations.UniqueName(_root, name, ".png"));
        Assert.Equal("Pasted 2026-12-11 153012.txt", FileOperations.UniqueName(_root, name, ".txt"));
    }

    [Fact]
    public void Text_is_written_as_UTF8_without_a_byte_order_mark()
    {
        const string text = "Привет, мир 👋🏽\r\nsecond line";
        var (bytes, extension) = PasteData.Encode(new PasteContent(PasteKind.Text, Text: text));
        Assert.Equal(".txt", extension);

        var path = PasteData.Write(_root, "Pasted.txt", bytes);

        var written = File.ReadAllBytes(path);
        Assert.False(written.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        Assert.Equal(text, new UTF8Encoding(false, true).GetString(written));
    }

    [Fact]
    public void Write_never_overwrites()
    {
        var path = Path.Combine(_root, "taken.txt");
        File.WriteAllText(path, "mine");
        Assert.Throws<IOException>(() => PasteData.Write(_root, "taken.txt", [1, 2, 3]));
        Assert.Equal("mine", File.ReadAllText(path));
    }

    [Fact]
    public void Text_above_the_cap_is_too_long()
    {
        // the clipboard's count includes the closing NUL
        Assert.False(PasteData.IsTooLong(PasteData.TextLimit + 1L));
        Assert.True(PasteData.IsTooLong(PasteData.TextLimit + 2L));
    }

    [Fact]
    public void Png_bytes_are_written_as_they_are()
    {
        var png = Png(2, 1, [0, 0, 255, 255, 0, 255, 0, 128]);
        var (bytes, extension) = PasteData.Encode(new PasteContent(PasteKind.Picture, Png: png));
        Assert.Equal(".png", extension);
        Assert.Same(png, bytes);
    }

    [Fact]
    public void A_V5_picture_keeps_its_alpha_and_its_rows_in_order()
    {
        // bottom-up 2×2: the last row in memory is the top one
        byte[] top = [255, 0, 0, 255, 0, 255, 0, 128];
        byte[] bottom = [0, 0, 255, 0, 10, 20, 30, 64];
        var dib = Dib(124, 2, 2, 32, compression: 3, [.. bottom, .. top], alphaMask: 0xFF000000);

        var pixels = Bgra(PasteData.DibToPng(dib), out var width, out var height);

        Assert.Equal((2, 2), (width, height));
        Assert.Equal([.. top, .. bottom], pixels);
    }

    [Fact]
    public void A_picture_whose_alpha_bytes_are_all_zero_is_opaque()
    {
        var dib = Dib(40, 2, 1, 32, compression: 0, [1, 2, 3, 0, 4, 5, 6, 0]);
        Assert.Equal([1, 2, 3, 255, 4, 5, 6, 255], Bgra(PasteData.DibToPng(dib), out _, out _));
    }

    [Fact]
    public void A_24_bit_picture_goes_through_the_bitmap_decoder()
    {
        // rows are padded to four bytes
        var dib = Dib(40, 1, 2, 24, compression: 0, [9, 8, 7, 0, 3, 2, 1, 0]);
        Assert.Equal([3, 2, 1, 255, 9, 8, 7, 255], Bgra(PasteData.DibToPng(dib), out _, out _));
    }

    [Fact]
    public async Task Undoing_a_paste_sends_the_file_to_the_Recycle_Bin()
    {
        var path = PasteData.Write(_root, "Pasted 2026-12-11 153012.png", Png(1, 1, [1, 2, 3, 255]));

        var redo = await new CreatedRecord([path], "Paste").RevertAsync(IntPtr.Zero);

        Assert.False(File.Exists(path));
        var recycled = Assert.IsType<RecycledRecord>(redo);
        var binPaths = await StaWorkerPool.General.Run(() => recycled.BinItems.Select(p =>
        {
            using var native = p.ToNative();
            return ShellNative.GetName(native.Ptr, SIGDN.FILESYSPATH);
        }).ToList());
        foreach (var entry in binPaths.OfType<string>().Where(e => BinEntry.IsMatch(e)))
        {
            File.Delete(entry);
            File.Delete(Path.Combine(Path.GetDirectoryName(entry)!, "$I" + Path.GetFileName(entry)[2..]));
        }
    }

    [Fact]
    public async Task The_clipboard_gives_text_and_pictures_and_never_files()
    {
        var saved = TestClipboard.Save();
        try
        {
            const string text = "Привет 👋 clipboard";
            TestClipboard.Set((User32.CF_UNICODETEXT, Encoding.Unicode.GetBytes(text + "\0")));
            Assert.Equal(PasteKind.Text, PasteData.Available());
            Assert.Null(await PasteData.ReadAsync(PasteKind.Picture));
            var read = await PasteData.ReadAsync(PasteKind.Text);
            Assert.Equal(text, read?.Text);
            var path = PasteData.Write(_root, "text.txt", PasteData.Encode(read!).Bytes);
            Assert.Equal(text, File.ReadAllText(path));

            var png = Png(1, 1, [1, 2, 3, 200]);
            TestClipboard.Set((User32.RegisterClipboardFormatW("PNG"), png),
                (User32.CF_DIB, Dib(40, 1, 1, 32, 0, [9, 9, 9, 0])),
                (User32.CF_UNICODETEXT, Encoding.Unicode.GetBytes("a picture's name\0")));
            Assert.Equal(PasteKind.Picture, PasteData.Available());
            Assert.Equal(png, (await PasteData.ReadAsync(PasteKind.Picture))?.Png);

            var top = new byte[] { 10, 20, 30, 40 };
            TestClipboard.Set((User32.CF_DIBV5, Dib(124, 1, 1, 32, 3, top, alphaMask: 0xFF000000)));
            var picture = await PasteData.ReadAsync(PasteKind.Picture);
            Assert.NotNull(picture?.Dib);
            Assert.Equal(top, Bgra(PasteData.Encode(picture!).Bytes, out _, out _));

            TestClipboard.Set((User32.CF_HDROP, DropFiles(path)), (User32.CF_UNICODETEXT, Encoding.Unicode.GetBytes("x\0")));
            Assert.Equal(PasteKind.None, PasteData.Available());
            Assert.Null(await PasteData.ReadAsync(PasteKind.Text));
        }
        finally { TestClipboard.Set([.. saved]); }
    }

    private static byte[] Png(int width, int height, byte[] bgra)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bgra, width * 4)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static byte[] Bgra(byte[] png, out int width, out int height)
    {
        var frame = new PngBitmapDecoder(new MemoryStream(png), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        (width, height) = (frame.PixelWidth, frame.PixelHeight);
        var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[width * height * 4];
        converted.CopyPixels(pixels, width * 4, 0);
        return pixels;
    }

    private static byte[] Dib(int headerSize, int width, int height, short bits, int compression, byte[] pixels, uint alphaMask = 0)
    {
        var dib = new byte[headerSize + pixels.Length];
        BitConverter.TryWriteBytes(dib.AsSpan(0), headerSize);
        BitConverter.TryWriteBytes(dib.AsSpan(4), width);
        BitConverter.TryWriteBytes(dib.AsSpan(8), height);
        BitConverter.TryWriteBytes(dib.AsSpan(12), (short)1);
        BitConverter.TryWriteBytes(dib.AsSpan(14), bits);
        BitConverter.TryWriteBytes(dib.AsSpan(16), compression);
        BitConverter.TryWriteBytes(dib.AsSpan(20), pixels.Length);
        if (headerSize >= 56)
        {
            BitConverter.TryWriteBytes(dib.AsSpan(40), 0x00FF0000u);
            BitConverter.TryWriteBytes(dib.AsSpan(44), 0x0000FF00u);
            BitConverter.TryWriteBytes(dib.AsSpan(48), 0x000000FFu);
            BitConverter.TryWriteBytes(dib.AsSpan(52), alphaMask);
        }
        pixels.CopyTo(dib, headerSize);
        return dib;
    }

    // DROPFILES: offset 20, wide names, double NUL
    private static byte[] DropFiles(string path)
    {
        var names = Encoding.Unicode.GetBytes(path + "\0\0");
        var data = new byte[20 + names.Length];
        BitConverter.TryWriteBytes(data.AsSpan(0), 20);
        BitConverter.TryWriteBytes(data.AsSpan(16), 1);
        names.CopyTo(data, 20);
        return data;
    }

    // sets the clipboard as an app does, kept out of the clipboard history
    private static class TestClipboard
    {
        private static readonly IntPtr HwndMessage = new(-3);

        public static List<(uint Format, byte[] Data)> Save()
        {
            var saved = new List<(uint, byte[])>();
            Open(IntPtr.Zero);
            try
            {
                for (uint format = 0; (format = EnumClipboardFormats(format)) != 0;)
                {
                    if (!IsMemory(format)) continue;
                    var handle = User32.GetClipboardData(format);
                    if (handle == IntPtr.Zero) continue;
                    var size = (int)Kernel32.GlobalSize(handle);
                    var ptr = Kernel32.GlobalLock(handle);
                    if (ptr == IntPtr.Zero) continue;
                    var bytes = new byte[size];
                    Marshal.Copy(ptr, bytes, 0, size);
                    Kernel32.GlobalUnlock(handle);
                    saved.Add((format, bytes));
                }
            }
            finally { User32.CloseClipboard(); }
            return saved;
        }

        // the ones that are plain memory; bitmaps, metafiles and palettes are synthesized again from the DIB and text
        private static bool IsMemory(uint format) =>
            format is not (2 or 3 or 9 or 14 or 0x80 or 0x82 or 0x83 or 0x8E) and not (>= 0x200 and <= 0x3FF);

        public static void Set(params (uint Format, byte[] Data)[] formats)
        {
            var window = CreateWindowExW(0, "STATIC", null, 0, 0, 0, 0, 0, HwndMessage, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            try
            {
                Open(window);
                try
                {
                    EmptyClipboard();
                    foreach (var (format, data) in formats.Append((User32.RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing"), new byte[1])))
                    {
                        var handle = GlobalAlloc(0x0002, (UIntPtr)Math.Max(data.Length, 1));
                        Marshal.Copy(data, 0, Kernel32.GlobalLock(handle), data.Length);
                        Kernel32.GlobalUnlock(handle);
                        if (SetClipboardData(format, handle) == IntPtr.Zero) GlobalFree(handle);
                    }
                }
                finally { User32.CloseClipboard(); }
            }
            finally { DestroyWindow(window); }
        }

        private static void Open(IntPtr window)
        {
            for (var attempt = 0; !User32.OpenClipboard(window); attempt++)
            {
                if (attempt == 100) throw new IOException("The clipboard stayed busy.");
                Thread.Sleep(20);
            }
        }

        [DllImport("user32.dll")]
        private static extern uint EnumClipboardFormats(uint format);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EmptyClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetClipboardData(uint format, IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GlobalFree(IntPtr hMem);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowExW(int exStyle, string className, string? windowName, int style, int x, int y, int width, int height,
            IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyWindow(IntPtr hWnd);
    }
}
