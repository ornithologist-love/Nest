using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using RapidOcrNet;
using SkiaSharp;

namespace Snap;

// Adapted from iPrtSc RapidOcrBackend (MIT). Use PP-OCRv5's Chinese/English
// recognizer and keep the model sessions warm for subsequent captures.
internal static class CaptureOcr
{
    private static readonly object Gate = new();
    private static RapidOcr? engine;
    private static nint nativeRuntime;
    private static readonly RapidOcrOptions Options = RapidOcrOptions.Default with { DoAngle = false, MostAngle = false };

    internal static async Task<string> RecognizeAsync(Bitmap image, CancellationToken token)
    {
        using var png = new MemoryStream();
        image.Save(png, PngBitmapEncoderOptions.Default);
        var bytes = png.ToArray();
        return await Task.Run(async () =>
        {
            var directory = await SnapshotPaths.OcrDirectoryAsync(token).ConfigureAwait(false);
            return Recognize(directory, bytes);
        }, token).ConfigureAwait(false);
    }

    private static string Recognize(string directory, byte[] png)
    {
        using var bitmap = SKBitmap.Decode(png) ?? throw new InvalidOperationException(Tr("ocr.imageUnreadable"));
        lock (Gate)
        {
            engine ??= CreateEngine(directory);
            return engine.Detect(bitmap, Options).StrRes.Trim();
        }
    }

    private static RapidOcr CreateEngine(string directory)
    {
        if (nativeRuntime == 0)
        {
            // Keep the native library loaded for the lifetime of the OCR sessions.
            nativeRuntime = LoadLibraryEx(Path.Combine(directory, "onnxruntime.dll"), 0, 0x1100);
            if (nativeRuntime == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), Tr("ocr.runtimeFailed"));
        }
        string packaged = Path.Combine(directory, RapidOcr.ModelsFolderName, RapidOcr.ModelsVersion);
        string chinese = Path.Combine(directory, "models", "ch");
        var result = new RapidOcr();
        try
        {
            result.InitModels(
                Path.Combine(packaged, RapidOcr.DefaultDetModelPath),
                Path.Combine(packaged, RapidOcr.DefaultClsModelPath),
                Path.Combine(chinese, "ch_PP-OCRv5_rec_mobile.onnx"),
                Path.Combine(chinese, "ppocrv5_dict.txt"));
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadLibraryEx(string path, nint file, uint flags);
}
