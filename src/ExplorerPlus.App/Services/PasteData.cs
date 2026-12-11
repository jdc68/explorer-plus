using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ExplorerPlus.Core.Shell;
using ExplorerPlus.Core.Threading;
using ExplorerPlus.Interop;

namespace ExplorerPlus.App.Services;

public enum PasteKind { None, Picture, Text }

public sealed record PasteContent(PasteKind Kind, byte[]? Png = null, byte[]? Dib = null, string? Text = null, bool TooLong = false);

public static class PasteData
{
    // characters; about 50 MB as UTF-8 for Latin text, 100 MB on the clipboard
    public const int TextLimit = 50_000_000;

    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly Lazy<uint> PngFormat = new(() => User32.RegisterClipboardFormatW("PNG"));

    // asks only which formats are there, so no app is made to render anything
    public static PasteKind Available()
    {
        if (User32.IsClipboardFormatAvailable(User32.CF_HDROP)) return PasteKind.None;
        if (HasPicture()) return PasteKind.Picture;
        return User32.IsClipboardFormatAvailable(User32.CF_UNICODETEXT) ? PasteKind.Text : PasteKind.None;
    }

    private static bool HasPicture() =>
        PngFormat.Value != 0 && User32.IsClipboardFormatAvailable(PngFormat.Value) ||
        User32.IsClipboardFormatAvailable(User32.CF_DIBV5) || User32.IsClipboardFormatAvailable(User32.CF_DIB);

    // on its own thread: an app that renders late (or hangs) must not hold up the UI
    public static Task<PasteContent?> ReadAsync(PasteKind wanted) =>
        Task.Factory.StartNew(() => Read(wanted), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
            .WaitAsync(ReadTimeout);

    private static PasteContent? Read(PasteKind wanted)
    {
        Open();
        try
        {
            // the clipboard may have changed since it was looked at
            if (Available() != wanted) return null;
            if (wanted == PasteKind.Picture)
            {
                if (Bytes(PngFormat.Value) is { } png && png.AsSpan().StartsWith(PngSignature)) return new(PasteKind.Picture, Png: png);
                return (Bytes(User32.CF_DIBV5) ?? Bytes(User32.CF_DIB)) is { } dib ? new(PasteKind.Picture, Dib: dib) : null;
            }
            return ReadText();
        }
        finally { User32.CloseClipboard(); }
    }

    private static void Open()
    {
        // another app may have it open for a moment
        for (var attempt = 0; !User32.OpenClipboard(IntPtr.Zero); attempt++)
        {
            if (attempt == 20) throw new IOException("Another app is using the clipboard. Try again.");
            Thread.Sleep(25);
        }
    }

    private static byte[]? Bytes(uint format)
    {
        if (format == 0 || !User32.IsClipboardFormatAvailable(format)) return null;
        var handle = User32.GetClipboardData(format);
        if (handle == IntPtr.Zero) return null;
        var size = (long)Kernel32.GlobalSize(handle);
        if (size is 0 or > int.MaxValue) return null;
        var ptr = Kernel32.GlobalLock(handle);
        if (ptr == IntPtr.Zero) return null;
        try
        {
            var bytes = new byte[size];
            Marshal.Copy(ptr, bytes, 0, (int)size);
            return bytes;
        }
        finally { Kernel32.GlobalUnlock(handle); }
    }

    private static PasteContent? ReadText()
    {
        var handle = User32.GetClipboardData(User32.CF_UNICODETEXT);
        if (handle == IntPtr.Zero) return null;
        var chars = (long)Kernel32.GlobalSize(handle) / 2;
        if (IsTooLong(chars)) return new(PasteKind.Text, TooLong: true);
        var ptr = Kernel32.GlobalLock(handle);
        if (ptr == IntPtr.Zero) return null;
        try
        {
            var text = Marshal.PtrToStringUni(ptr, (int)chars);
            var end = text.IndexOf('\0');
            if (end >= 0) text = text[..end];
            return text.Length == 0 ? null : new(PasteKind.Text, Text: text);
        }
        finally { Kernel32.GlobalUnlock(handle); }
    }

    // the clipboard's size includes the closing NUL
    public static bool IsTooLong(long chars) => chars > TextLimit + 1L;

    public static string BaseName(DateTime now) => "Pasted " + now.ToString("yyyy-MM-dd HHmmss", CultureInfo.InvariantCulture);

    public static (byte[] Bytes, string Extension) Encode(PasteContent content) => content switch
    {
        { Png: { } png } => (png, ".png"),
        { Dib: { } dib } => (DibToPng(dib), ".png"),
        { Text: { } text } => (Encoding.UTF8.GetBytes(text), ".txt"),
        _ => throw new InvalidOperationException("Nothing to paste."),
    };

    public static byte[] DibToPng(byte[] dib)
    {
        if (dib.Length < 40 || BitConverter.ToInt32(dib, 0) < 40) throw new InvalidDataException("The picture on the clipboard couldn't be read.");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(ReadDib32(dib) ?? DecodeBmp(dib)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    // 32-bit pictures by hand, so a V5 header's alpha is kept and an unused alpha byte isn't
    private static BitmapSource? ReadDib32(byte[] dib)
    {
        var headerSize = BitConverter.ToInt32(dib, 0);
        var width = BitConverter.ToInt32(dib, 4);
        var height = BitConverter.ToInt32(dib, 8);
        var bits = BitConverter.ToInt16(dib, 14);
        var compression = BitConverter.ToInt32(dib, 16);
        if (bits != 32 || compression is not (0 or 3) || width <= 0 || height == 0) return null;
        var offset = headerSize;
        if (compression == 3)
        {
            var masks = headerSize >= 52 ? 40 : headerSize;
            if (headerSize == 40) offset += 12;
            if (dib.Length < masks + 12) return null;
            if ((BitConverter.ToUInt32(dib, masks), BitConverter.ToUInt32(dib, masks + 4), BitConverter.ToUInt32(dib, masks + 8))
                != (0x00FF0000u, 0x0000FF00u, 0x000000FFu)) return null;
        }
        var alphaMask = headerSize >= 56 ? BitConverter.ToUInt32(dib, 52) : 0;
        offset += BitConverter.ToInt32(dib, 32) * 4;
        var rows = Math.Abs(height);
        var stride = width * 4;
        if (offset < 0 || offset + (long)stride * rows > dib.Length) throw new InvalidDataException("The picture on the clipboard couldn't be read.");
        var pixels = new byte[stride * rows];
        for (var y = 0; y < rows; y++)
            Buffer.BlockCopy(dib, offset + (height > 0 ? rows - 1 - y : y) * stride, pixels, y * stride, stride);
        var alpha = alphaMask == 0xFF000000 && HasAlpha(pixels);
        var source = BitmapSource.Create(width, rows, 96, 96, alpha ? PixelFormats.Bgra32 : PixelFormats.Bgr32, null, pixels, stride);
        source.Freeze();
        return source;
    }

    private static bool HasAlpha(byte[] pixels)
    {
        for (var i = 3; i < pixels.Length; i += 4)
            if (pixels[i] != 0) return true;
        return false;
    }

    private static BitmapSource DecodeBmp(byte[] dib)
    {
        var headerSize = BitConverter.ToInt32(dib, 0);
        var bits = BitConverter.ToInt16(dib, 14);
        var compression = BitConverter.ToInt32(dib, 16);
        var colors = BitConverter.ToInt32(dib, 32);
        if (colors == 0 && bits <= 8) colors = 1 << bits;
        var masks = compression == 3 && headerSize == 40 ? 12 : 0;
        var file = new byte[14 + dib.Length];
        file[0] = (byte)'B';
        file[1] = (byte)'M';
        BitConverter.TryWriteBytes(file.AsSpan(2), file.Length);
        BitConverter.TryWriteBytes(file.AsSpan(10), 14 + headerSize + masks + colors * 4);
        dib.CopyTo(file, 14);
        var decoder = new BmpBitmapDecoder(new MemoryStream(file), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        return decoder.Frames[0];
    }

    // never overwrites; a name taken since it was picked fails
    public static string Write(string folder, string name, byte[] bytes)
    {
        var path = Path.Combine(folder, name);
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream) stream.Write(bytes);
        }
        catch
        {
            try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
        ShellNotify.Created(path, false);
        return path;
    }

    // a folder that needs elevation: a temp file copied in by the shell, which shows the UAC prompt
    public static async Task<(FileOpResult Result, string? Path)> WriteThroughShellAsync(Pidl folder, string name, byte[] bytes, IntPtr owner)
    {
        var temp = await Task.Run(() =>
        {
            var dir = Directory.CreateTempSubdirectory("ExplorerPlus-paste-").FullName;
            File.WriteAllBytes(Path.Combine(dir, name), bytes);
            return dir;
        });
        try
        {
            var item = await StaWorkerPool.General.Run(() => ShellNative.Parse(Path.Combine(temp, name)));
            var log = new FileOpLog();
            // the shell's own copy, so the file gets the folder's permissions
            var result = await FileOperations.CopyAsync([item], folder, owner, renameOnCollision: true, log: log);
            return (result, log.TopLevel(FileOpKind.Copy).Select(e => e.Result).FirstOrDefault(r => r is not null));
        }
        finally
        {
            await Task.Run(() =>
            {
                try { Directory.Delete(temp, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            });
        }
    }
}
