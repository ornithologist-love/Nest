using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Snap.Interop;

namespace Snap.Capture;

internal interface IRecording : IDisposable
{
    event EventHandler<Exception>? Failed;
    bool IsPaused { get; }
    Task StartAsync(CaptureRect bounds, bool includePointer, string outputPath, RecordingAudioSources audio);
    Task StopAsync();
    void Pause();
    void Resume();
}

internal sealed class WindowRecorder : IRecording
{
    private readonly WindowInfo window;
    private readonly ScreenRecorder recorder;
    private Timer? monitor;

    internal WindowRecorder(WindowInfo window)
    {
        this.window = window;
        recorder = new ScreenRecorder(CaptureFrame);
    }

    public event EventHandler<Exception>? Failed
    {
        add => recorder.Failed += value;
        remove => recorder.Failed -= value;
    }

    internal event EventHandler? CaptureEnded;
    public bool IsPaused => recorder.IsPaused;
    public void Pause() => recorder.Pause();
    public void Resume() => recorder.Resume();

    public async Task StartAsync(CaptureRect bounds, bool includePointer, string outputPath, RecordingAudioSources audio)
    {
        SetForegroundWindow(window.Handle);
        await recorder.StartAsync(bounds, includePointer, outputPath, audio);
        monitor = new Timer(_ =>
        {
            if (!NativeMethods.IsWindow(window.Handle))
                CaptureEnded?.Invoke(this, EventArgs.Empty);
        }, null, 300, 300);
    }

    public Task StopAsync()
    {
        monitor?.Dispose();
        return recorder.StopAsync();
    }

    private Bitmap CaptureFrame(CaptureRect bounds, bool includePointer)
    {
        var area = bounds;
        if (NativeMethods.DwmGetWindowRect(window.Handle, NativeMethods.DwmwaExtendedFrameBounds,
                out var current, Marshal.SizeOf<NativeMethods.Rect>()) >= 0)
        {
            area = bounds with { X = current.Left, Y = current.Top };
            if (current.Right - current.Left == bounds.Width && current.Bottom - current.Top == bounds.Height &&
                DesktopCapture.TryCaptureWindowBitmap(window with { Bounds = area }, out var captured, includePointer))
                return captured;
        }

        return DesktopCapture.CaptureBitmap(area, includePointer);
    }

    public void Dispose()
    {
        monitor?.Dispose();
        recorder.Dispose();
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
}
