using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Hisui.Pdf.App.Imaging;

/// <summary>
/// Puts an image on the Windows clipboard as CF_DIB plus the registered "PNG" format, rendered now.
/// </summary>
/// <remarks>
/// Avalonia 12.1.4 offers CF_BITMAP and CF_DIBV5 next to its correct CF_DIB and PNG, but renders the
/// first all black and the second empty. Because they are offered, Windows does not synthesize them
/// from the DIB, so apps that read them (Paint, WinForms, many chat clients) pasted a black image or
/// nothing. Offering only CF_DIB lets Windows synthesize CF_BITMAP and CF_DIBV5 itself. The data is
/// copied onto the clipboard, so it stays pasteable after the app closes.
/// </remarks>
[SupportedOSPlatform("windows")]
internal static class WindowsImageClipboard
{
    private const uint CF_DIB = 8;
    private const uint GMEM_MOVEABLE = 0x0002;
    private const int BitmapInfoHeaderSize = 40;

    /// <summary>Copies <paramref name="bgra"/> (top-down rows of <paramref name="stride"/> bytes) and its PNG.</summary>
    /// <returns>Whether the clipboard took the image.</returns>
    public static bool TrySetImage(nint owner, int width, int height, int stride, byte[] bgra, byte[] png)
    {
        if (!TryOpen(owner)) return false;
        try
        {
            if (!EmptyClipboard()) return false;
            var dibSet = SetGlobal(CF_DIB, BuildDib(width, height, stride, bgra));
            var pngFormat = RegisterClipboardFormat("PNG");
            var pngSet = pngFormat != 0 && SetGlobal(pngFormat, png);
            return dibSet || pngSet;
        }
        finally
        {
            CloseClipboard();
        }
    }

    /// <summary>A packed bottom-up 32-bit BI_RGB DIB, the layout every reader accepts, with opaque alpha.</summary>
    internal static byte[] BuildDib(int width, int height, int stride, byte[] bgra)
    {
        var rowBytes = width * 4;
        var dib = new byte[BitmapInfoHeaderSize + rowBytes * height];
        var header = dib.AsSpan(0, BitmapInfoHeaderSize);
        BitConverter.TryWriteBytes(header[0..], BitmapInfoHeaderSize); // biSize
        BitConverter.TryWriteBytes(header[4..], width);                 // biWidth
        BitConverter.TryWriteBytes(header[8..], height);                // biHeight > 0: bottom-up
        BitConverter.TryWriteBytes(header[12..], (short)1);             // biPlanes
        BitConverter.TryWriteBytes(header[14..], (short)32);            // biBitCount
        BitConverter.TryWriteBytes(header[16..], 0);                    // biCompression = BI_RGB
        BitConverter.TryWriteBytes(header[20..], rowBytes * height);    // biSizeImage
        for (var y = 0; y < height; y++)
        {
            var target = dib.AsSpan(BitmapInfoHeaderSize + (height - 1 - y) * rowBytes, rowBytes);
            bgra.AsSpan(y * stride, rowBytes).CopyTo(target);
            // BI_RGB's fourth byte is "reserved", but some readers take it as alpha: make it opaque.
            for (var x = 3; x < rowBytes; x += 4) target[x] = 0xFF;
        }
        return dib;
    }

    private static bool TryOpen(nint owner)
    {
        // Another process may hold the clipboard for a moment (clipboard history, a viewer): retry briefly.
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (OpenClipboard(owner)) return true;
            Thread.Sleep(30);
        }
        return false;
    }

    private static bool SetGlobal(uint format, byte[] data)
    {
        var hGlobal = GlobalAlloc(GMEM_MOVEABLE, (nuint)data.Length);
        if (hGlobal == 0) return false;
        var target = GlobalLock(hGlobal);
        if (target == 0)
        {
            GlobalFree(hGlobal);
            return false;
        }
        Marshal.Copy(data, 0, target, data.Length);
        GlobalUnlock(hGlobal);
        if (SetClipboardData(format, hGlobal) != 0) return true; // the clipboard owns it now
        GlobalFree(hGlobal);
        return false;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(nint hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetClipboardData(uint uFormat, nint hMem);

    [DllImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormat(string lpszFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalLock(nint hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(nint hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalFree(nint hMem);
}
