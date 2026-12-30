using System;
using System.Linq;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Snap.Interop;
using Snap.Capture;

namespace Snap;

internal static class Output
{
    internal static string NewRecordingDraft()
    {
        string directory = Path.Combine(Path.GetTempPath(), "HeronSnapshot");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, Guid.NewGuid().ToString("N") + ".mp4");
    }

    internal static string NewPath(bool video)
    {
        string directory = CaptureOutputPath.GetDirectory(video);
        string stem = $"{(video ? "Screencast" : "Screenshot")} from {DateTime.Now:yyyy-MM-dd HH-mm-ss-fff}";
        string path = Path.Combine(directory, stem + (video ? ".mp4" : ".png"));
        for (int i = 2; File.Exists(path); i++) path = Path.Combine(directory, $"{stem} ({i}){(video ? ".mp4" : ".png")}");
        return path;
    }

    internal static Task<string?> ChoosePathAsync(bool video, Window owner) =>
        ChoosePathAsync(owner, NewPath(video), video ? Tr("recording.saveVideoTitle") : Tr("recording.saveImageTitle"), video ? Tr("recording.mp4Filter") : Tr("recording.pngFilter"));

    internal static Task<string?> ChooseGifPathAsync(Window owner) =>
        ChoosePathAsync(owner, Path.ChangeExtension(NewPath(true), ".gif"), Tr("recording.exportGifTitle"), Tr("recording.gifFilter"));

    private static async Task<string?> ChoosePathAsync(Window owner, string suggested, string title, string fileType)
    {
        var extension = Path.GetExtension(suggested);
        var storage = owner.StorageProvider;
        var result = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedStartLocation = await storage.TryGetFolderFromPathAsync(Path.GetDirectoryName(suggested)!),
            SuggestedFileName = Path.GetFileName(suggested),
            DefaultExtension = extension[1..],
            FileTypeChoices = [new FilePickerFileType(fileType) { Patterns = [$"*{extension}"] }],
            ShowOverwritePrompt = true
        });
        return result?.TryGetLocalPath();
    }

    internal static async Task<bool> CopyAsync(Bitmap image)
    {
        // The selection window can close while the clipboard is locked by another app.
        var owner = new Window();
        try
        {
            var handle = owner.TryGetPlatformHandle();
            return handle != null && await WindowsImageClipboard.CopyAsync(handle.Handle, image);
        }
        finally { owner.Close(); }
    }

    internal static Task<bool> CopyTextAsync(string text) =>
        PutOnClipboardAsync(_ => Task.FromResult<DataTransferItem?>(DataTransferItem.CreateText(text)));

    internal static Task<bool> CopyVideoAsync(string path) => PutOnClipboardAsync(async window =>
    {
        var file = await window.StorageProvider.TryGetFileFromPathAsync(path);
        return file == null ? null : DataTransferItem.CreateFile(file);
    });

    private static async Task<bool> PutOnClipboardAsync(Func<Window, Task<DataTransferItem?>> createItem)
    {
        var desktop = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
        var owner = desktop.Windows.FirstOrDefault();
        var temporary = owner == null ? new Window() : null;
        var window = owner ?? temporary!;
        try
        {
            var clipboard = window.Clipboard;
            var item = await createItem(window);
            if (clipboard == null || item == null) return false;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    var data = new DataTransfer();
                    data.Add(item);
                    await clipboard.SetDataAsync(data);
                    await clipboard.FlushAsync();
                    return true;
                }
                catch (ExternalException) { await Task.Delay(80); }
            }
            return false;
        }
        finally { temporary?.Close(); }
    }

    internal static void Reveal(string path) => Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
}

internal sealed class CaptureToast : Window
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(4) };
    internal CaptureToast(string path, Bitmap? image, bool copied)
    {
        Title = Tr("toast.title"); WindowDecorations = WindowDecorations.None; CanResize = false;
        ShowInTaskbar = false; ShowActivated = false; Topmost = true; SizeToContent = SizeToContent.WidthAndHeight;
        Background = Brushes.Transparent; TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        if (image != null) content.Children.Add(new Image { Source = image, Width = 72, Height = 54, Stretch = Stretch.UniformToFill, Margin = new Thickness(0, 0, 14, 0) });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = image == null ? Tr("toast.recordingSaved") : Tr("toast.screenshotCaptured"), Foreground = Brushes.White, FontWeight = FontWeight.SemiBold, FontSize = 14 });
        text.Children.Add(new TextBlock { Text = image == null ? Tr("toast.savedVideos") : copied ? Tr("toast.copiedAndSaved") : Tr("toast.savedClipboardBusy"), Foreground = new SolidColorBrush(Color.FromRgb(190, 190, 190)), FontSize = 12, Margin = new Thickness(0, 5, 0, 0) });
        content.Children.Add(text);
        var open = CaptureUi.TextButton(Tr("recording.openFolder"), CaptureIconKind.Folder); open.Margin = new Thickness(12, 0, 0, 0); open.VerticalAlignment = VerticalAlignment.Center;
        open.Click += (_, _) => { Output.Reveal(path); Close(); }; content.Children.Add(open);
        Content = new Border
        {
            Padding = new Thickness(10),
            Background = Brushes.Transparent,
            Child = CaptureUi.Panel(content, padding: new Thickness(10))
        };
        Opened += (_, _) => { var work = DesktopCapture.GetDisplays()[0].WorkArea; Position = new PixelPoint(work.Right - (int)(Bounds.Width * RenderScaling) - 24, work.Y + 24); timer.Start(); };
        timer.Tick += (_, _) => Close(); Closed += (_, _) => timer.Stop();
        PointerEntered += (_, _) => timer.Stop(); PointerExited += (_, _) => timer.Start();
    }
}

internal sealed class RecordingFrameWindow : Window
{
    private const int Pad = 3;
    private const uint NoZOrderOrActivate = 0x0004 | 0x0010;
    private readonly CaptureRect bounds;
    private readonly FrameCanvas frame;

    internal RecordingFrameWindow(CaptureRect bounds)
    {
        this.bounds = bounds;
        Title = Tr("recording.frameTitle");
        Win32Properties.AddWindowStylesCallback(this, static (style, exStyle) =>
            (style | 0x80000000u, exStyle | NativeMethods.WsExTransparent | (uint)(NativeMethods.WsExToolWindow | NativeMethods.WsExNoActivate)));
        WindowDecorations = WindowDecorations.None;
        CanResize = false;
        CanMinimize = false;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = Brushes.Transparent;
        IsHitTestVisible = false;
        frame = new FrameCanvas();
        Content = frame;
    }

    internal void SetPaused(bool paused) => frame.SetPaused(paused);

    internal bool TryShow()
    {
        if (TryGetPlatformHandle() is not { Handle: not 0 } handle) return false;
        int width = bounds.Width + 2 * Pad, height = bounds.Height + 2 * Pad;
        int x = bounds.X - Pad, y = bounds.Y - Pad;
        Position = new PixelPoint(x, y);
        var hwnd = handle.Handle;
        if (!NativeMethods.SetWindowPos(hwnd, 0, x, y, width, height, NoZOrderOrActivate)) return false;

        // Visual transparency is not a Win32 input hole. Exclude the entire recording area
        // from the native window region before showing it, even on the GPU rendering path.
        const int regionDifference = 4;
        var ring = NativeMethods.CreateRectRgn(0, 0, width, height);
        var hole = NativeMethods.CreateRectRgn(Pad, Pad, width - Pad, height - Pad);
        try
        {
            if (ring == 0 || hole == 0 || NativeMethods.CombineRgn(ring, ring, hole, regionDifference) == 0 ||
                NativeMethods.SetWindowRgn(hwnd, ring, false) == 0)
                return false;
            ring = 0; // Windows owns the region after SetWindowRgn succeeds.
        }
        finally
        {
            if (ring != 0) NativeMethods.DeleteObject(ring);
            if (hole != 0) NativeMethods.DeleteObject(hole);
        }

        NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.ExcludeFromCapture);
        Show();
        return true;
    }

    private sealed class FrameCanvas : Control
    {
        private bool paused;

        internal void SetPaused(bool value)
        {
            paused = value;
            InvalidateVisual();
        }

        public override void Render(DrawingContext dc)
        {
            double thickness = Pad / (TopLevel.GetTopLevel(this)?.RenderScaling ?? 1);
            if (Bounds.Width <= thickness || Bounds.Height <= thickness) return;
            var rect = new Rect(thickness / 2, thickness / 2, Bounds.Width - thickness, Bounds.Height - thickness);
            var pen = new Pen(paused ? CaptureUi.Annotation : CaptureUi.RecAction, thickness)
            {
                DashStyle = paused ? DashStyle.Dash : null
            };
            dc.DrawRectangle(null, pen, rect);
        }
    }

}

internal sealed class RecordingIndicator : Window
{
    private const int Gap = 6;
    private readonly CaptureRect capture;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly Stopwatch elapsed = new();
    private readonly Avalonia.Controls.Shapes.Ellipse dot;
    private readonly TextBlock timeText, stateText;
    private readonly Button pauseBtn, stopBtn;
    private bool paused;
    private int tickCount;

    internal event EventHandler? StopRequested;
    internal event EventHandler? PauseRequested;

    internal RecordingIndicator(CaptureRect bounds)
    {
        capture = bounds;
        Title = Tr("recording.activeTitle");
        Win32Properties.AddWindowStylesCallback(this, static (style, exStyle) =>
            (style, exStyle | (uint)NativeMethods.WsExNoActivate));
        WindowDecorations = WindowDecorations.None;
        CanResize = false;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Width = 340;
        Height = 48;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = Brushes.Transparent;

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        dot = new Avalonia.Controls.Shapes.Ellipse
        {
            Width = 9,
            Height = 9,
            Fill = CaptureUi.RecAction,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        timeText = new TextBlock
        {
            Text = "00:00",
            Foreground = CaptureUi.Text,
            FontFamily = new FontFamily("Consolas, Segoe UI"),
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        stateText = new TextBlock
        {
            Text = Tr("recording.paused"),
            Foreground = CaptureUi.Annotation,
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 2, 0),
            IsVisible = false
        };

        pauseBtn = CaptureUi.IconButton(CaptureIconKind.Pause, Tr("recording.pauseRecording"));
        pauseBtn.Click += (_, _) => PauseRequested?.Invoke(this, EventArgs.Empty);

        stopBtn = CaptureUi.TextButton(Tr("recording.stop"), CaptureIconKind.Stop, tone: ButtonTone.Danger);
        CaptureUi.Highlight(stopBtn, true, primary: true, tone: ButtonTone.Danger);
        stopBtn.Click += (_, _) =>
        {
            stopBtn.IsEnabled = false;
            pauseBtn.IsEnabled = false;
            stopBtn.Content = Tr("recording.processing");
            timer.Stop();
            elapsed.Stop();
            StopRequested?.Invoke(this, EventArgs.Empty);
        };

        row.Children.Add(dot);
        row.Children.Add(timeText);
        row.Children.Add(stateText);
        row.Children.Add(CaptureUi.Divider());
        row.Children.Add(pauseBtn);
        row.Children.Add(stopBtn);

        Content = new Border
        {
            Padding = new Thickness(4),
            Background = Brushes.Transparent,
            Child = CaptureUi.Panel(row)
        };

        timer.Tick += (_, _) =>
        {
            tickCount++;
            timeText.Text = $"{elapsed.Elapsed:mm\\:ss}";
            dot.Opacity = paused ? 1.0 : (tickCount % 4 < 2 ? 1.0 : 0.35);
        };
        Closed += (_, _) => timer.Stop();
    }

    internal bool TryShow()
    {
        if (TryGetPlatformHandle() is not { Handle: not 0 } handle) return false;
        var origin = new PixelPoint(capture.X, capture.Y);
        var preferred = Screens.ScreenFromPoint(origin);
        foreach (var screen in Screens.All.OrderByDescending(screen => screen.Equals(preferred)))
        {
            int width = (int)Math.Ceiling(Width * screen.Scaling);
            int height = (int)Math.Ceiling(Height * screen.Scaling);
            if (FindPosition(capture, screen.WorkingArea, width, height) is not { } position) continue;
            Position = position;
            NativeMethods.SetWindowDisplayAffinity(handle.Handle, NativeMethods.ExcludeFromCapture);
            Show();
            elapsed.Start();
            timer.Start();
            return true;
        }
        // Full desktop capture: use tray commands rather than blocking any part of the recording.
        return false;
    }

    internal static PixelPoint? FindPosition(CaptureRect capture, PixelRect work, int width, int height)
    {
        if (work.Width < width || work.Height < height) return null;
        int x = Math.Clamp(capture.X + (capture.Width - width) / 2, work.X, work.Right - width);
        int y = Math.Clamp(capture.Y + (capture.Height - height) / 2, work.Y, work.Bottom - height);
        int bottom = Math.Max(work.Y, capture.Bottom + Gap);
        if (bottom <= work.Bottom - height) return new PixelPoint(x, bottom);
        int top = Math.Min(work.Bottom - height, capture.Y - Gap - height);
        if (top >= work.Y) return new PixelPoint(x, top);
        int right = Math.Max(work.X, capture.Right + Gap);
        if (right <= work.Right - width) return new PixelPoint(right, y);
        int left = Math.Min(work.Right - width, capture.X - Gap - width);
        return left >= work.X ? new PixelPoint(left, y) : null;
    }

    internal void SetPaused(bool value)
    {
        paused = value;
        if (paused) elapsed.Stop();
        else elapsed.Start();
        dot.Fill = paused ? CaptureUi.Annotation : CaptureUi.RecAction;
        dot.Opacity = 1.0;
        stateText.IsVisible = paused;
        pauseBtn.Content = CaptureIcons.Create(paused ? CaptureIconKind.Play : CaptureIconKind.Pause, 15);
        string label = paused ? Tr("recording.resumeRecording") : Tr("recording.pauseRecording");
        CaptureUi.SetToolTip(pauseBtn, label);
        AutomationProperties.SetName(pauseBtn, label);
        CaptureUi.Highlight(pauseBtn, paused, tone: ButtonTone.Accent);
    }
}

internal static class CaptureDialog
{
    internal static void Show(string text, string title, Window? owner = null) =>
        NativeMethods.MessageBox(owner?.TryGetPlatformHandle()?.Handle ?? 0, text, title, 0x30);
}
