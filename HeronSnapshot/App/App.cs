using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Snap.Capture;
using Snap.Interop;

namespace Snap;

internal sealed partial class App : Application
{
    private readonly CancellationTokenSource lifetime = new();
    private static string initialCommand = "";
    private static Task<DesktopCapture.DesktopFrame>? initialDesktop;
    private IClassicDesktopStyleApplicationLifetime desktop = null!;
    private readonly DispatcherTimer idleCheck = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(600) };
    private OverlayWindow? overlay;
    private SnapshotSettingsWindow? settings;
    private IRecording? recorder;
    private RecordingIndicator? indicator;
    private RecordingFrameWindow? recordingFrame;
    private Task? finishingRecording;
    private bool busy, stopping, recordingPaused;
    private string? recordingPath;

    public App()
    {
        idleCheck.Tick += (_, _) =>
        {
            idleCheck.Stop();
            if (!busy && recorder == null && desktop.Windows.Count == 0) desktop.TryShutdown();
        };
    }

    internal static int RunCapture(string command)
    {
        initialCommand = command;
        if (command is "capture" or "toggleCapture") initialDesktop = Task.Run(DesktopCapture.FreezeDesktop);
        return AppBuilder.Configure<App>().UseWin32().UseSkia().UseHarfBuzz().With(new Win32PlatformOptions
        {
            RenderingMode = [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software]
        }).StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        if (L10n.Language == Heron.ClientControls.Localization.TextCatalog.English)
            foreach (var style in Styles)
                if (style is Semi.Avalonia.SemiTheme theme) theme.Locale = new System.Globalization.CultureInfo("en-US");
    }

    public override void OnFrameworkInitializationCompleted()
    {
        desktop = (IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!;
        desktop.Exit += (_, _) =>
        {
            idleCheck.Stop();
            lifetime.Cancel();
            lifetime.Dispose();
            recorder?.Dispose();
        };
        Dispatcher.UIThread.UnhandledException += (_, e) => { e.Handled = true; Report(e.Exception); };
        Dispatcher.UIThread.Post(() =>
        {
            _ = ListenAsync();
            DispatchCommand(initialCommand);
        });
        base.OnFrameworkInitializationCompleted();
    }

    private async Task ListenAsync()
    {
        var cancellation = lifetime.Token;
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                string? command;
                using (var pipe = new NamedPipeServerStream(CaptureTray.SessionPipe(Environment.ProcessId),
                           PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
                {
                    await pipe.WaitForConnectionAsync(cancellation);
                    using var reader = new StreamReader(pipe, leaveOpen: true);
                    using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                    command = await reader.ReadLineAsync(cancellation);
                    if (command == null) continue;
                    writer.WriteLine("ok");
                }

                if (command == "quit")
                {
                    await FinishRecordingAsync(false);
                    desktop.TryShutdown();
                    return;
                }

                if (command != "settings") CaptureFeatures.Current = CaptureSettingsStore.Load();
                DispatchCommand(command);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
            catch (IOException) { }
        }
    }

    private void DispatchCommand(string command)
    {
        switch (command)
        {
            case "settings": OpenSettings(); break;
            case "capture": if (CaptureFeatures.Screenshots) OpenCapture(); break;
            case "record": if (CaptureFeatures.Recording) OpenCapture(true); break;
            case "toggleCapture": if (recorder != null) _ = FinishRecordingAsync(); else if (CaptureFeatures.Screenshots) OpenCapture(); break;
            case "toggleRecording": if (recorder != null) _ = FinishRecordingAsync(); else if (CaptureFeatures.Recording) OpenCapture(true); break;
            case "window": if (CaptureFeatures.Screenshots) DirectCapture(true); break;
            case "desktop": if (CaptureFeatures.Screenshots) DirectCapture(false); break;
            case "stop": _ = FinishRecordingAsync(); break;
            case "pause-recording": ToggleRecordingPause(); break;
        }
    }

    private void OpenSettings()
    {
        try
        {
            if (settings != null) { settings.Activate(); return; }
            settings = new SnapshotSettingsWindow();
            settings.Closed += (_, _) => { settings = null; ExitIfIdle(); };
            settings.Show();
        }
        catch (Exception ex) { settings = null; Report(ex); }
    }

    private async void OpenCapture(bool video = false)
    {
        if (recorder != null || busy) return;
        if (overlay != null) { overlay.SetRecording(video); overlay.Activate(); return; }
        busy = true;
        try
        {
            await DismissToastsAsync();
            var pending = Interlocked.Exchange(ref initialDesktop, null);
            using var frame = pending == null ? null : await pending;
            ShowOverlay(new OverlayWindow(video, initialFrame: frame));
        }
        catch (Exception ex) { overlay = null; Report(ex); }
        finally { busy = false; ExitIfIdle(); }
    }

    private void ShowOverlay(OverlayWindow window)
    {
        overlay = window;
        window.Captured += async (_, request) => await HandleCaptureAsync(request);
        window.Closed += (_, _) => { overlay = null; ExitIfIdle(); };
        window.Show();
    }

    private void EditPin(PinnedImageWindow pin)
    {
        if (overlay != null || busy || recorder != null || !pin.IsVisible) return;
        try
        {
            var editor = new OverlayWindow(false, pin.Document, pin.ImageBounds());
            editor.PinEdited += (_, document) => pin.UpdateDocument(document);
            ShowOverlay(editor);
        }
        catch (Exception ex) { overlay = null; Report(ex); }
    }

    private async Task HandleCaptureAsync(CaptureRequest request)
    {
        busy = true;
        try
        {
            if (request.Action == CaptureAction.Record)
            {
                recordingPath = Output.NewRecordingDraft();
                recorder = request.Window != null ? new WindowRecorder(request.Window) : new ScreenRecorder();
                if (recorder is WindowRecorder windowRecorder)
                {
                    windowRecorder.CaptureEnded += (_, _) =>
                        Dispatcher.UIThread.Post(async () => {
                            if (!busy && ReferenceEquals(recorder, windowRecorder)) await FinishRecordingAsync();
                        });
                }
                var activeRecorder = recorder;
                recorder.Failed += (_, _) => Dispatcher.UIThread.Post(async () => {
                    // StartAsync and StopAsync already report their own failures.
                    // Handle only errors that occur during an active recording.
                    if (!busy && ReferenceEquals(recorder, activeRecorder)) await FinishRecordingAsync(false);
                });
                DwmFlush();
                await activeRecorder.StartAsync(request.Bounds, request.IncludePointer, recordingPath, request.Audio);
                if (!ReferenceEquals(recorder, activeRecorder) || stopping) return;
                recordingPaused = false;
                if (request.Window == null)
                {
                    recordingFrame = new RecordingFrameWindow(request.Bounds);
                    if (!recordingFrame.TryShow())
                    {
                        recordingFrame.Close();
                        recordingFrame = null;
                    }
                }
                indicator = new RecordingIndicator(request.Bounds);
                indicator.PauseRequested += (_, _) => ToggleRecordingPause();
                indicator.StopRequested += async (_, _) => await FinishRecordingAsync();
                if (!indicator.TryShow())
                {
                    indicator.Close();
                    indicator = null;
                }
            }
            else
            {
                if (request.Action == CaptureAction.PinImage)
                {
                    var document = request.Pin ?? throw new InvalidOperationException(Tr("errors.noPinImage"));
                    var pinned = new PinnedImageWindow(document, request.Bounds);
                    pinned.EditRequested += (_, _) => EditPin(pinned);
                    pinned.Closed += (_, _) => ExitIfIdle();
                    pinned.Show();
                    return;
                }

                var image = request.Image ?? throw new InvalidOperationException(Tr("errors.noScreenshot"));
                if (request.Action == CaptureAction.SaveImage)
                {
                    string path = request.Destination ?? throw new InvalidOperationException(Tr("errors.missingSavePath"));
                    DesktopCapture.SavePng(image, path);
                }
                else if (!await Output.CopyAsync(image))
                {
                    string path = Output.NewPath(false);
                    DesktopCapture.SavePng(image, path);
                    ShowToast(path, image, false);
                }
            }
        }
        catch (Exception ex)
        {
            if (recorder != null && !stopping)
            {
                indicator?.Close(); indicator = null;
                recordingFrame?.Close(); recordingFrame = null;
                recorder.Dispose();
                recorder = null;
                DeleteDraft(recordingPath);
                recordingPath = null;
            }
            Report(ex);
        }
        finally { busy = false; ExitIfIdle(); }
    }

    private Task FinishRecordingAsync(bool showPreview = true) =>
        finishingRecording is { IsCompleted: false } ? finishingRecording : finishingRecording = FinishRecordingCoreAsync(showPreview);

    private void ToggleRecordingPause()
    {
        if (busy || stopping || recorder == null) return;
        recordingPaused = !recordingPaused;
        if (recordingPaused) recorder.Pause();
        else recorder.Resume();
        indicator?.SetPaused(recordingPaused);
        recordingFrame?.SetPaused(recordingPaused);
    }

    private async Task FinishRecordingCoreAsync(bool showPreview)
    {
        if (recorder == null || stopping) return;
        stopping = true; busy = true;
        var current = recorder;
        string? path = recordingPath;
        try
        {
            await current.StopAsync();
            if (path != null)
            {
                if (showPreview)
                {
                    var preview = new RecordingPreview(path);
                    preview.Closed += (_, _) => ExitIfIdle();
                    preview.Show();
                }
                else File.Move(path, Output.NewPath(true));
            }
        }
        catch (Exception ex)
        {
            Report(path != null && File.Exists(path)
                ? new IOException(Tr("errors.recordingSavedAt", path, ex.Message), ex) : ex);
        }
        finally
        {
            current.Dispose(); recorder = null; indicator?.Close(); indicator = null;
            recordingFrame?.Close(); recordingFrame = null;
            recordingPath = null;
            stopping = false; busy = false; ExitIfIdle();
        }
    }

    private static void DeleteDraft(string? path)
    {
        if (path == null) return;
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void ShowToast(string path, Bitmap? image, bool copied)
    {
        var toast = new CaptureToast(path, image, copied);
        toast.Closed += (_, _) => ExitIfIdle(); toast.Show();
    }

    private async void DirectCapture(bool window)
    {
        if (busy || overlay != null || recorder != null) return;
        busy = true;
        try
        {
            nint active = DesktopCapture.GetForegroundWindow();
            await DismissToastsAsync();
            var target = window ? DesktopCapture.GetWindows().FirstOrDefault(w => w.Handle == active) : null;
            if (window && target == null) { busy = false; OpenCapture(); return; }
            Bitmap image;
            if (target != null)
            {
                var task = Task.Run(() => DesktopCapture.CaptureWindow(target));
                image = await Task.WhenAny(task, Task.Delay(600)) == task ? await task : DesktopCapture.Capture(target.Bounds);
                _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
            else image = DesktopCapture.Capture(DesktopCapture.GetVirtualBounds());
            string path = Output.NewPath(false); DesktopCapture.SavePng(image, path);
            ShowToast(path, image, await Output.CopyAsync(image));
        }
        catch (Exception ex) { Report(ex); }
        finally { busy = false; ExitIfIdle(); }
    }

    private async Task DismissToastsAsync()
    {
        var toasts = desktop.Windows.OfType<CaptureToast>().ToArray();
        foreach (var toast in toasts) toast.Close();
        if (toasts.Length > 0) await Task.Delay(100);
    }

    private void ExitIfIdle()
    {
        // Let Avalonia finish closing windows and let the preview release its recording draft.
        idleCheck.Stop();
        idleCheck.Start();
    }

    private void Report(Exception ex)
    {
        CaptureTray.Log(ex.ToString());
        CaptureDialog.Show(ex.Message, Tr("errors.captureFailed"));
        ExitIfIdle();
    }

    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
}
