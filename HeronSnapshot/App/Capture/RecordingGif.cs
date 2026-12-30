using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using Snap.Interop;

namespace Snap.Capture;

internal static class RecordingGif
{
    internal const int MaxSeconds = 10;
    internal static string LimitMessage => Tr("recording.gifTooLong", MaxSeconds);
    private const int MaxEdge = 640;
    private const int FramesPerSecond = 10;
    private const int Centisecond = (int)TimeSpan.TicksPerMillisecond * 10;
    private const long FrameTicks = TimeSpan.TicksPerSecond / FramesPerSecond;
    private const uint VideoStream = DecodedVideoFrame.VideoStream;
    private static readonly Guid DurationKey = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");

    internal static bool IsTooLong(TimeSpan duration) => duration > TimeSpan.FromSeconds(MaxSeconds);

    internal static void Export(string source, string destination)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".{Guid.NewGuid():N}.tmp");
        MediaFoundation.Check(MediaFoundation.CoInitializeEx(IntPtr.Zero, 0), Tr("media.gifCom"));
        try
        {
            MediaFoundation.Check(MediaFoundation.MFStartup(MediaFoundation.Version, 0), Tr("media.gifStart"));
            try { Convert(source, temporary); }
            finally { _ = MediaFoundation.MFShutdown(); }
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            MediaFoundation.CoUninitialize();
            File.Delete(temporary);
        }
    }

    private static void Convert(string source, string destination)
    {
        IntPtr reader = default, actual = default;
        try
        {
            reader = DecodedVideoFrame.OpenRgb32Video(source);
            long duration = ReadDuration(reader).Ticks;
            MediaFoundation.Check(MediaFoundation.Method<MediaFoundation.GetReaderMediaTypeMethod>(reader, 6)(reader, VideoStream, out actual), Tr("media.gifFormat"));
            var (width, height) = DecodedVideoFrame.GetFrameSize(actual);
            var aperture = DecodedVideoFrame.GetDisplayAperture(actual, width, height);
            var pixels = new byte[checked(width * height * 4)];
            double scale = Math.Min(1, (double)MaxEdge / Math.Max(aperture.Width, aperture.Height));
            int gifWidth = Math.Max(1, (int)Math.Round(aperture.Width * scale));
            int gifHeight = Math.Max(1, (int)Math.Round(aperture.Height * scale));
            using var image = new Bitmap(gifWidth, gifHeight, PixelFormat.Format24bppRgb);
            using var graphics = Graphics.FromImage(image);
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            using var output = File.Open(destination, FileMode.CreateNew, FileAccess.Write);
            using var gif = new BinaryWriter(output);
            WriteHeader(gif, gifWidth, gifHeight);

            var read = MediaFoundation.Method<MediaFoundation.ReadSampleMethod>(reader, 9);
            long frameStart = 0;
            bool hasFrame = false;
            while (true)
            {
                var hr = read(reader, VideoStream, 0, out _, out var flags, out long timestamp, out var sample);
                try
                {
                    MediaFoundation.Check(hr, Tr("media.gifDecode"));
                    if ((flags & 1) != 0) throw new InvalidDataException(Tr("recording.gifDecodeFailed"));
                    if ((flags & 2) != 0 || timestamp >= duration) break;
                    if (sample == IntPtr.Zero || (hasFrame && timestamp < frameStart + FrameTicks)) continue;
                    if (hasFrame)
                    {
                        long next = timestamp / FrameTicks * FrameTicks;
                        WriteFrame(gif, image, next - frameStart);
                        frameStart = next;
                    }
                    DrawFrame(graphics, image.Size, sample, actual, width, height, aperture, pixels);
                    hasFrame = true;
                }
                finally { MediaFoundation.Release(ref sample); }
            }
            if (!hasFrame) throw new InvalidDataException(Tr("recording.gifNoFrames"));
            WriteFrame(gif, image, duration - frameStart);
            gif.Write((byte)0x3b);
        }
        finally
        {
            MediaFoundation.Release(ref actual);
            MediaFoundation.Release(ref reader);
        }
    }

    private static unsafe TimeSpan ReadDuration(IntPtr reader)
    {
        // PROPVARIANT is 24 bytes on x64. VT_UI8 stores the 100-ns duration at offset 8.
        Span<byte> variant = stackalloc byte[24];
        variant.Clear();
        var key = DurationKey;
        fixed (byte* pointer = variant)
        {
            try
            {
                MediaFoundation.Check(MediaFoundation.Method<GetPresentationAttribute>(reader, 12)
                    (reader, uint.MaxValue, in key, (IntPtr)pointer), Tr("media.gifDuration"));
                if (*(ushort*)pointer != 21 || *(long*)(pointer + 8) <= 0)
                    throw new InvalidDataException(Tr("recording.gifDurationFailed"));
                var duration = TimeSpan.FromTicks(*(long*)(pointer + 8));
                if (IsTooLong(duration)) throw new InvalidDataException(LimitMessage);
                return duration;
            }
            finally { _ = PropVariantClear((IntPtr)pointer); }
        }
    }

    private static unsafe void DrawFrame(Graphics graphics, Size outputSize, IntPtr sample, IntPtr type,
        int width, int height, Avalonia.PixelRect aperture, byte[] pixels)
    {
        IntPtr buffer = default;
        try
        {
            MediaFoundation.Check(MediaFoundation.Method<MediaFoundation.GetPointerMethod>(sample, 41)(sample, out buffer), Tr("media.gifBuffer"));
            DecodedVideoFrame.CopyDecodedRgb32(buffer, type, width, height, pixels);
            fixed (byte* scan = pixels)
            {
                using var frame = new Bitmap(width, height, width * 4, PixelFormat.Format32bppRgb, (IntPtr)scan);
                graphics.DrawImage(frame, new Rectangle(Point.Empty, outputSize),
                    new Rectangle(aperture.X, aperture.Y, aperture.Width, aperture.Height), GraphicsUnit.Pixel);
            }
        }
        finally { MediaFoundation.Release(ref buffer); }
    }

    private static void WriteHeader(BinaryWriter gif, int width, int height)
    {
        gif.Write("GIF89a"u8);
        gif.Write((ushort)width);
        gif.Write((ushort)height);
        gif.Write(new byte[] { 0x70, 0, 0, 0x21, 0xff, 11 });
        gif.Write("NETSCAPE2.0"u8);
        gif.Write(new byte[] { 3, 1, 0, 0, 0 }); // Loop forever.
    }

    private static void WriteFrame(BinaryWriter gif, Bitmap bitmap, long duration)
    {
        // Let GDI+ quantize and compress each image. In the animation each image carries its own palette.
        using var encoded = new MemoryStream();
        bitmap.Save(encoded, ImageFormat.Gif);
        var frame = encoded.GetBuffer().AsSpan(0, (int)encoded.Length);
        int globalFlags = frame[10];
        int globalSize = PaletteSize(globalFlags);
        int index = 13 + globalSize;
        while (frame[index] == 0x21) index = SkipBlocks(frame, index + 2);
        if (frame[index] != 0x2c) throw new InvalidDataException(Tr("recording.gifFrameFailed"));
        int imageFlags = frame[index + 9];
        int localSize = PaletteSize(imageFlags);
        var palette = localSize > 0 ? frame.Slice(index + 10, localSize) : frame.Slice(13, globalSize);
        if (palette.IsEmpty) throw new InvalidDataException(Tr("recording.gifPaletteMissing"));
        int dataStart = index + 10 + localSize;
        int end = SkipBlocks(frame, dataStart + 1);
        ushort delay = (ushort)Math.Max(2, Math.Round((double)duration / Centisecond));
        gif.Write(new byte[] { 0x21, 0xf9, 4, 0x04 });
        gif.Write(delay);
        gif.Write((ushort)0);
        gif.Write(frame.Slice(index, 9));
        gif.Write((byte)(0x80 | (imageFlags & 0x40) | ((localSize > 0 ? imageFlags : globalFlags) & 7)));
        gif.Write(palette);
        gif.Write(frame[dataStart..end]);
    }

    private static int PaletteSize(int flags) => (flags & 0x80) == 0 ? 0 : 3 << ((flags & 7) + 1);

    private static int SkipBlocks(ReadOnlySpan<byte> frame, int index)
    {
        while (frame[index] != 0) index += frame[index] + 1;
        return index + 1;
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int PropVariantClear(IntPtr value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetPresentationAttribute(IntPtr self, uint stream, in Guid key, IntPtr value);
}
