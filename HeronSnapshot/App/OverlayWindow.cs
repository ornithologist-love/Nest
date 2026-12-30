using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Snap.Capture;
using Snap.Interop;


namespace Snap;

internal enum CaptureAction { CopyImage, SaveImage, PinImage, Record }
internal sealed record CaptureRequest(CaptureRect Bounds, Bitmap? Image, CaptureAction Action,
    bool IncludePointer, WindowInfo? Window, string? Destination, PinDocument? Pin = null,
    RecordingAudioSources Audio = RecordingAudioSources.None);

internal sealed class OverlayWindow : Window
{
    private static readonly Cursor CrossCursor = new(StandardCursorType.Cross);
    private static readonly Cursor MoveCursor = new(StandardCursorType.SizeAll);
    private static readonly Cursor HorizontalCursor = new(StandardCursorType.SizeWestEast);
    private static readonly Cursor VerticalCursor = new(StandardCursorType.SizeNorthSouth);
    private static readonly Cursor DiagonalLeftCursor = new(StandardCursorType.TopLeftCorner);
    private static readonly Cursor DiagonalRightCursor = new(StandardCursorType.TopRightCorner);

    private readonly CaptureRect desktop;
    private readonly IReadOnlyList<DisplayInfo> displays;
    private readonly IReadOnlyList<WindowInfo> windows;
    private Bitmap? snapshot;
    private readonly CapturedPointer? capturedPointer;
    private readonly PinDocument? editingPin;
    private readonly Canvas controls = new();
    private readonly Canvas textLayer = new();
    private readonly Image snapshotImage;
    private readonly Border snapshotShade;
    private readonly Grid root = new() { ClipToBounds = true, Background = Brushes.Transparent, Focusable = true, Cursor = CrossCursor };
    private readonly Canvas selectionLayer = new() { IsHitTestVisible = false };
    private readonly CaptureSurface surface;
    private readonly Border topBar;
    private readonly Border toolbar;
    private readonly Border recordBar;
    private readonly StackPanel countdownHost;
    private readonly Border countdownCircle;
    private readonly TextBlock countdownNumber;
    private readonly ScaleTransform countdownScale = new(1, 1);
    private readonly DispatcherTimer countdownTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Border selectionBadge;
    private readonly TextBlock selectionLabel;
    private readonly TextBlock recordSizeLabel;
    private readonly Border divDraw, divActions;
    private readonly Button photo, video, screens, windowList, undo, pointer, save, pin, cancel, confirm, ocr, palette, texture;
    private readonly Button recordPointerBtn, recordCountdownBtn, recordStartBtn;
    private readonly CheckBox systemAudio, microphone;
    private readonly Dictionary<MarkKind, Button> markButtons = [];
    private readonly List<CaptureMark> marks = [];
    private readonly Stack<CaptureMark[]> undoStates = [];
    private Popup? colorPopup, texturePopup;
    private (string Id, IBrush Ink) color = CaptureUi.Palette[0];
    private (string Id, IBrush Ink)? renderedColor;
    private MosaicTexture mosaicTexture = MosaicTexture.Coarse;
    private MosaicTexture? renderedTexture;
    private string? renderedConfirmMode;
    private bool? renderedRecognizing;
    private CaptureMark? editingText;
    private DisplayInfo activeDisplay;
    private WindowInfo? hoveredWindow, selectedWindow;
    private Rect selection = default(Rect);
    private WindowChooser? picker;
    private bool recording, pickScreen, includePointer, recordIncludePointer = true, useCountdown = true, accepted, closed;
    private int countdownRemaining;
    private Point anchor;
    private Rect original;
    private DragEdge drag;
    private bool moved;
    private MarkKind? markTool;
    private CaptureMark? pendingMark;
    private TextBox? textEditor;
    private Point textOrigin;
    private bool recognizing;
    private readonly System.Threading.CancellationTokenSource ocrLifetime = new();

    internal event EventHandler<CaptureRequest>? Captured;
    internal event EventHandler<PinDocument>? PinEdited;

    internal OverlayWindow(bool startRecording, PinDocument? document = null, CaptureRect pinBounds = default,
        DesktopCapture.DesktopFrame? initialFrame = null)
    {
        desktop = initialFrame?.Bounds ?? DesktopCapture.GetVirtualBounds();
        displays = DesktopCapture.GetDisplays();
        editingPin = document;
        windows = document == null ? DesktopCapture.GetWindows() : [];
        snapshot = document?.Source ?? (startRecording ? null : initialFrame?.CreateBitmap() ?? DesktopCapture.Capture(desktop));
        capturedPointer = document == null ? DesktopCapture.CapturePointer() : null;
        recording = startRecording;
        activeDisplay = DisplayAt(CursorPoint());
        hoveredWindow = WindowAt(CursorPoint());
        if (document != null)
        {
            activeDisplay = DisplayAt(new Point(pinBounds.X + pinBounds.Width / 2.0, pinBounds.Y + pinBounds.Height / 2.0));
            var work = activeDisplay.WorkArea;
            double fit = Math.Min(1, Math.Min((work.Width - 32.0) / pinBounds.Width,
                (work.Height - 120.0) / pinBounds.Height));
            double width = Math.Max(1, pinBounds.Width * fit);
            double height = Math.Max(1, pinBounds.Height * fit);
            selection = new Rect(Math.Clamp(pinBounds.X, work.X, work.Right - width),
                Math.Clamp(pinBounds.Y, work.Y, work.Bottom - height), width, height);
            double sx = selection.Width / document.Source.PixelSize.Width;
            double sy = selection.Height / document.Source.PixelSize.Height;
            marks.AddRange(document.Marks.Select(mark => mark.Transform(
                p => new Point(selection.X + p.X * sx, selection.Y + p.Y * sy), sx)));
            markTool = MarkKind.Freehand;
        }
        Title = document == null ? Tr("overlay.title") : Tr("overlay.editPinTitle");
        WindowDecorations = WindowDecorations.None;
        CanResize = false;
        ShowInTaskbar = false;
        Topmost = true;
        Background = recording || editingPin != null ? Brushes.Transparent : Brushes.Black;
        Position = new PixelPoint(desktop.X, desktop.Y);
        Width = desktop.Width / RenderScaling;
        Height = desktop.Height / RenderScaling;

        snapshotImage = new Image
        {
            Source = document == null ? snapshot : null,
            Stretch = Stretch.Fill,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapInterpolationMode(snapshotImage, BitmapInterpolationMode.None);
        snapshotShade = new Border { Background = CaptureUi.Shade, IsHitTestVisible = false };
        surface = new CaptureSurface(this);
        root.Children.Add(snapshotImage);
        root.Children.Add(snapshotShade);
        selectionLayer.Children.Add(surface);
        root.Children.Add(selectionLayer);
        root.Children.Add(textLayer);
        root.Children.Add(controls);
        Content = root;

        selectionLabel = new TextBlock
        {
            Foreground = CaptureUi.Text,
            FontSize = 11.5,
            FontWeight = FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        selectionBadge = CaptureUi.Badge(selectionLabel);
        controls.Children.Add(selectionBadge);

        // Top-center floating mode & source bar (Feishu / Lark style)
        var modeSegment = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        photo = AddTop(CaptureIconKind.Photo, Tr("overlay.capture"), "V", () => SetRecording(false), modeSegment);
        video = AddTop(CaptureIconKind.Video, Tr("overlay.record"), "V", () => SetRecording(true), modeSegment, ButtonTone.Danger);
        photo.IsVisible = CaptureFeatures.Screenshots;
        video.IsVisible = CaptureFeatures.Recording;

        var topRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        topRow.Children.Add(CaptureUi.SegmentedTrack(modeSegment));
        topRow.Children.Add(CaptureUi.Divider());
        screens = AddTop(CaptureIconKind.Screen, Tr("overlay.fullScreen"), "C", SelectScreen, topRow);
        windowList = AddTop(CaptureIconKind.WindowList, Tr("overlay.windowList"), "W", ToggleWindowList, topRow);
        topRow.Children.Add(CaptureUi.Divider());
        var topClose = CaptureUi.IconButton(CaptureIconKind.Close, Tr("overlay.cancel"), "Esc", tone: ButtonTone.Danger);
        topClose.Click += (_, _) => Close();
        topRow.Children.Add(topClose);
        topBar = CaptureUi.Panel(topRow);
        controls.Children.Add(topBar);

        // Screenshot selection-anchored compact icon toolbar
        var row = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        AddMark(CaptureIconKind.Rectangle, Tr("overlay.rectangle"), MarkKind.Rectangle);
        AddMark(CaptureIconKind.Ellipse, Tr("overlay.ellipse"), MarkKind.Ellipse);
        AddMark(CaptureIconKind.Arrow, Tr("overlay.arrow"), MarkKind.Arrow);
        AddMark(CaptureIconKind.Freehand, Tr("overlay.freehand"), MarkKind.Freehand);
        AddMark(CaptureIconKind.Text, Tr("overlay.text"), MarkKind.Text);
        AddMark(CaptureIconKind.Mosaic, Tr("overlay.mosaic"), MarkKind.Mosaic);
        palette = CaptureUi.SquareButton(CaptureIcons.ColorSwatch(color.Ink), Tr("overlay.color"));
        palette.Click += (_, _) => TogglePalette();
        row.Children.Add(palette);
        texture = AddIcon(TextureIcon(mosaicTexture), TextureName(mosaicTexture), null, ToggleTextures);

        divDraw = CaptureUi.Divider();
        row.Children.Add(divDraw);

        undo = AddIcon(CaptureIconKind.Undo, Tr("overlay.undo"), "Ctrl+Z", UndoMark);
        ocr = AddIcon(CaptureIconKind.Ocr, Tr("overlay.ocr"), null, RecognizeText);
        pointer = AddIcon(CaptureIconKind.Pointer, Tr("overlay.includePointer"), null, () => { includePointer = !includePointer; Refresh(); });

        divActions = CaptureUi.Divider();
        row.Children.Add(divActions);

        cancel = AddIcon(CaptureIconKind.Close, Tr("overlay.cancel"), "Esc", Close, tone: ButtonTone.Danger);
        pin = AddIcon(CaptureIconKind.Pin, Tr("overlay.pin"), "Ctrl+T", () => Accept(CaptureAction.PinImage));
        save = AddIcon(CaptureIconKind.Save, Tr("overlay.savePng"), null, () => Accept(CaptureAction.SaveImage));
        confirm = AddIcon(CaptureIconKind.Copy, Tr("overlay.copy"), "Enter", Confirm, tone: ButtonTone.Accent);

        toolbar = CaptureUi.Panel(row);
        controls.Children.Add(toolbar);

        // Dedicated independent recording preparation bar
        var recRow = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var recDot = new Avalonia.Controls.Shapes.Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = CaptureUi.RecAction,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 8, 0)
        };
        recordSizeLabel = new TextBlock
        {
            Foreground = CaptureUi.Text,
            FontFamily = new FontFamily("Consolas, Segoe UI"),
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        };
        recRow.Children.Add(recDot);
        recRow.Children.Add(recordSizeLabel);
        recRow.Children.Add(CaptureUi.Divider());

        recordPointerBtn = CaptureUi.TextButton(Tr("overlay.pointer"), CaptureIconKind.Pointer, tone: ButtonTone.Accent);
        recordPointerBtn.Click += (_, _) => { recordIncludePointer = !recordIncludePointer; Refresh(); };
        recRow.Children.Add(recordPointerBtn);

        recordCountdownBtn = CaptureUi.TextButton(Tr("overlay.countdown"), CaptureIconKind.Timer, tone: ButtonTone.Accent);
        recordCountdownBtn.Click += (_, _) => { useCountdown = !useCountdown; Refresh(); };
        recRow.Children.Add(recordCountdownBtn);

        recRow.Children.Add(CaptureUi.Divider());
        systemAudio = new CheckBox { Content = Tr("overlay.systemAudio"), IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
        microphone = new CheckBox { Content = Tr("overlay.microphone"), IsChecked = false, VerticalAlignment = VerticalAlignment.Center };
        recRow.Children.Add(systemAudio);
        recRow.Children.Add(microphone);

        recRow.Children.Add(CaptureUi.Divider());

        var recCancel = CaptureUi.IconButton(CaptureIconKind.Close, Tr("overlay.cancel"), "Esc", tone: ButtonTone.Danger);
        recCancel.Click += (_, _) => Close();
        recRow.Children.Add(recCancel);

        recordStartBtn = CaptureUi.TextButton(Tr("overlay.startRecording"), CaptureIconKind.RecordStart, "Enter", ButtonTone.Danger);
        recordStartBtn.Margin = new Thickness(4, 0, 0, 0);
        CaptureUi.Highlight(recordStartBtn, true, primary: true, tone: ButtonTone.Danger);
        recordStartBtn.Click += (_, _) => BeginRecordFlow();
        recRow.Children.Add(recordStartBtn);

        recordBar = CaptureUi.Panel(recRow);
        controls.Children.Add(recordBar);

        // 3-2-1 Countdown overlay (centered in recording selection)
        countdownNumber = new TextBlock
        {
            Text = "3",
            Foreground = Brushes.White,
            FontSize = 46,
            FontWeight = FontWeight.Bold,
            FontFamily = new FontFamily("Segoe UI"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        countdownCircle = new Border
        {
            Width = 96,
            Height = 96,
            CornerRadius = new CornerRadius(48),
            Background = new SolidColorBrush(Color.FromArgb(228, 18, 28, 33)),
            BorderBrush = CaptureUi.RecAction,
            BorderThickness = new Thickness(2.5),
            Child = countdownNumber,
            HorizontalAlignment = HorizontalAlignment.Center,
            RenderTransformOrigin = RelativePoint.Center,
            RenderTransform = countdownScale,
            BoxShadow = CaptureUi.PanelShadow()
        };
        var countdownHint = CaptureUi.Badge(new TextBlock
        {
            Text = Tr("overlay.countdownHint"),
            Foreground = CaptureUi.Muted,
            FontSize = 11.5
        });
        countdownHint.HorizontalAlignment = HorizontalAlignment.Center;
        countdownHint.Margin = new Thickness(0, 12, 0, 0);
        countdownHost = new StackPanel
        {
            IsHitTestVisible = false,
            IsVisible = false
        };
        countdownHost.Children.Add(countdownCircle);
        countdownHost.Children.Add(countdownHint);
        controls.Children.Add(countdownHost);

        countdownTimer.Tick += OnCountdownTick;

        Opened += (_, _) => { UpdateWindowTransparency(); PositionNative(); Refresh(); Activate(); root.Focus(); };
        SizeChanged += (_, _) => Refresh();
        Closed += (_, _) => { closed = true; ocrLifetime.Cancel(); ocrLifetime.Dispose(); countdownTimer.Stop(); ClosePopups(); capturedPointer?.Dispose(); CloseWindowList(); };
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        root.PointerPressed += BeginDrag;
        root.PointerMoved += ContinueDrag;
        root.PointerReleased += EndDrag;
        root.PointerCaptureLost += (_, _) =>
        {
            drag = DragEdge.None;
            pendingMark = null;
            Refresh();
        };
        UpdateWindowTransparency();
        Refresh();

        Button AddTop(CaptureIconKind icon, string label, string? shortcut, Action action,
            Panel host, ButtonTone tone = ButtonTone.Default)
        {
            var button = CaptureUi.TextButton(label, icon, shortcut, tone);
            button.Click += (_, _) => action();
            host.Children.Add(button);
            return button;
        }

        void AddMark(CaptureIconKind icon, string label, MarkKind kind) =>
            markButtons.Add(kind, AddIcon(icon, label, null, () => SelectMark(kind)));

        Button AddIcon(CaptureIconKind icon, string label, string? shortcut, Action action,
            ButtonTone tone = ButtonTone.Default)
        {
            var button = CaptureUi.IconButton(icon, label, shortcut, tone);
            button.Click += (_, _) => action();
            row.Children.Add(button);
            return button;
        }
    }

    private Rect DesktopRect => AsRect(desktop);
    private double Scale => Bounds.Width > 0 ? desktop.Width / Bounds.Width : 1;
    private bool HasSelection => selection.Width > 0 && selection.Height > 0;
    private bool CountingDown => countdownRemaining > 0;
    private static Rect AsRect(CaptureRect rectangle) => new(rectangle.X, rectangle.Y, rectangle.Width, rectangle.Height);
    private Rect Local(Rect rectangle) => new((rectangle.X - desktop.X) / Scale, (rectangle.Y - desktop.Y) / Scale,
        rectangle.Width / Scale, rectangle.Height / Scale);
    private Point Local(Point point) => new((point.X - desktop.X) / Scale, (point.Y - desktop.Y) / Scale);
    private Point ScreenPoint(Point local) => new(desktop.X + local.X * Scale, desktop.Y + local.Y * Scale);
    private static Point CursorPoint()
    {
        NativeMethods.GetCursorPos(out var cursor);
        return new Point(cursor.X, cursor.Y);
    }

    private DisplayInfo DisplayAt(Point point) => displays.FirstOrDefault(display => AsRect(display.Bounds).Contains(point)) ?? activeDisplay ?? displays[0];
    private WindowInfo? WindowAt(Point point) => windows.FirstOrDefault(window => AsRect(window.Bounds).Contains(point));

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    private void UpdateWindowTransparency()
    {
        bool transparent = recording || editingPin != null;
        var hwnd = (TryGetPlatformHandle()?.Handle ?? 0);
        Background = transparent ? Brushes.Transparent : Brushes.Black;
        TransparencyLevelHint = transparent ? [WindowTransparencyLevel.Transparent] : [WindowTransparencyLevel.None];
        if (hwnd == 0) return;
        int noRound = 1; // DWMWCP_DONOTROUND
        DwmSetWindowAttribute(hwnd, 33, ref noRound, sizeof(int));
        int noBorder = unchecked((int)0xFFFFFFFE); // DWMWA_COLOR_NONE
        DwmSetWindowAttribute(hwnd, 34, ref noBorder, sizeof(int));
    }

    private void PositionNative()
    {
        var hwnd = (TryGetPlatformHandle()?.Handle ?? 0);
        if (NativeMethods.GetWindowRect(hwnd, out var actual) && actual.Left == desktop.X && actual.Top == desktop.Y &&
            actual.Right == desktop.Right && actual.Bottom == desktop.Bottom) return;

        // Avalonia owns visibility so moving the HWND cannot present an intermediate frame.
        const uint noActivate = 0x0010;
        NativeMethods.SetWindowPos(hwnd, -1, desktop.X, desktop.Y, desktop.Width, desktop.Height, noActivate);
    }

    internal void SetRecording(bool value)
    {
        if (editingPin != null || recording == value) return;
        if (value ? !CaptureFeatures.Recording : !CaptureFeatures.Screenshots) return;
        CancelCountdown();
        ClosePopups();
        FinishTextEdit();
        bool reopen = !value && IsVisible;
        if (reopen) Hide();
        try
        {
            snapshot = value ? null : DesktopCapture.Capture(desktop);
            recording = value;
            snapshotImage.Source = snapshot;
            UpdateWindowTransparency();
        }
        finally { if (reopen) Show(); }
        markTool = null;
        if (reopen)
        {
            PositionNative();
            Activate();
            root.Focus();
        }
        Refresh();
    }

    private void Refresh()
    {
        bool idle = drag == DragEdge.None && pendingMark == null && !CountingDown;
        bool selected = HasSelection && drag == DragEdge.None;
        bool drawMode = selected && !recording;

        snapshotImage.IsVisible = snapshotShade.IsVisible = editingPin == null && !recording ;
        topBar.IsVisible = editingPin == null && idle ;

        CaptureUi.Highlight(photo, !recording, tone: ButtonTone.Accent);
        CaptureUi.Highlight(video, recording, tone: ButtonTone.Danger);
        CaptureUi.Highlight(screens, pickScreen, tone: ButtonTone.Accent);
        CaptureUi.Highlight(windowList, picker != null, tone: ButtonTone.Accent);

        // Screenshot annotation toolbar state
        foreach (var (kind, button) in markButtons)
        {
            SetVisible(button, drawMode);
            CaptureUi.Highlight(button, markTool == kind, tone: ButtonTone.Accent);
        }

        SetVisible(palette, drawMode);
        if (renderedColor != color)
        {
            renderedColor = color;
            palette.Content = CaptureIcons.ColorSwatch(color.Ink);
            string colorLabel = Tr("overlay.colorNamed", CaptureUi.ColorLabel(color.Id));
            CaptureUi.SetToolTip(palette, colorLabel);
            AutomationProperties.SetName(palette, colorLabel);
        }
        CaptureUi.Highlight(palette, colorPopup?.IsOpen == true, tone: ButtonTone.Accent);

        SetVisible(texture, drawMode && markTool == MarkKind.Mosaic);
        if (renderedTexture != mosaicTexture)
        {
            renderedTexture = mosaicTexture;
            texture.Content = CaptureIcons.Create(TextureIcon(mosaicTexture), 16);
            string texLabel = TextureName(mosaicTexture);
            CaptureUi.SetToolTip(texture, texLabel);
            AutomationProperties.SetName(texture, texLabel);
        }
        CaptureUi.Highlight(texture, texturePopup?.IsOpen == true, tone: ButtonTone.Accent);

        SetVisible(divDraw, drawMode);

        SetVisible(undo, drawMode);
        undo.IsEnabled = undoStates.Count > 0 || textEditor != null;

        SetVisible(ocr, drawMode);
        ocr.IsEnabled = !recognizing;
        if (renderedRecognizing != recognizing)
        {
            renderedRecognizing = recognizing;
            string ocrLabel = recognizing ? Tr("overlay.ocrBusy") : Tr("overlay.ocr");
            CaptureUi.SetToolTip(ocr, ocrLabel);
            AutomationProperties.SetName(ocr, ocrLabel);
        }

        SetVisible(pointer, drawMode && editingPin == null);
        CaptureUi.Highlight(pointer, includePointer, tone: ButtonTone.Accent);

        SetVisible(divActions, drawMode);
        SetVisible(cancel, drawMode);
        SetVisible(pin, drawMode && editingPin == null);
        SetVisible(save, drawMode && editingPin == null);
        SetVisible(confirm, drawMode);

        string confirmMode = editingPin != null ? "edit" : "copy";
        if (renderedConfirmMode != confirmMode)
        {
            renderedConfirmMode = confirmMode;
            (CaptureIconKind icon, string label, string shortcut) = confirmMode == "edit"
                ? (CaptureIconKind.Check, Tr("overlay.finishEdit"), "Enter")
                : (CaptureIconKind.Copy, Tr("overlay.copy"), "Enter");
            confirm.Content = CaptureIcons.Create(icon, 16);
            CaptureUi.SetToolTip(confirm, label, shortcut);
            AutomationProperties.SetName(confirm, label);
        }
        CaptureUi.Highlight(confirm, true, primary: true, tone: ButtonTone.Accent);
        confirm.IsEnabled = !recognizing;
        save.IsEnabled = !recognizing;
        pin.IsEnabled = !recognizing;

        toolbar.IsVisible = drawMode && idle && picker == null ;

        // Recording preparation bar state
        bool showRecordBar = selected && recording && idle && picker == null;
        if (showRecordBar)
        {
            string prefix = selectedWindow != null ? Tr("overlay.windowPrefix") : "";
            recordSizeLabel.Text = $"{prefix}{selection.Width:0} × {selection.Height:0}";
            CaptureUi.Highlight(recordPointerBtn, recordIncludePointer, tone: ButtonTone.Accent);
            CaptureUi.SetToolTip(recordPointerBtn, recordIncludePointer ? Tr("overlay.pointerOn") : Tr("overlay.pointerOff"));
            CaptureUi.Highlight(recordCountdownBtn, useCountdown, tone: ButtonTone.Accent);
            CaptureUi.SetToolTip(recordCountdownBtn, useCountdown ? Tr("overlay.countdownOn") : Tr("overlay.countdownOff"));
            recordStartBtn.IsEnabled = selection.Width >= 2 && selection.Height >= 2;
        }
        recordBar.IsVisible = showRecordBar ;

        countdownHost.IsVisible = CountingDown ;

        LayoutControls();
        surface.UpdateBounds();
    }

    private static void SetVisible(Control element, bool visible) =>
        element.IsVisible = visible ;

    private void LayoutControls()
    {
        if (Bounds.Width <= 0) return;
        if (textEditor != null)
        {
            var origin = Local(textOrigin);
            var area = Local(selection);
            Canvas.SetLeft(textEditor, origin.X);
            Canvas.SetTop(textEditor, origin.Y);
            textEditor.Width = Math.Max(1, area.Right - origin.X);
            textLayer.Clip = new RectangleGeometry(area);
        }
        var work = Local(AsRect(activeDisplay.WorkArea));

        topBar.MaxWidth = Math.Max(1, work.Width - 16);
        topBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var topSize = topBar.DesiredSize;
        double topLeft = work.Left + (work.Width - topSize.Width) / 2;
        double topY = work.Top + 16;
        Canvas.SetLeft(topBar, topLeft);
        Canvas.SetTop(topBar, topY);
        double topBarBottom = editingPin == null ? topY + topSize.Height : work.Top + 8;

        if (HasSelection && picker == null)
        {
            var area = Local(selection);

            if (!recording)
            {
                toolbar.MaxWidth = Math.Max(1, work.Width - 16);
                toolbar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var size = toolbar.DesiredSize;
                double left = Math.Clamp(area.Right - size.Width, work.Left + 8, Math.Max(work.Left + 8, work.Right - size.Width - 8));
                double top = area.Bottom + 10;
                if (top + size.Height > work.Bottom - 8) top = area.Top - size.Height - 10;
                if (top < topBarBottom + 8) top = work.Bottom - size.Height - 12;
                Canvas.SetLeft(toolbar, left);
                Canvas.SetTop(toolbar, top);
            }
            else
            {
                recordBar.MaxWidth = Math.Max(1, work.Width - 16);
                recordBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var size = recordBar.DesiredSize;
                double left = Math.Clamp(area.Left + (area.Width - size.Width) / 2,
                    work.Left + 8, Math.Max(work.Left + 8, work.Right - size.Width - 8));
                double top = area.Bottom + 12;
                if (top + size.Height > work.Bottom - 8) top = area.Top - size.Height - 12;
                if (top < topBarBottom + 8) top = work.Bottom - size.Height - 16;
                Canvas.SetLeft(recordBar, left);
                Canvas.SetTop(recordBar, top);
            }

            if (CountingDown)
            {
                countdownHost.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var cdSize = countdownHost.DesiredSize;
                double cx = Math.Clamp(area.Left + (area.Width - cdSize.Width) / 2,
                    work.Left + 8, Math.Max(work.Left + 8, work.Right - cdSize.Width - 8));
                double cy = Math.Clamp(area.Top + (area.Height - cdSize.Height) / 2,
                    work.Top + 8, Math.Max(work.Top + 8, work.Bottom - cdSize.Height - 8));
                Canvas.SetLeft(countdownHost, cx);
                Canvas.SetTop(countdownHost, cy);
            }
        }

        LayoutSelectionBadge(work, topLeft, topY, topSize);

        if (picker != null)
        {
            picker.Width = Math.Min(485, Math.Max(1, work.Width - 40));
            picker.MaxHeight = Math.Min(510, work.Height - topSize.Height - 48);
            Canvas.SetLeft(picker, work.Left + (work.Width - picker.Width) / 2);
            Canvas.SetTop(picker, topY + topSize.Height + 10);
        }
    }

    private void LayoutSelectionBadge(Rect work, double topBarLeft, double topBarTop, Size topBarSize)
    {
        if (picker != null || CountingDown)
        {
            selectionBadge.IsVisible = false;
            return;
        }

        if (HasSelection)
        {
            // In recording mode, recordBar already displays dimensions when idle; show badge live while dragging.
            if (recording && drag == DragEdge.None)
            {
                selectionBadge.IsVisible = false;
                return;
            }

            string prefix = editingPin != null ? Tr("overlay.editPinPrefix") : selectedWindow != null ? Tr("overlay.windowPrefix") : "";
            string nextText = $"{prefix}{selection.Width:0} × {selection.Height:0}";
            if (selectionLabel.Text != nextText) selectionLabel.Text = nextText;
            selectionLabel.Foreground = CaptureUi.Text;
            selectionLabel.FontFamily = new FontFamily("Consolas, Segoe UI");
            selectionBadge.IsVisible = true;
            selectionBadge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var badgeSize = selectionBadge.DesiredSize;
            PositionBadgeNearSelection(work, badgeSize.Width, badgeSize.Height);
        }
        else
        {
            selectionLabel.Text = pickScreen
                ? (recording ? Tr("overlay.pickRecordDisplay") : Tr("overlay.pickDisplay"))
                : (recording ? Tr("overlay.pickRecordRegion") : Tr("overlay.pickRegion"));
            selectionLabel.Foreground = CaptureUi.Muted;
            selectionLabel.FontFamily = new FontFamily("Segoe UI");
            selectionBadge.IsVisible = true;
            selectionBadge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var badgeSize = selectionBadge.DesiredSize;
            double bx = topBarLeft + (topBarSize.Width - badgeSize.Width) / 2;
            double by = topBarTop + topBarSize.Height + 8;
            Canvas.SetLeft(selectionBadge, Math.Clamp(bx, work.Left + 8, Math.Max(work.Left + 8, work.Right - badgeSize.Width - 8)));
            Canvas.SetTop(selectionBadge, by);
        }
    }

    private void UpdateDragBadge()
    {
        if (!HasSelection)
        {
            selectionBadge.IsVisible = false;
            return;
        }
        string nextText = $"{selection.Width:0} × {selection.Height:0}";
        if (selectionLabel.Text != nextText) selectionLabel.Text = nextText;
        if (!selectionBadge.IsVisible)
        {
            selectionLabel.Foreground = CaptureUi.Text;
            selectionLabel.FontFamily = new FontFamily("Consolas, Segoe UI");
            selectionBadge.IsVisible = true;
        }
        double bw = selectionBadge.Bounds.Width;
        double bh = selectionBadge.Bounds.Height;
        if (bw <= 0 || bh <= 0)
        {
            selectionBadge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            bw = selectionBadge.DesiredSize.Width;
            bh = selectionBadge.DesiredSize.Height;
        }
        PositionBadgeNearSelection(Local(AsRect(activeDisplay.WorkArea)), bw, bh);
    }

    private void PositionBadgeNearSelection(Rect work, double badgeWidth, double badgeHeight)
    {
        var area = Local(selection);
        double bx = Math.Clamp(area.Left, work.Left + 8, Math.Max(work.Left + 8, work.Right - badgeWidth - 8));
        double by = area.Top - badgeHeight - 7;
        if (by < work.Top + 6)
        {
            by = area.Top + 8;
            bx = Math.Clamp(area.Left + 8, work.Left + 8, Math.Max(work.Left + 8, work.Right - badgeWidth - 8));
        }
        Canvas.SetLeft(selectionBadge, bx);
        Canvas.SetTop(selectionBadge, by);
    }

    private void BeginRecordFlow()
    {
        if (accepted || CountingDown || !HasSelection || picker != null || drag != DragEdge.None) return;
        if (selection.Width < 2 || selection.Height < 2) return;
        if (!useCountdown)
        {
            Accept(CaptureAction.Record);
            return;
        }
        ClosePopups();
        countdownRemaining = 3;
        ShowCountdownDigit(countdownRemaining);
        Refresh();
        countdownTimer.Stop();
        countdownTimer.Start();
    }

    private void OnCountdownTick(object? sender, EventArgs e)
    {
        countdownRemaining--;
        if (countdownRemaining <= 0)
        {
            countdownTimer.Stop();
            countdownRemaining = 0;
            Accept(CaptureAction.Record);
            return;
        }
        ShowCountdownDigit(countdownRemaining);
        surface.InvalidateVisual();
    }

    private void ShowCountdownDigit(int value)
    {
        countdownNumber.Text = value.ToString();

    }

    private void CancelCountdown()
    {
        if (!CountingDown) return;
        countdownTimer.Stop();
        countdownRemaining = 0;
        Refresh();
    }

    private void SelectScreen()
    {
        CancelCountdown();
        ClosePopups();
        FinishTextEdit();
        CloseWindowList();
        pickScreen = !pickScreen;
        selection = default(Rect);
        selectedWindow = null;
        marks.Clear();
        undoStates.Clear();
        markTool = null;
        root.Focus();
        Refresh();
    }

    private void ToggleWindowList()
    {
        CancelCountdown();
        ClosePopups();
        FinishTextEdit();
        if (picker != null)
            CloseWindowList();
        else
        {
            picker = new WindowChooser(windows);
            picker.Picked += (_, window) => LockWindow(window);
            controls.Children.Add(picker);
        }
        Refresh();
    }

    private void CloseWindowList()
    {
        if (picker == null) return;
        var chooser = picker;
        picker = null;
        controls.Children.Remove(chooser);
        chooser.Dispose();
        if (!closed) root.Focus();
    }

    private void LockWindow(WindowInfo window)
    {
        ClosePopups();
        CloseWindowList();
        selectedWindow = window;
        selection = AsRect(window.Bounds).Intersect(DesktopRect);
        activeDisplay = DisplayAt(new Point(selection.Left + selection.Width / 2, selection.Top + selection.Height / 2));
        pickScreen = false;
        marks.Clear();
        undoStates.Clear();
        markTool = null;
        Refresh();
    }

    private void SelectMark(MarkKind value)
    {
        ClosePopups();
        FinishTextEdit();
        markTool = markTool == value ? null : value;
        root.Focus();
        Refresh();
    }

    private void UndoMark()
    {
        ClosePopups();
        FinishTextEdit();
        if (!undoStates.TryPop(out var previous)) return;
        marks.Clear();
        marks.AddRange(previous);
        Refresh();
    }

    private void ClosePopups()
    {
        if (colorPopup != null) colorPopup.IsOpen = false;
        if (texturePopup != null) texturePopup.IsOpen = false;
    }

    private void TogglePalette()
    {
        if (texturePopup != null) texturePopup.IsOpen = false;
        if (colorPopup?.IsOpen == true)
        {
            colorPopup.IsOpen = false;
            return;
        }

        var swatches = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var item in CaptureUi.Palette)
        {
            bool active = item.Id == color.Id;
            var swatchBtn = CaptureUi.SquareButton(CaptureIcons.ColorSwatch(item.Ink, selected: active), CaptureUi.ColorLabel(item.Id));
            var chosen = item;
            swatchBtn.Click += (_, _) =>
            {
                color = chosen;
                if (colorPopup != null) colorPopup.IsOpen = false;
                Refresh();
            };
            swatches.Children.Add(swatchBtn);
        }

        colorPopup = CreatePopup(palette, swatches);
        colorPopup.IsOpen = true;
        Refresh();
    }

    private void ToggleTextures()
    {
        if (colorPopup != null) colorPopup.IsOpen = false;
        if (texturePopup?.IsOpen == true)
        {
            texturePopup.IsOpen = false;
            return;
        }

        var items = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var item in Enum.GetValues<MosaicTexture>())
        {
            bool active = item == mosaicTexture;
            var btn = CaptureUi.TextButton(TextureShortName(item), TextureIcon(item), tone: ButtonTone.Accent);
            CaptureUi.SetToolTip(btn, TextureName(item));
            CaptureUi.Highlight(btn, active, tone: ButtonTone.Accent);
            var chosen = item;
            btn.Click += (_, _) =>
            {
                mosaicTexture = chosen;
                if (texturePopup != null) texturePopup.IsOpen = false;
                Refresh();
            };
            items.Children.Add(btn);
        }

        texturePopup = CreatePopup(texture, items);
        texturePopup.IsOpen = true;
        Refresh();
    }

    private Popup CreatePopup(Control target, Control content)
    {
        var popup = new Popup
        {
            PlacementTarget = target,
            Placement = PlacementMode.Bottom,
            VerticalOffset = 6,
            IsLightDismissEnabled = true,
            Child = CaptureUi.Panel(content)
        };
        popup.Closed += (_, _) =>
        {
            controls.Children.Remove(popup);
            if (!closed) Refresh();
        };
        controls.Children.Add(popup);
        return popup;
    }

    private static CaptureIconKind TextureIcon(MosaicTexture value) => value switch
    {
        MosaicTexture.Fine => CaptureIconKind.TextureFine,
        MosaicTexture.Grain => CaptureIconKind.TextureGrain,
        _ => CaptureIconKind.TextureCoarse
    };

    private static string TextureShortName(MosaicTexture value) => value switch
    {
        MosaicTexture.Fine => Tr("overlay.mosaicFine"),
        MosaicTexture.Grain => Tr("overlay.mosaicGrain"),
        _ => Tr("overlay.mosaicCoarse")
    };

    private static string TextureName(MosaicTexture value) => value switch
    {
        MosaicTexture.Fine => Tr("overlay.mosaicFineName"),
        MosaicTexture.Grain => Tr("overlay.mosaicGrainName"),
        _ => Tr("overlay.mosaicCoarseName")
    };

    private void BeginDrag(object? sender, PointerPressedEventArgs e)
    {
        if (CountingDown || !e.GetCurrentPoint(root).Properties.IsLeftButtonPressed) return;
        ClosePopups();
        FinishTextEdit();
        root.Focus();
        var point = ScreenPoint(e.GetPosition(root));
        if (picker != null)
        {
            CloseWindowList();
            Refresh();
            return;
        }
        activeDisplay = DisplayAt(point);
        if (pickScreen)
        {
            selection = AsRect(activeDisplay.Bounds);
            selectedWindow = null;
            pickScreen = false;
            Refresh();
            return;
        }
        if (!recording && markTool is MarkKind kind && HasSelection && selection.Contains(point))
        {
            if (kind == MarkKind.Text)
            {
                StartTextEdit(point);
                e.Handled = true;
                return;
            }
            pendingMark = new CaptureMark(kind, point, color.Ink, Scale, mosaicTexture);
        }
        else
        {
            if (editingPin != null) return;
            anchor = point;
            original = selection;
            drag = HasSelection && !e.KeyModifiers.HasFlag(KeyModifiers.Control)
                ? SelectionGeometry.HitTest(selection, point, 7 * Scale) : DragEdge.New;
            moved = false;
        }
        e.Pointer.Capture(root);
        Refresh();
        e.Handled = true;
    }

    private void ContinueDrag(object? sender, PointerEventArgs e)
    {
        if (picker != null || CountingDown) return;
        var point = ScreenPoint(e.GetPosition(root));
        if (pendingMark is CaptureMark mark)
        {
            mark.Extend(point, Scale);
            surface.UpdateBounds();
            return;
        }
        if (drag != DragEdge.None)
        {
            UpdateDrag(point);
            UpdateDragBadge();
            surface.UpdateBounds();
            return;
        }

        if (!HasSelection)
        {
            var display = DisplayAt(point);
            var window = WindowAt(point);
            if (display != activeDisplay)
            {
                activeDisplay = display;
                hoveredWindow = window;
                Refresh();
            }
            else if (window != hoveredWindow)
            {
                hoveredWindow = window;
                surface.UpdateBounds();
            }
        }
        root.Cursor = editingPin == null && HasSelection && markTool == null ? SelectionGeometry.HitTest(selection, point, 7 * Scale) switch
        {
            DragEdge.Move => MoveCursor,
            DragEdge.Left or DragEdge.Right => HorizontalCursor,
            DragEdge.Top or DragEdge.Bottom => VerticalCursor,
            DragEdge.Left | DragEdge.Top or DragEdge.Right | DragEdge.Bottom => DiagonalLeftCursor,
            DragEdge.Right | DragEdge.Top or DragEdge.Left | DragEdge.Bottom => DiagonalRightCursor,
            _ => CrossCursor
        } : CrossCursor;
    }

    private void UpdateDrag(Point point)
    {
        if (!moved && new Vector(point.X - anchor.X, point.Y - anchor.Y).Length < 4 * Scale) return;
        if (!moved)
        {
            selectedWindow = null;
            marks.Clear();
            undoStates.Clear();
            markTool = null;
        }
        moved = true;
        selection = SelectionGeometry.Drag(original, anchor, point, drag, DesktopRect);
    }

    private void EndDrag(object? sender, PointerReleasedEventArgs e)
    {
        if (CountingDown) return;
        if (e.InitialPressMouseButton != MouseButton.Left) return;
        var point = ScreenPoint(e.GetPosition(root));
        if (pendingMark is CaptureMark mark)
        {
            mark.Extend(point, Scale, finish: true);
            if (mark.CanCommit(Scale))
            {
                undoStates.Push(marks.ToArray());
                marks.Add(mark);
            }
            pendingMark = null;
        }
        else if (drag != DragEdge.None)
        {
            UpdateDrag(point);
            if (!moved && drag == DragEdge.New && WindowAt(point) is WindowInfo window) LockWindow(window);
            else if (moved) activeDisplay = DisplayAt(point);
        }
        drag = DragEdge.None;
        e.Pointer.Capture(null);
        Refresh();
        e.Handled = true;
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (CountingDown)
        {
            if (e.Key == Key.Escape)
            {
                CancelCountdown();
                e.Handled = true;
            }
            return;
        }
        if (e.Key == Key.T && e.KeyModifiers == KeyModifiers.Control &&
            HasSelection && !recording && picker == null && editingPin == null)
        {
            Accept(CaptureAction.PinImage);
            e.Handled = true;
            return;
        }
        if (textEditor?.IsKeyboardFocusWithin == true)
        {
            if (e.Key == Key.Escape)
            {
                FinishTextEdit(commit: false);
                root.Focus();
                Refresh();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                FinishTextEdit();
                root.Focus();
                Refresh();
                e.Handled = true;
            }
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (colorPopup?.IsOpen == true || texturePopup?.IsOpen == true) { ClosePopups(); Refresh(); }
            else if (picker != null) { CloseWindowList(); Refresh(); }
            else Close();
        }
        else if (picker != null) return;
        else if (editingPin == null && e.Key == Key.W) ToggleWindowList();
        else if (editingPin == null && e.Key == Key.C && !e.KeyModifiers.HasFlag(KeyModifiers.Control)) SelectScreen();
        else if (editingPin == null && e.Key == Key.V) SetRecording(!recording);
        else if (e.Key == Key.Z && e.KeyModifiers.HasFlag(KeyModifiers.Control)) UndoMark();
        else if ((e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Control)) ||
            (editingPin == null && !recording && e.Key == Key.C && e.KeyModifiers.HasFlag(KeyModifiers.Control))) Confirm();
        else return;
        e.Handled = true;
    }

    private void StartTextEdit(Point point)
    {
        editingText = marks.LastOrDefault(mark => mark.ContainsText(point, selection));
        textOrigin = editingText?.Origin ?? new Point(Math.Max(selection.Left, Math.Min(point.X, selection.Right - 30 * Scale)),
            Math.Max(selection.Top, Math.Min(point.Y, selection.Bottom - CaptureMark.TextSize * Scale)));
        var ink = editingText?.Ink ?? color.Ink;
        // Use the native WPF text editor, as iPrtSc does, for IME and multiline typing.
        var box = new TextBox
        {
            Background = Brushes.Transparent, Foreground = ink, CaretBrush = ink,
            BorderThickness = new Thickness(0), Padding = new Thickness(0), FontFamily = new FontFamily("Segoe UI"),
            Text = editingText?.Text ?? "",
            FontSize = CaptureMark.TextSize * (editingText?.Scale ?? Scale) / Scale,
            FontWeight = FontWeight.SemiBold, AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Left
        };
        AutomationProperties.SetName(box, Tr("overlay.textAutomation"));
        textEditor = box;
        textLayer.Children.Add(box);
        Refresh();
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(textEditor, box)) return;
            box.Focus();
            box.CaretIndex = box.Text?.Length ?? 0;
        }, DispatcherPriority.Input);
    }

    private void FinishTextEdit(bool commit = true)
    {
        if (textEditor == null) return;
        var box = textEditor;
        var previous = editingText;
        textEditor = null;
        editingText = null;
        textLayer.Children.Remove(box);
        if (!commit || box.Text == (previous?.Text ?? "")) return;
        if (previous == null && string.IsNullOrWhiteSpace(box.Text)) return;

        undoStates.Push(marks.ToArray());
        int index = previous == null ? marks.Count : marks.IndexOf(previous);
        if (previous != null) marks.RemoveAt(index);
        if (!string.IsNullOrWhiteSpace(box.Text))
            marks.Insert(index, new CaptureMark(MarkKind.Text, textOrigin,
                previous?.Ink ?? box.Foreground ?? CaptureUi.Text, previous?.Scale ?? Scale) { Text = box.Text });
    }

    private void Confirm()
    {
        ClosePopups();
        if (editingPin != null)
        {
            if (recognizing) return;
            FinishTextEdit();
            PinEdited?.Invoke(this, EditedDocument());
            Close();
            return;
        }
        if (!HasSelection && pickScreen)
        {
            selection = AsRect(activeDisplay.Bounds);
            pickScreen = false;
        }
        else if (!HasSelection && hoveredWindow != null) LockWindow(hoveredWindow);
        if (recording) BeginRecordFlow();
        else Accept(CaptureAction.CopyImage);
    }

    private async void Accept(CaptureAction action)
    {
        ClosePopups();
        if (accepted || recognizing || !HasSelection || picker != null || drag != DragEdge.None) return;
        FinishTextEdit();
        Refresh();
        var window = selectedWindow;
        var bounds = window?.Bounds ?? SelectionGeometry.Pixels(selection, desktop);
        if (action == CaptureAction.Record && (bounds.Width < 2 || bounds.Height < 2)) return;
        string? destination = null;
        if (action == CaptureAction.SaveImage)
        {
            destination = await Output.ChoosePathAsync(false, this);
            if (destination == null) return;
        }

        bool pointerEnabled = action == CaptureAction.Record ? recordIncludePointer : includePointer;
        accepted = true;
        Hide();
        try
        {
            Bitmap? image = null;
            PinDocument? pinDocument = null;
            if (action == CaptureAction.PinImage)
            {
                var source = await CaptureBaseAsync(bounds, window);
                if (closed) return;
                if (pointerEnabled && capturedPointer != null)
                    source = DesktopCapture.ApplyPointer(source, bounds, capturedPointer);
                pinDocument = new PinDocument(source, marks.Select(mark => mark.Transform(
                    p => new Point(p.X - bounds.X, p.Y - bounds.Y), 1)).ToArray());
            }
            else if (action != CaptureAction.Record)
            {
                image = await CaptureImageAsync(bounds, window);
                if (image == null) return;
                if (pointerEnabled && capturedPointer != null)
                    image = DesktopCapture.ApplyPointer(image, bounds, capturedPointer);
            }
            var audio = RecordingAudioSources.None;
            if (action == CaptureAction.Record)
            {
                if (systemAudio.IsChecked == true) audio |= RecordingAudioSources.System;
                if (microphone.IsChecked == true) audio |= RecordingAudioSources.Microphone;
            }
            Captured?.Invoke(this, new CaptureRequest(bounds, image, action, pointerEnabled, window, destination, pinDocument, audio));
        }
        finally
        {
            if (!closed) Close();
        }
    }

    private async void RecognizeText()
    {
        ClosePopups();
        if (accepted || recognizing || recording || !HasSelection || picker != null) return;
        FinishTextEdit();
        recognizing = true;
        Refresh();
        try
        {
            Bitmap? image;
            if (editingPin != null)
                image = EditedDocument().Render();
            else
            {
                var window = selectedWindow;
                var bounds = window?.Bounds ?? SelectionGeometry.Pixels(selection, desktop);
                image = await CaptureImageAsync(bounds, window);
            }
            if (image == null) return;
            var text = await CaptureOcr.RecognizeAsync(image, ocrLifetime.Token);
            if (closed || recording) return;
            if (string.IsNullOrWhiteSpace(text))
            {
                CaptureDialog.Show(Tr("overlay.ocrEmpty"), Tr("overlay.ocr"), this);
                return;
            }
            await new OcrTextWindow(text, activeDisplay.WorkArea).ShowDialog(this);
        }
        catch (Exception ex)
        {
            if (!closed) CaptureDialog.Show(ex.Message, Tr("overlay.ocr"), this);
        }
        finally
        {
            recognizing = false;
            if (!closed) Refresh();
        }
    }

    private PinDocument EditedDocument()
    {
        var image = editingPin!.Source;
        double sx = image.PixelSize.Width / selection.Width;
        double sy = image.PixelSize.Height / selection.Height;
        return new PinDocument(image, marks.Select(mark => mark.Transform(
            p => new Point((p.X - selection.X) * sx, (p.Y - selection.Y) * sy), sx)).ToArray());
    }

    private async Task<Bitmap?> CaptureImageAsync(CaptureRect bounds, WindowInfo? window)
    {
        var capturedMarks = marks.ToArray();
        var clip = selection;
        var image = await CaptureBaseAsync(bounds, window);
        if (closed) return null;
        return capturedMarks.Length == 0 ? image : DrawMarks(image, bounds, capturedMarks, clip);
    }

    private Task<Bitmap> CaptureBaseAsync(CaptureRect bounds, WindowInfo? window)
    {
        var image = Crop(bounds);
        return window == null ? Task.FromResult(image) : CaptureWindowAsync(window, image);
    }

    private static async Task<Bitmap> CaptureWindowAsync(WindowInfo window, Bitmap fallback)
    {
        var task = Task.Run(() => DesktopCapture.TryCaptureWindow(window, out var image) ? image : null);
        if (await Task.WhenAny(task, Task.Delay(500)) != task)
        {
            _ = task.ContinueWith(unfinished => _ = unfinished.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return fallback;
        }
        try { return await task ?? fallback; }
        catch { return fallback; }
    }

    private Bitmap Crop(CaptureRect bounds)
    {
        var pixels = snapshot ?? throw new InvalidOperationException(Tr("errors.noFrozenDesktop"));
        var sourceBounds = AsRect(desktop);
        var clip = AsRect(bounds).Intersect(sourceBounds);
        var result = new RenderTargetBitmap(new PixelSize(bounds.Width, bounds.Height), new Vector(96, 96));
        using var dc = result.CreateDrawingContext();
        dc.DrawRectangle(Brushes.Black, null, new Rect(result.Size));
        if (clip.Width > 0 && clip.Height > 0)
        {
            var source = new Rect(clip.X - desktop.X, clip.Y - desktop.Y, clip.Width, clip.Height);
            var target = new Rect(clip.X - bounds.X, clip.Y - bounds.Y, clip.Width, clip.Height);
            dc.DrawImage(pixels, source, target);
        }
        return result;
    }

    private static Bitmap DrawMarks(Bitmap image, CaptureRect bounds, IReadOnlyList<CaptureMark> marks, Rect selection)
    {
        Point Map(Point point) => new(point.X - bounds.X, point.Y - bounds.Y);
        var result = new RenderTargetBitmap(image.PixelSize, new Vector(96, 96));
        using var dc = result.CreateDrawingContext();
        dc.DrawImage(image, new Rect(image.Size));
        using var clip = dc.PushClip(new Rect(Map(selection.TopLeft), Map(selection.BottomRight)));
        foreach (var mark in marks) mark.Paint(dc, Map, 1, 1, image, AsRect(bounds), selection);
        return result;
    }

    private sealed class CaptureSurface : Control
    {
        private static readonly Pen AccentPen = FreezePen(CaptureUi.Accent, 1.5);
        private static readonly Pen RecSolidPen = FreezePen(CaptureUi.RecAction, 2.0);
        private static readonly Pen RecDashPen = FreezePen(CaptureUi.RecAction, 2.0, DashStyle.Dash);
        private static readonly Pen HandleRingPen = FreezePen(Brushes.White, 1.5);
        private readonly OverlayWindow owner;
        private Rect drawingBounds;

        internal CaptureSurface(OverlayWindow owner)
        {
            this.owner = owner;
            RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.None);
        }

        private bool FrozenDesktop => !owner.recording && owner.editingPin == null;

        private Rect Target => owner.HasSelection ? owner.selection : owner.picker != null ? default :
            owner.pickScreen ? AsRect(owner.activeDisplay.Bounds) :
            owner.hoveredWindow is WindowInfo window ? AsRect(window.Bounds).Intersect(owner.DesktopRect) : default;

        internal void UpdateBounds()
        {
            var desktop = new Rect(owner.Bounds.Size);
            var target = Target;
            var region = FrozenDesktop && target.Width > 0 && target.Height > 0
                ? owner.Local(target).Inflate(6).Intersect(desktop)
                : FrozenDesktop ? default : desktop;

            IsVisible = region.Width > 0 && region.Height > 0;
            if (!IsVisible) return;
            if (drawingBounds != region)
            {
                drawingBounds = region;
                Canvas.SetLeft(this, region.X);
                Canvas.SetTop(this, region.Y);
                Width = region.Width;
                Height = region.Height;
            }
            InvalidateVisual();
        }

        private static Pen FreezePen(IBrush brush, double thickness, IDashStyle? dash = null)
        {
            var pen = new Pen(brush, thickness);
            if (dash != null) pen.DashStyle = dash;

            return pen;
        }

        public override void Render(DrawingContext dc)
        {
            double w = owner.Bounds.Width, h = owner.Bounds.Height;
            if (w <= 0 || h <= 0) return;
            using var origin = dc.PushTransform(Matrix.CreateTranslation(-drawingBounds.X, -drawingBounds.Y));
            var full = new Rect(0, 0, w, h);
            bool frozenDesktop = FrozenDesktop;
            var target = Target;
            if (target.Width <= 0 || target.Height <= 0)
            {
                if (!frozenDesktop) dc.DrawRectangle(owner.recording ? CaptureUi.LiveShade : CaptureUi.Shade, null, full);
                return;
            }

            Rect area = owner.Local(target);
            if (frozenDesktop && owner.snapshot is { } image)
            {
                var reveal = area.Intersect(full);
                double sx = image.Size.Width / w, sy = image.Size.Height / h;
                var source = new Rect(reveal.X * sx, reveal.Y * sy, reveal.Width * sx, reveal.Height * sy);
                dc.DrawImage(image, source, reveal);
            }
            else
            {
                IBrush shade = owner.recording ? CaptureUi.LiveShade : CaptureUi.Shade;
                double x1 = Math.Clamp(area.Left, 0, w);
                double y1 = Math.Clamp(area.Top, 0, h);
                double x2 = Math.Clamp(area.Right, 0, w);
                double y2 = Math.Clamp(area.Bottom, 0, h);
                if (y1 > 0) dc.DrawRectangle(shade, null, new Rect(0, 0, w, y1));
                if (y2 < h) dc.DrawRectangle(shade, null, new Rect(0, y2, w, h - y2));
                if (x1 > 0 && y2 > y1) dc.DrawRectangle(shade, null, new Rect(0, y1, x1, y2 - y1));
                if (x2 < w && y2 > y1) dc.DrawRectangle(shade, null, new Rect(x2, y1, w - x2, y2 - y1));

                if (owner.editingPin != null) dc.DrawImage(owner.editingPin.Source, area);
            }

            IBrush accent = owner.recording ? CaptureUi.RecAction : CaptureUi.Accent;
            Pen borderPen = owner.recording ? (owner.CountingDown ? RecDashPen : RecSolidPen) : AccentPen;
            if (!owner.HasSelection)
            {
                dc.DrawRectangle(null, borderPen, area);
                return;
            }

            if (!owner.recording && owner.snapshot is { } pixels && (owner.marks.Count > 0 || owner.pendingMark != null))
            {
                using var clip = dc.PushClip(area);
                double pixelsPerDip = owner.RenderScaling;
                foreach (var mark in owner.marks)
                    if (!ReferenceEquals(mark, owner.editingText)) Paint(mark);
                if (owner.pendingMark is CaptureMark markInProgress) Paint(markInProgress);
                void Paint(CaptureMark mark) => mark.Paint(dc, owner.Local, 1 / owner.Scale, pixelsPerDip,
                    pixels, owner.editingPin == null ? owner.DesktopRect : owner.selection, owner.selection);

            }

            dc.DrawRectangle(null, borderPen, area);
            if (owner.drag != DragEdge.None || owner.editingPin != null || owner.CountingDown) return;

            dc.DrawEllipse(accent, HandleRingPen, area.TopLeft, 4, 4);
            dc.DrawEllipse(accent, HandleRingPen, area.TopRight, 4, 4);
            dc.DrawEllipse(accent, HandleRingPen, area.BottomLeft, 4, 4);
            dc.DrawEllipse(accent, HandleRingPen, area.BottomRight, 4, 4);

            double midX = area.Left + area.Width / 2;
            double midY = area.Top + area.Height / 2;
            if (area.Width >= 44)
            {
                dc.DrawEllipse(accent, HandleRingPen, new Point(midX, area.Top), 3.5, 3.5);
                dc.DrawEllipse(accent, HandleRingPen, new Point(midX, area.Bottom), 3.5, 3.5);
            }
            if (area.Height >= 44)
            {
                dc.DrawEllipse(accent, HandleRingPen, new Point(area.Left, midY), 3.5, 3.5);
                dc.DrawEllipse(accent, HandleRingPen, new Point(area.Right, midY), 3.5, 3.5);
            }
        }
    }
}
