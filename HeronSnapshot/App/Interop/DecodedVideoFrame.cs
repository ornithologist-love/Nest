using System;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Snap.Interop;

internal static class DecodedVideoFrame
{
    internal const uint VideoStream = 0xfffffffc;
    private static readonly Guid VideoProcessing = new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");

    internal static IntPtr OpenRgb32Video(string path)
    {
        IntPtr attributes = default, reader = default, format = default;
        try
        {
            MediaFoundation.Check(MediaFoundation.MFCreateAttributes(out attributes, 1), "Create video decoder attributes");
            MediaFoundation.SetUInt32(attributes, VideoProcessing, 1);
            MediaFoundation.Check(MediaFoundation.MFCreateSourceReaderFromURL(path, attributes, out reader), "Open MP4 video");
            var select = MediaFoundation.Method<MediaFoundation.SetStreamSelectionMethod>(reader, 4);
            MediaFoundation.Check(select(reader, 0xfffffffe, 0), "Disable extra MP4 streams");
            MediaFoundation.Check(select(reader, VideoStream, 1), "Select MP4 video stream");
            MediaFoundation.Check(MediaFoundation.MFCreateMediaType(out format), "Create decoded frame format");
            MediaFoundation.SetGuid(format, MediaFoundation.MajorType, MediaFoundation.Video);
            MediaFoundation.SetGuid(format, MediaFoundation.Subtype, MediaFoundation.Rgb32);
            MediaFoundation.Check(MediaFoundation.Method<MediaFoundation.SetReaderMediaTypeMethod>(reader, 7)
                (reader, VideoStream, IntPtr.Zero, format), "Decode RGB32 video");
            return reader;
        }
        catch
        {
            MediaFoundation.Release(ref reader);
            throw;
        }
        finally
        {
            MediaFoundation.Release(ref format);
            MediaFoundation.Release(ref attributes);
        }
    }

    internal static unsafe Bitmap LoadFirst(string path)
    {
        MediaFoundation.Check(MediaFoundation.CoInitializeEx(IntPtr.Zero, 0), "Initialize preview decoder COM");
        try
        {
            MediaFoundation.Check(MediaFoundation.MFStartup(MediaFoundation.Version, 0), "Start preview decoder");
            IntPtr reader = default, sample = default, type = default, buffer = default;
            try
            {
                reader = OpenRgb32Video(path);
                var read = MediaFoundation.Method<MediaFoundation.ReadSampleMethod>(reader, 9);
                do
                {
                    MediaFoundation.Check(read(reader, VideoStream, 0, out _, out var flags, out _, out sample), "Read first MP4 frame");
                    Require((flags & 3) == 0, "The MP4 ended without a decodable first frame.");
                } while (sample == IntPtr.Zero);

                MediaFoundation.Check(MediaFoundation.Method<MediaFoundation.GetReaderMediaTypeMethod>(reader, 6)
                    (reader, VideoStream, out type), "Read preview frame format");
                var (width, height) = GetFrameSize(type);
                var aperture = GetDisplayAperture(type, width, height);
                MediaFoundation.Check(MediaFoundation.Method<MediaFoundation.GetPointerMethod>(sample, 41)
                    (sample, out buffer), "Read preview frame buffer");
                var pixels = new byte[checked(width * height * 4)];
                CopyDecodedRgb32(buffer, type, width, height, pixels);
                int rowBytes = aperture.Width * 4;
                if (aperture != new PixelRect(0, 0, width, height))
                {
                    var visiblePixels = new byte[checked(rowBytes * aperture.Height)];
                    for (var row = 0; row < aperture.Height; row++)
                        Buffer.BlockCopy(pixels, ((aperture.Y + row) * width + aperture.X) * 4,
                            visiblePixels, row * rowBytes, rowBytes);
                    pixels = visiblePixels;
                }
                fixed (byte* scan = pixels)
                    return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Opaque, (IntPtr)scan,
                        aperture.Size, new Vector(96, 96), rowBytes);
            }
            finally
            {
                MediaFoundation.Release(ref buffer);
                MediaFoundation.Release(ref type);
                MediaFoundation.Release(ref sample);
                MediaFoundation.Release(ref reader);
                _ = MediaFoundation.MFShutdown();
            }
        }
        finally { MediaFoundation.CoUninitialize(); }
    }

    internal static (int Width, int Height) GetFrameSize(IntPtr type)
    {
        var key = MediaFoundation.FrameSize;
        MediaFoundation.Check(MediaFoundation.Method<MediaFoundation.GetUInt64Method>(type, 8)
            (type, in key, out var size), "Read decoded frame dimensions");
        return (checked((int)(size >> 32)), checked((int)(size & uint.MaxValue)));
    }

    internal static PixelRect GetDisplayAperture(IntPtr type, int storageWidth, int storageHeight)
    {
        var areas = new[]
        {
            new Guid("d7388766-18fe-48c6-a177-ee894867c8c4"), // MF_MT_MINIMUM_DISPLAY_APERTURE
            new Guid("66758743-7e5f-400d-980a-aa8596c85696")  // MF_MT_GEOMETRIC_APERTURE
        };
        var memory = Marshal.AllocHGlobal(16); // MFVideoArea: two MFOffsets and one SIZE.
        try
        {
            foreach (var area in areas)
            {
                var key = area;
                var hr = MediaFoundation.Method<GetBlobMethod>(type, 15)(type, in key, memory, 16, out var size);
                if (hr < 0)
                    continue;
                Require(size == 16, "The decoder returned an invalid display aperture.");
                var xFraction = unchecked((ushort)Marshal.ReadInt16(memory, 0));
                var yFraction = unchecked((ushort)Marshal.ReadInt16(memory, 4));
                var x = Marshal.ReadInt16(memory, 2);
                var y = Marshal.ReadInt16(memory, 6);
                var width = Marshal.ReadInt32(memory, 8);
                var height = Marshal.ReadInt32(memory, 12);
                Require(xFraction == 0 && yFraction == 0, "The decoder returned a noninteger display aperture.");
                Require(x >= 0 && y >= 0 && width > 0 && height > 0 &&
                    (long)x + width <= storageWidth && (long)y + height <= storageHeight,
                    "The decoded display aperture lies outside the frame storage.");
                return new PixelRect(x, y, width, height);
            }
            return new PixelRect(0, 0, storageWidth, storageHeight);
        }
        finally
        {
            Marshal.FreeHGlobal(memory);
        }
    }

    internal static void CopyDecodedRgb32(IntPtr buffer, IntPtr mediaType, int width, int height, byte[] pixels)
    {
        var iid2D = new Guid("7dc9d5f9-9ed9-44ec-9bbf-0600bb589fbb");
        IntPtr buffer2D = IntPtr.Zero;
        bool locked = false;
        var rowBytes = checked(width * 4);
        try
        {
            var queryResult = Marshal.QueryInterface(buffer, ref iid2D, out buffer2D);
            IntPtr scanline;
            int pitch;
            if (queryResult >= 0)
            {
                // Lock2D returns the top row and its signed pitch. This preserves
                // the decoder's declared orientation, including bottom-up DIBs.
                MediaFoundation.Check(MediaFoundation.Method<Lock2DMethod>(buffer2D, 3)
                    (buffer2D, out scanline, out pitch), "Lock decoded 2D frame");
                locked = true;
            }
            else
            {
                MediaFoundation.Check(queryResult == unchecked((int)0x80004002) ? 0 : queryResult, "Query decoded 2D buffer");
                var strideKey = MediaFoundation.DefaultStride;
                var strideResult = MediaFoundation.Method<GetUInt32Method>(mediaType, 7)(mediaType, in strideKey, out var stride);
                if (strideResult >= 0)
                    pitch = unchecked((int)stride);
                else
                    MediaFoundation.Check(MFGetStrideForBitmapInfoHeader(22, (uint)width, out pitch), "Calculate decoded RGB32 stride");
                MediaFoundation.Check(MediaFoundation.Method<MediaFoundation.LockBufferMethod>(buffer, 3)
                    (buffer, out scanline, out var maxLength, out var currentLength), "Lock decoded frame");
                locked = true;
                var required = checked((long)Math.Abs(pitch) * (height - 1) + rowBytes);
                Require(required <= currentLength && required <= maxLength, "The decoded frame buffer is smaller than its declared dimensions.");
                if (pitch < 0)
                    scanline = IntPtr.Add(scanline, checked(-pitch * (height - 1)));
            }
            Require(Math.Abs((long)pitch) >= rowBytes, "The decoded frame stride is narrower than a row of pixels.");
            for (var row = 0; row < height; row++)
                Marshal.Copy(IntPtr.Add(scanline, checked(row * pitch)), pixels, row * rowBytes, rowBytes);
        }
        finally
        {
            if (locked)
            {
                var lockedBuffer = buffer2D == IntPtr.Zero ? buffer : buffer2D;
                _ = MediaFoundation.Method<MediaFoundation.SimpleMethod>(lockedBuffer, 4)(lockedBuffer);
            }
            MediaFoundation.Release(ref buffer2D);
        }
    }

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFGetStrideForBitmapInfoHeader(uint format, uint width, out int stride);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetUInt32Method(IntPtr self, in Guid key, out uint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetBlobMethod(IntPtr self, in Guid key, IntPtr buffer, uint bufferSize, out uint blobSize);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Lock2DMethod(IntPtr self, out IntPtr scanline, out int pitch);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
