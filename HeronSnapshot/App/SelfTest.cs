using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using AvaloniaBitmap = Avalonia.Media.Imaging.Bitmap;
using Snap.Capture;
using Snap.Interop;
using Bitmap = System.Drawing.Bitmap;
using DrawingColor = System.Drawing.Color;
using DrawingRectangle = System.Drawing.Rectangle;

namespace Snap;

/// <summary>Deterministic local checks. All image/video pixels are generated in memory.</summary>
internal static class SelfTest
{
    internal static int Run()
    {
        AppBuilder.Configure<Application>().UseWin32().UseSkia().UseHarfBuzz().SetupWithoutStarting();
        var directory = Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, "artifacts", "self-test"));
        var report = new List<string>
        {
            "Snap self-test",
            $"Started: {DateTimeOffset.UtcNow:O}",
            "Image source: synthetic pixels only; no desktop image is captured."
        };
        var failures = 0;
        var passed = 0;
        try
        {
            Directory.CreateDirectory(directory);
            // [Anchor("HeronSnapshot/README.md#how-to-run")]
            RunCase("Tray GC does not read memory or collect while active or newly idle", () =>
            {
                long delay = TrayMemoryBudget.IdleMilliseconds;
                int reads = 0, collections = 0;
                var budget = new TrayMemoryBudget(0, () => { reads++; return 64 * 1024 * 1024; }, () => collections++);
                Require(budget.Check(delay * 2, idle: false) == null, "An active tray attempted GC.");
                budget.MarkActivity(delay * 2);
                Require(budget.Check(delay * 3 - 1, idle: true) == null && reads == 0 && collections == 0,
                    "Recent activity did not restart the idle interval.");
                Require(budget.Check(delay * 3, idle: true) != null && collections == 1,
                    "An idle, over-budget tray did not collect.");
            });

            // [Anchor("HeronSnapshot/README.md#how-to-run")]
            RunCase("Tray GC requires a private-commit reading over budget and honors cooldown", () =>
            {
                long now = TrayMemoryBudget.IdleMilliseconds;
                ulong? commit = null;
                const ulong under = 1024 * 1024, over = 64 * 1024 * 1024;
                var budget = new TrayMemoryBudget(0, () => commit, () => commit = under);
                Require(budget.Check(now, idle: true) == null, "A missing memory counter triggered GC.");
                commit = under;
                Require(budget.Check(now, idle: true) == null, "An under-budget tray collected.");
                commit = over;
                Require(budget.Check(now, idle: true) == (over, under), "The collection did not report before and after commit.");
                commit = over;
                long next = now + TrayMemoryBudget.CooldownMilliseconds;
                Require(budget.Check(next - 1, idle: true) == null && commit == over, "The tray recollected during cooldown.");
                Require(budget.Check(next, idle: true) != null && commit == under, "The expired cooldown suppressed GC.");
            });

            RunCase("Initial area is the centered quarter of a display", () =>
                Equal(new Rect(720, 405, 480, 270), SelectionGeometry.Initial(new CaptureRect(0, 0, 1920, 1080))));

            RunCase("Initial area preserves negative display coordinates", () =>
                Equal(new Rect(-1200, -675, 480, 270), SelectionGeometry.Initial(new CaptureRect(-1920, -1080, 1920, 1080))));

            RunCase("Clamp limits size, position, and minimum dimensions", () =>
            {
                var desktop = new Rect(0, 0, 1920, 1080);
                Equal(desktop, SelectionGeometry.Clamp(new Rect(-200, -100, 2500, 1500), desktop));
                Equal(new Rect(1919, 1079, 1, 1), SelectionGeometry.Clamp(new Rect(3000, 2000, 0, 0), desktop));
                Equal(new Rect(-1920, -1080, 500, 300), SelectionGeometry.Clamp(
                    new Rect(-2200, -1300, 500, 300), new Rect(-1920, -1080, 1920, 1080)));
            });

            RunCase("Reverse dragging creates the expected rectangle", () =>
                Equal(new Rect(200, 150, 400, 250), SelectionGeometry.Drag(new Rect(100, 100, 20, 20),
                    new Point(600, 400), new Point(200, 150), DragEdge.New, new Rect(0, 0, 1000, 800))));

            RunCase("Moving preserves size at desktop and negative-coordinate boundaries", () =>
            {
                Equal(new Rect(800, 680, 200, 120), SelectionGeometry.Drag(new Rect(100, 100, 200, 120),
                    new Point(150, 140), new Point(3000, 4000), DragEdge.Move, new Rect(0, 0, 1000, 800)));
                Equal(new Rect(-1920, -1080, 200, 100), SelectionGeometry.Drag(new Rect(-1800, -900, 200, 100),
                    new Point(-1700, -850), new Point(-5000, -5000), DragEdge.Move, new Rect(-1920, -1080, 1920, 1080)));
            });

            RunCase("Edge resize and hit testing handle corners and crossed edges", () =>
            {
                var original = new Rect(100, 100, 200, 100);
                var bounds = new Rect(0, 0, 1000, 800);
                Equal(new Rect(50, 40, 250, 160), SelectionGeometry.Drag(original,
                    new Point(100, 100), new Point(50, 40), DragEdge.Left | DragEdge.Top, bounds));
                Equal(new Rect(50, 100, 50, 100), SelectionGeometry.Drag(original,
                    new Point(300, 150), new Point(50, 150), DragEdge.Right, bounds));
                Require(SelectionGeometry.HitTest(original, new Point(101, 101), 4) == (DragEdge.Left | DragEdge.Top),
                    "The top-left corner did not expose both resize edges.");
                Require(SelectionGeometry.HitTest(original, new Point(200, 150), 4) == DragEdge.Move,
                    "The selection interior was not movable.");
                Require(SelectionGeometry.HitTest(original, new Point(500, 500), 4) == DragEdge.New,
                    "The exterior did not create a new selection.");
            });

            RunCase("Pixel crop rounds coordinates and stays within the physical desktop", () =>
            {
                var desktop = new CaptureRect(-1920, -1080, 3840, 2160);
                Require(SelectionGeometry.Pixels(new Rect(-1920.6, -1080.6, 5000, 4000), desktop) == desktop,
                    "An oversized crop did not clamp to the physical desktop.");
                Require(SelectionGeometry.Pixels(new Rect(-10.4, -5.6, 20.2, 30.2), desktop) == new CaptureRect(-10, -6, 20, 31),
                    "Fractional crop coordinates were not rounded consistently.");
                Require(SelectionGeometry.Pixels(new Rect(5000, 5000, 10, 10), desktop) == new CaptureRect(1919, 1079, 1, 1),
                    "An out-of-range crop did not keep the minimum one-pixel area.");
            });

            RunCase("Invalid capture dimensions fail before any screen API is called", () =>
            {
                // These are guard-path calls only. ValidateBounds throws before
                // bitmap allocation or access to a desktop device context.
                Throws<ArgumentOutOfRangeException>(() => { using var bitmap = DesktopCapture.CaptureBitmap(new CaptureRect(0, 0, 0, 10)); });
                Throws<ArgumentOutOfRangeException>(() => { using var bitmap = DesktopCapture.CaptureBitmap(new CaptureRect(0, 0, 10, -1)); });
                Throws<OverflowException>(() => { using var bitmap = DesktopCapture.CaptureBitmap(new CaptureRect(int.MaxValue, 0, 10, 10)); });
            });

            // [Anchor("HeronSnapshot/README.md#how-to-run")]
            RunCase("Recording controls fit outside the capture or stay hidden", () =>
            {
                var work = new PixelRect(-1920, -120, 1920, 1080);
                const int width = 424, height = 72;
                foreach (var capture in new[] { new CaptureRect(-1670, 180, 850, 400),
                    new CaptureRect(-1920, -300, 1080, 1380), new CaptureRect(0, -120, 1950, 1080) })
                {
                    var origin = RecordingIndicator.FindPosition(capture, work, width, height) ??
                        throw new InvalidOperationException("Controls must be available when there is room outside the capture.");
                    var panel = new PixelRect(origin, new PixelSize(width, height));
                    Require(work.Contains(panel), "Controls must stay in the monitor work area.");
                    Require(panel.Right <= capture.X || panel.X >= capture.Right ||
                        panel.Bottom <= capture.Y || panel.Y >= capture.Bottom, "Controls must not cover captured content.");
                }
                Require(RecordingIndicator.FindPosition(new CaptureRect(work.X, work.Y, work.Width, work.Height), work, width, height) is null,
                    "When the recording covers the work area the controls must remain in the tray.");
            });

            RunCase("Synthetic PNG saves and reloads with opaque red top and blue bottom", () =>
                CheckPng(Path.Combine(directory, "reference.png")));

            // [Anchor("HeronSnapshot/README.md#offline-ocr")]
            RunCase("Packaged OCR reads a locally generated image without a download", () =>
            {
                using var sample = new Bitmap(500, 100);
                using (var graphics = System.Drawing.Graphics.FromImage(sample))
                using (var font = new System.Drawing.Font("Arial", 48, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Pixel))
                {
                    graphics.Clear(DrawingColor.White);
                    graphics.DrawString("NEST 12345", font, System.Drawing.Brushes.Black, 24, 16);
                }
                using var png = new MemoryStream();
                sample.Save(png, ImageFormat.Png);
                png.Position = 0;
                using var image = new AvaloniaBitmap(png);
                var result = CaptureOcr.RecognizeAsync(image, CancellationToken.None).GetAwaiter().GetResult();
                Require(result.Replace(" ", "").Contains("12345", StringComparison.Ordinal), "OCR sample was unreadable.");
            });

            RunCase("Synthetic H.264 recording starts, stops, and finalizes an MP4", () =>
                CheckRecording(Path.Combine(directory, "sample.mp4"), report));

            RunCase("Windows decodes the MP4 at the correct size and orientation", () =>
                CheckDecodedRecording(Path.Combine(directory, "sample.mp4"), Path.Combine(directory, "decoded-frame.png"), report));
            RunCase("Short recording exports an animated GIF with the expected aspect and colors", () =>
                CheckRecordingGif(Path.Combine(directory, "sample.mp4"), Path.Combine(directory, "sample.gif")));
            RunCase("MP4 carries a decodable AAC track with the submitted PCM signal", () =>
                CheckSyntheticAudio(Path.Combine(directory, "audio-sample.mp4")));

            report.Add($"Result: {passed} passed; {failures} failed.");
        }
        catch (Exception error)
        {
            failures++;
            report.Add("FAIL self-test infrastructure");
            report.Add(error.ToString());
        }

        try
        {
            File.WriteAllLines(Path.Combine(directory, "results.txt"), report, new UTF8Encoding(false));
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        return failures == 0 ? 0 : 1;

        void RunCase(string name, Action test)
        {
            try
            {
                test();
                passed++;
                report.Add("PASS " + name);
            }
            catch (Exception error)
            {
                failures++;
                report.Add("FAIL " + name);
                report.Add(error.ToString());
            }
        }
    }

    private static void CheckRecordingGif(string source, string destination)
    {
        Task.Run(() => RecordingGif.Export(source, destination)).GetAwaiter().GetResult();
        using var gif = new Bitmap(destination);
        Require(gif.Width == 320 && gif.Height == 180, "GIF dimensions must match the visible MP4 frame.");
        Require(gif.GetFrameCount(FrameDimension.Time) > 1, "The exported GIF must contain multiple frames.");
        var top = gif.GetPixel(4, 4);
        var bottom = gif.GetPixel(4, gif.Height - 5);
        Require(top.R > top.B && bottom.B > bottom.R, "The GIF frame must preserve the video orientation and colors.");
        var limit = TimeSpan.FromSeconds(RecordingGif.MaxSeconds);
        Require(!RecordingGif.IsTooLong(limit) && RecordingGif.IsTooLong(limit.Add(TimeSpan.FromTicks(1))),
            "The GIF duration limit must include exactly 10 seconds.");
    }

    private static void CheckPng(string path)
    {
        using var source = CreateFrame(320, 180, 0);
        var data = source.LockBits(new DrawingRectangle(0, 0, source.Width, source.Height),
            ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        try
        {
            using var snapshot = new AvaloniaBitmap(Avalonia.Platform.PixelFormat.Bgra8888, AlphaFormat.Opaque,
                data.Scan0, new PixelSize(source.Width, source.Height), new Vector(96, 96), data.Stride);
            DesktopCapture.SavePng(snapshot, path);
        }
        finally { source.UnlockBits(data); }

        using var loaded = new Bitmap(path);
        Require(loaded.Width == 320 && loaded.Height == 180, "PNG dimensions changed during saving.");
        var top = loaded.GetPixel(4, 4);
        var bottom = loaded.GetPixel(4, 175);
        Require(top.A == 255 && top.R == 255 && top.G == 0 && top.B == 0, "PNG top-left should be opaque red.");
        Require(bottom.A == 255 && bottom.R == 0 && bottom.G == 0 && bottom.B == 255, "PNG bottom-left should be opaque blue.");
    }

    private static void CheckRecording(string path, List<string> report)
    {
        // This specific path is generated by the self-test and is replaced on reruns.
        if (File.Exists(path))
            File.Delete(path);
        var frames = 0;
        var includePointerWasForwarded = true;
        var dimensionsWereEven = true;
        using var recorder = new ScreenRecorder((bounds, includePointer) =>
        {
            includePointerWasForwarded &= includePointer;
            dimensionsWereEven &= bounds == new CaptureRect(-400, -200, 320, 180);
            return CreateFrame(bounds.Width, bounds.Height, Interlocked.Increment(ref frames));
        });

        Require(!recorder.IsRecording && recorder.Elapsed == TimeSpan.Zero, "Recorder should initially be idle.");
        Throws<ArgumentOutOfRangeException>(() => recorder.StartAsync(new CaptureRect(0, 0, 1, 180), false, path));
        Require(frames == 0, "Invalid dimensions should not request a frame.");

        recorder.StartAsync(new CaptureRect(-400, -200, 321, 181), true, path).GetAwaiter().GetResult();
        Require(recorder.IsRecording, "StartAsync returned before recording became active.");
        // GIF sampling is 10 Hz. Let the 30 Hz source produce half a second of frames
        // even if the encoder is briefly descheduled on a busy or newly started machine.
        bool produced = SpinWait.SpinUntil(() => Volatile.Read(ref frames) >= 16, TimeSpan.FromSeconds(8));
        recorder.StopAsync().GetAwaiter().GetResult();
        recorder.StopAsync().GetAwaiter().GetResult();
        Require(!recorder.IsRecording, "Recorder remained active after StopAsync.");
        Require(recorder.Elapsed > TimeSpan.Zero, "Elapsed recording time was not recorded.");
        Require(produced, "The recorder did not deliver enough synthetic frames for GIF sampling.");
        Require(includePointerWasForwarded, "The pointer option was not forwarded to the frame provider.");
        Require(dimensionsWereEven, "Odd dimensions were not cropped to an even H.264 frame.");
        var elapsed = recorder.Elapsed;
        Thread.Sleep(30);
        Require(recorder.Elapsed == elapsed, "Elapsed time continued advancing after recording stopped.");
        Throws<IOException>(() => recorder.StartAsync(new CaptureRect(0, 0, 320, 180), false, path));

        var boxes = ReadMp4Boxes(path);
        Require(boxes.Contains("ftyp"), "The output does not contain an MP4 file-type box.");
        Require(boxes.Contains("moov"), "The output lacks a finalized MP4 movie box.");
        Require(boxes.Contains("mdat"), "The output does not contain encoded video samples.");
        report.Add($"  Recording: {frames} frames provided; elapsed {elapsed.TotalMilliseconds:F0} ms; {new FileInfo(path).Length} bytes.");
        report.Add("  MP4 top-level boxes: " + string.Join(", ", boxes));
        report.Add("  Playback reference: red TOP, blue BOTTOM, moving white square.");
    }

    private static void CheckSyntheticAudio(string path)
    {
        const uint audioStream = 0xfffffffd;
        const int framesPerVideoSample = WasapiCapture.SampleRate / 30;
        var pcm = new short[framesPerVideoSample * WasapiCapture.Channels];
        nint reader = 0, type = 0, sample = 0, buffer = 0;
        bool comReady = false, mediaReady = false;
        try
        {
            MediaFoundation.Check(MediaFoundation.CoInitializeEx(0, 2), "Initialize AAC test COM");
            comReady = true;
            MediaFoundation.Check(MediaFoundation.MFStartup(MediaFoundation.Version, 0), "Initialize AAC test");
            mediaReady = true;
            File.Delete(path);
            using (var writer = new MediaFoundationWriter(path, 320, 180, 30, includeAudio: true))
            using (var frame = CreateFrame(320, 180, 0))
            {
                for (int index = 0; index < 15; index++)
                {
                    long timestamp = index * TimeSpan.TicksPerSecond / 30;
                    long duration = (index + 1) * TimeSpan.TicksPerSecond / 30 - timestamp;
                    writer.WriteFrame(frame, timestamp, duration);
                    int firstFrame = index * framesPerVideoSample;
                    for (int i = 0; i < framesPerVideoSample; i++)
                        pcm[2 * i] = pcm[2 * i + 1] =
                            (short)(8000 * Math.Sin((firstFrame + i) * 2 * Math.PI * 440 / WasapiCapture.SampleRate));
                    writer.WriteAudio(pcm, firstFrame, framesPerVideoSample);
                }
                writer.Complete();
            }

            MediaFoundation.Check(MediaFoundation.MFCreateSourceReaderFromURL(path, 0, out reader), "Open AAC test MP4");
            MediaFoundation.Check(MediaFoundation.Method<MediaFoundation.SetStreamSelectionMethod>(reader, 4)
                (reader, 0xfffffffe, 0), "Deselect MP4 streams");
            MediaFoundation.Check(MediaFoundation.Method<MediaFoundation.SetStreamSelectionMethod>(reader, 4)
                (reader, audioStream, 1), "Select recorded audio");
            MediaFoundation.Check(MediaFoundation.MFCreateMediaType(out type), "Create decoded PCM format");
            MediaFoundation.SetGuid(type, MediaFoundation.MajorType, new Guid("73647561-0000-0010-8000-00aa00389b71"));
            MediaFoundation.SetGuid(type, MediaFoundation.Subtype, new Guid("00000001-0000-0010-8000-00aa00389b71"));
            MediaFoundation.Check(MediaFoundation.Method<MediaFoundation.SetReaderMediaTypeMethod>(reader, 7)
                (reader, audioStream, 0, type), "Decode recorded audio as PCM");
            for (int attempt = 0; attempt < 24; attempt++)
            {
                MediaFoundation.Check(MediaFoundation.Method<MediaFoundation.ReadSampleMethod>(reader, 9)
                    (reader, audioStream, 0, out _, out uint flags, out _, out sample), "Read recorded AAC sample");
                if (sample == 0)
                {
                    if ((flags & 2) != 0) break;
                    continue;
                }

                MediaFoundation.Check(MediaFoundation.Method<MediaFoundation.GetPointerMethod>(sample, 41)(sample, out buffer), "Get PCM buffer");
                MediaFoundation.Check(MediaFoundation.Method<MediaFoundation.LockBufferMethod>(buffer, 3)
                    (buffer, out nint samples, out _, out uint length), "Lock PCM buffer");
                try
                {
                    for (int offset = 0; offset + sizeof(short) <= length; offset += sizeof(short))
                        if (Math.Abs((int)Marshal.ReadInt16(samples, offset)) > 2000) return;
                }
                finally
                {
                    MediaFoundation.Method<MediaFoundation.SimpleMethod>(buffer, 4)(buffer);
                    MediaFoundation.Release(ref buffer);
                    MediaFoundation.Release(ref sample);
                }
            }
            Require(false, "The exported audio did not preserve the synthetic tone.");
        }
        finally
        {
            MediaFoundation.Release(ref buffer);
            MediaFoundation.Release(ref sample);
            MediaFoundation.Release(ref type);
            MediaFoundation.Release(ref reader);
            if (mediaReady) MediaFoundation.MFShutdown();
            if (comReady) MediaFoundation.CoUninitialize();
        }
    }

    private static void CheckDecodedRecording(string path, string framePath, List<string> report)
    {
        using var poster = Task.Run(() => DecodedVideoFrame.LoadFirst(path)).GetAwaiter().GetResult();
        DesktopCapture.SavePng(poster, framePath);
        using var bitmap = new Bitmap(framePath);
        Require(bitmap.Width == 320 && bitmap.Height == 180, "The preview must use the visible MP4 dimensions.");
        var top = bitmap.GetPixel(4, 4);
        var bottom = bitmap.GetPixel(4, bitmap.Height - 5);
        report.Add($"  Decoded preview: {bitmap.Width} × {bitmap.Height}; top {top}; bottom {bottom}.");
        Require(top.R > 180 && top.G < 80 && top.B < 80 && bottom.B > 180 && bottom.G < 80 && bottom.R < 80,
            "The preview must preserve the video's red top and blue bottom.");
    }
    private static List<string> ReadMp4Boxes(string path)
    {
        using var stream = File.OpenRead(path);
        var boxes = new List<string>();
        Span<byte> header = stackalloc byte[8];
        while (stream.Position < stream.Length)
        {
            var start = stream.Position;
            Require(stream.Length - start >= 8, "MP4 ends with an incomplete box header.");
            stream.ReadExactly(header);
            ulong size = BinaryPrimitives.ReadUInt32BigEndian(header);
            var type = Encoding.ASCII.GetString(header[4..8]);
            var headerSize = 8;
            if (size == 1)
            {
                Require(stream.Length - stream.Position >= 8, "MP4 ends with an incomplete extended box size.");
                stream.ReadExactly(header);
                size = BinaryPrimitives.ReadUInt64BigEndian(header);
                headerSize = 16;
            }
            else if (size == 0)
            {
                size = (ulong)(stream.Length - start);
            }
            Require(size >= (ulong)headerSize && size <= (ulong)(stream.Length - start), "An MP4 box has an invalid size.");
            if (type is "moov" or "mdat")
                Require(size > (ulong)headerSize, $"The MP4 {type} box is empty.");
            boxes.Add(type);
            stream.Position = checked(start + (long)size);
        }
        return boxes;
    }

    private static Bitmap CreateFrame(int width, int height, int frame)
    {
        var bitmap = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        try
        {
            using var graphics = System.Drawing.Graphics.FromImage(bitmap);
            using var red = new System.Drawing.SolidBrush(DrawingColor.Red);
            using var blue = new System.Drawing.SolidBrush(DrawingColor.Blue);
            graphics.FillRectangle(red, 0, 0, width, height / 2);
            graphics.FillRectangle(blue, 0, height / 2, width, height - height / 2);
            using var font = new System.Drawing.Font("Segoe UI", 16, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Pixel);
            using var white = new System.Drawing.SolidBrush(DrawingColor.White);
            graphics.DrawString("TOP — Snap synthetic test", font, white, 16, 18);
            graphics.DrawString("BOTTOM — no screen captured", font, white, 16, height / 2 + 18);
            graphics.FillRectangle(white, 16 + (frame * 7) % Math.Max(1, width - 48), height / 2 - 12, 24, 24);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private static void Equal(Rect expected, Rect actual) =>
        Require(expected == actual, $"Expected {expected}; received {actual}.");

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
