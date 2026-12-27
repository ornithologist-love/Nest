using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Snap.Interop;

internal static class WindowsImageClipboard
{
    private const uint DibFormat = 8;
    private const uint MoveableMemory = 2;
    private static readonly uint PngFormat = RegisterClipboardFormat("PNG");
    private static readonly uint PngMimeFormat = RegisterClipboardFormat("image/png");

    internal static async Task<bool> CopyAsync(nint owner, Bitmap image)
    {
        nint dib = 0, png = 0, pngMime = 0;
        try
        {
            dib = CreateDib(image);
            using var encoded = new MemoryStream();
            image.Save(encoded, PngBitmapEncoderOptions.Default);
            int length = checked((int)encoded.Length);
            var bytes = encoded.GetBuffer();
            png = CreateBlock(length, data => Marshal.Copy(bytes, 0, data, length));
            pngMime = CreateBlock(length, data => Marshal.Copy(bytes, 0, data, length));

            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (OpenClipboard(owner))
                {
                    try
                    {
                        // Publishing CF_DIB lets Windows synthesize a color CF_BITMAP for legacy readers.
                        if (EmptyClipboard() && Publish(DibFormat, ref dib))
                        {
                            Publish(PngFormat, ref png);
                            Publish(PngMimeFormat, ref pngMime);
                            return true;
                        }
                    }
                    finally { CloseClipboard(); }
                }
                if (attempt < 4) await Task.Delay(80);
            }
            return false;
        }
        finally
        {
            if (dib != 0) GlobalFree(dib);
            if (png != 0) GlobalFree(png);
            if (pngMime != 0) GlobalFree(pngMime);
        }
    }

    private static unsafe nint CreateDib(Bitmap image)
    {
        var size = image.PixelSize;
        int headerSize = sizeof(NativeMethods.BitmapInfoHeader);
        int stride = checked(size.Width * 4);
        int length = checked(stride * size.Height);
        return CreateBlock(checked(headerSize + length), data =>
        {
            *(NativeMethods.BitmapInfoHeader*)data = new NativeMethods.BitmapInfoHeader
            {
                Size = (uint)headerSize,
                Width = size.Width,
                Height = -size.Height,
                Planes = 1,
                BitCount = 32,
                SizeImage = (uint)length
            };
            using var pixels = new LockedFramebuffer(data + headerSize, size, stride, image.Dpi,
                PixelFormat.Bgra8888, AlphaFormat.Opaque, null);
            image.CopyPixels(pixels);
        });
    }

    private static nint CreateBlock(int length, Action<nint> fill)
    {
        nint memory = GlobalAlloc(MoveableMemory, (nuint)length);
        if (memory == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            nint data = GlobalLock(memory);
            if (data == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            try { fill(data); }
            finally { GlobalUnlock(memory); }
            return memory;
        }
        catch
        {
            GlobalFree(memory);
            throw;
        }
    }

    private static bool Publish(uint format, ref nint memory)
    {
        if (format == 0 || SetClipboardData(format, memory) == 0) return false;
        memory = 0; // Windows owns the memory after SetClipboardData succeeds.
        return true;
    }

    [DllImport("user32.dll")]
    private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")]
    private static extern bool EmptyClipboard();
    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();
    [DllImport("user32.dll")]
    private static extern nint SetClipboardData(uint format, nint memory);
    [DllImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormat(string format);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalAlloc(uint flags, nuint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(nint memory);
    [DllImport("kernel32.dll")]
    private static extern nint GlobalFree(nint memory);
}
