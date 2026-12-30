using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Snap.Capture;
using Snap.Interop;

namespace Snap;

// The work-area fit is adapted from Stackshot's PinWindow (MIT).
internal sealed class PinnedImageWindow : Window
{
    private const uint PopupStyle = 0x80000000; // WS_POPUP
    private const uint NoMove = 0x0002; // SWP_NOMOVE
    private const uint NoZOrderOrActivate = 0x0004 | 0x0010;
    private readonly Image picture;
    private readonly int pixelWidth;
    private readonly int pixelHeight;
    private readonly double minZoom;
    private readonly double maxZoom;
    private readonly nint hwnd;
    private readonly Action<TimeSpan> applyWheelZoom;
    private double zoom;
    private double? pendingZoom;
    private bool wheelFrameQueued;
    private bool copying, previousPressWasLeft;

    internal PinDocument Document { get; private set; }
    internal event EventHandler? EditRequested;

    internal PinnedImageWindow(PinDocument document, CaptureRect capture)
    {
        Document = document;
        pixelWidth = document.Source.PixelSize.Width;
        pixelHeight = document.Source.PixelSize.Height;
        var displays = DesktopCapture.GetDisplays();
        var work = (displays.FirstOrDefault(display => display.Bounds.X <= capture.X && display.Bounds.Right > capture.X && display.Bounds.Y <= capture.Y && display.Bounds.Bottom > capture.Y)
            ?? displays[0]).WorkArea;
        double fit = Math.Min((double)work.Width / pixelWidth, (double)work.Height / pixelHeight);
        double usableZoom = Math.Min(fit, Math.Max(0.1, 32.0 / Math.Max(pixelWidth, pixelHeight)));
        minZoom = Math.Min(usableZoom, 1);
        zoom = Math.Max(usableZoom, Math.Min(1, fit));
        maxZoom = Math.Max(zoom, Math.Max(1, Math.Min(4, fit * 1.5)));
        applyWheelZoom = ApplyWheelZoom;

        Title = Tr("pin.title");
        // A borderless overlapped window still has a system minimum size. Tiny pins need real pixel sizing.
        Win32Properties.AddWindowStylesCallback(this, static (style, exStyle) => (style | PopupStyle, exStyle));
        WindowDecorations = WindowDecorations.None;
        CanResize = false;
        CanMinimize = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        // The capture is opaque. Do not composite a transparent gutter/shadow on every resize.
        Background = Brushes.Black;
        Cursor = new Cursor(StandardCursorType.SizeAll);

        picture = new Image { Source = document.Render(), Stretch = Stretch.Fill };
        AutomationProperties.SetName(picture, Tr("pin.automation"));
        RenderOptions.SetBitmapInterpolationMode(picture, BitmapInterpolationMode.HighQuality);
        Content = picture;

        var menu = CaptureUi.DarkContextMenu();
        var copy = CaptureUi.DarkMenuItem(Tr("pin.copy"), icon: CaptureIconKind.Copy);
        copy.Click += async (_, _) => await CopyImageAsync();
        var edit = CaptureUi.DarkMenuItem(Tr("pin.edit"), icon: CaptureIconKind.Freehand);
        edit.Click += (_, _) => Dispatcher.UIThread.Post(() => EditRequested?.Invoke(this, EventArgs.Empty));
        var actualSize = CaptureUi.DarkMenuItem(Tr("pin.actualSize"), icon: CaptureIconKind.Screen);
        actualSize.Click += (_, _) => ResetZoom();
        var close = CaptureUi.DarkMenuItem(Tr("pin.close"), new KeyGesture(Key.Escape), CaptureIconKind.Close);
        close.Click += (_, _) => Close();
        menu.Items.Add(copy);
        menu.Items.Add(edit);
        menu.Items.Add(actualSize);
        menu.Items.Add(close);
        ContextMenu = menu;

        int width = ScalePixels(pixelWidth, zoom);
        int height = ScalePixels(pixelHeight, zoom);
        int x = Math.Clamp(capture.X, work.X, work.Right - width);
        int y = Math.Clamp(capture.Y, work.Y, work.Bottom - height);
        // Move the still-hidden HWND onto the target DPI first, then set the initial client size.
        hwnd = TryGetPlatformHandle()?.Handle ?? throw new InvalidOperationException(Tr("pin.createFailed"));
        Position = new PixelPoint(x, y);
        ResizeImage(width, height);
        PositionChanged += (_, _) => previousPressWasLeft = false;
    }

    private async Task CopyImageAsync()
    {
        if (copying || picture.Source is not Bitmap image) return;
        copying = true;
        try
        {
            // Copy the rendered bitmap, including edits, at its original pixel size.
            if (!await Output.CopyAsync(image) && IsVisible)
                CaptureDialog.Show(Tr("pin.clipboardBusy"), Tr("pin.copy"), this);
        }
        catch (Exception error)
        {
            CaptureTray.Log(error.ToString());
            if (IsVisible) CaptureDialog.Show(Tr("pin.copyFailed", error.Message), Tr("pin.copy"), this);
        }
        finally { copying = false; }
    }

    // The borderless image fills the HWND. Use one physical-pixel rectangle for zoom and editing.
    internal CaptureRect ImageBounds() => NativeMethods.GetWindowRect(hwnd, out var bounds)
        ? new CaptureRect(bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top)
        : default;

    internal void UpdateDocument(PinDocument document)
    {
        picture.Source = document.Render();
        Document = document;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.Handled || e.Source != picture) return;
        var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        // Avalonia's click count can span different buttons. Close only on two left presses.
        bool leftDoubleClick = previousPressWasLeft && e.ClickCount == 2;
        previousPressWasLeft = kind == PointerUpdateKind.LeftButtonPressed;
        switch (kind)
        {
            case PointerUpdateKind.LeftButtonPressed:
                e.Handled = true;
                if (leftDoubleClick) Close();
                else if (e.Pointer.IsPrimary)
                {
                    FlushWheelZoom();
                    BeginMoveDrag(e);
                }
                break;
            case PointerUpdateKind.MiddleButtonPressed:
                e.Handled = true;
                ResetZoom();
                break;
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (e.Handled || e.Source != picture || e.Delta.Y == 0) return;
        e.Handled = true;
        previousPressWasLeft = false;
        double step = e.KeyModifiers.HasFlag(KeyModifiers.Alt) ? 1.01 : 1.10;
        // Accumulate every input, including fractional deltas, but resize only once per render tick.
        // There is no interpolation or debounce: the next tick applies the full requested scale.
        var current = pendingZoom ?? DisplayedZoom(ImageBounds());
        pendingZoom = Math.Clamp(current * Math.Pow(step, e.Delta.Y), minZoom, maxZoom);
        if (!wheelFrameQueued)
        {
            wheelFrameQueued = true;
            RequestAnimationFrame(applyWheelZoom);
        }
    }

    private void ApplyWheelZoom(TimeSpan _)
    {
        wheelFrameQueued = false;
        FlushWheelZoom();
    }

    private void FlushWheelZoom()
    {
        var requested = pendingZoom;
        pendingZoom = null;
        if (requested is { } scale && IsVisible) SetZoom(scale);
    }

    private void ResetZoom()
    {
        pendingZoom = null; // An already queued wheel frame must not override the reset.
        SetZoom(1);
    }

    private double DisplayedZoom(CaptureRect bounds)
    {
        // Keep fractional wheel changes even when consecutive inputs round to the same size.
        if (bounds.Width <= 0 || bounds.Height <= 0 ||
            (bounds.Width == ScalePixels(pixelWidth, zoom) && bounds.Height == ScalePixels(pixelHeight, zoom)))
            return zoom;
        // Windows can resize the HWND during a cross-monitor DPI change.
        return pixelWidth >= pixelHeight ? (double)bounds.Width / pixelWidth : (double)bounds.Height / pixelHeight;
    }

    private void SetZoom(double scale)
    {
        var bounds = ImageBounds();
        int width = ScalePixels(pixelWidth, scale);
        int height = ScalePixels(pixelHeight, scale);
        if ((width == bounds.Width && height == bounds.Height) || ResizeImage(width, height)) zoom = scale;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Close();
    }

    private static int ScalePixels(int pixels, double scale) => Math.Max(1, (int)Math.Round(pixels * scale));

    private bool ResizeImage(int width, int height) => NativeMethods.SetWindowPos(hwnd, 0,
        0, 0, width, height, NoMove | NoZOrderOrActivate);
}
