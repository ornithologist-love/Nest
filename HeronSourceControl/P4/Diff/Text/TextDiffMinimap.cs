using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace HeronUAssetDiff;

/// <summary>
/// Proportional map of every changed row in the current projection, with the visible window drawn as a
/// draggable thumb and the last F7 position marked on top. Both panes stay scroll-synchronized.
/// </summary>
internal sealed class TextDiffMinimap : Control
{
    private const double TrackInset = 4;
    private const double MinimumViewportHeight = 6;
    private const double MinimumMarkHeight = 2;

    private static readonly Cursor GrabCursor = new(StandardCursorType.Hand);
    private static readonly Cursor DragCursor = new(StandardCursorType.SizeNorthSouth);

    private TextDiffProjection? projection;
    private double viewportTop;
    private double viewportHeight;
    private int? currentRow;
    private bool[] added = [];
    private bool[] removed = [];
    private bool[] collapsed = [];
    private int bucketCount;
    private bool dragging;
    private double grabOffset;

    internal TextDiffMinimap()
    {
        Width = 26;
        Margin = new Thickness(4, 0, 0, 0);
        Focusable = false;
        Cursor = GrabCursor;
        AutomationProperties.SetName(this, Tr("diff.textMinimap"));
        ToolTip.SetTip(this, Tr("diff.textMinimapTip"));
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    /// <summary>Requested thumb top as a fraction of the whole document, 0..1.</summary>
    internal event Action<double>? ViewportTopRequested;

    internal void SetProjection(TextDiffProjection? value)
    {
        projection = value;
        Rebuild();
    }

    /// <summary>
    /// Visible window as fractions of the whole document, so the thumb matches the drag mapping exactly.
    /// </summary>
    internal void SetViewport(double top, double height)
    {
        if (Math.Abs(viewportTop - top) < 0.0001 && Math.Abs(viewportHeight - height) < 0.0001) return;
        viewportTop = top;
        viewportHeight = height;
        InvalidateVisual();
    }

    internal void SetCurrentRow(int? row)
    {
        if (currentRow == row) return;
        currentRow = row;
        InvalidateVisual();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        Rebuild();
    }

    /// <summary>
    /// Collapses rows into one-pixel bands so rendering stays independent of the row count.
    /// </summary>
    private void Rebuild()
    {
        var height = Bounds.Height;
        if (projection is not { RowCount: > 0 } current || height < 1)
        {
            bucketCount = 0;
            added = removed = collapsed = [];
            InvalidateVisual();
            return;
        }

        var count = Math.Max(1, (int)Math.Floor(height));
        var nextAdded = new bool[count];
        var nextRemoved = new bool[count];
        var nextCollapsed = new bool[count];
        current.FillMarks(nextAdded, nextRemoved, nextCollapsed);

        bucketCount = count;
        added = nextAdded;
        removed = nextRemoved;
        collapsed = nextCollapsed;
        InvalidateVisual();
    }

    private Rect ThumbRect(double height)
    {
        var thumbHeight = Math.Max(MinimumViewportHeight, Math.Clamp(viewportHeight, 0, 1) * height);
        var top = Math.Clamp(viewportTop, 0, 1) * height;
        if (top + thumbHeight > height) top = Math.Max(0, height - thumbHeight);
        return new Rect(0, top, Bounds.Width, thumbHeight);
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0) return;

        context.FillRectangle(Brush("BgSurfaceSubtleBrush", Brushes.Transparent), new Rect(0, 0, width, height));
        context.FillRectangle(Brush("BorderSubtleBrush", Brushes.Gray), new Rect(0, 0, 1, height));
        if (bucketCount == 0 || projection is not { RowCount: > 0 } current) return;

        var trackLeft = TrackInset;
        var trackWidth = Math.Max(1, width - TrackInset * 2);
        var bandHeight = height / bucketCount;
        var addedBrush = Brush("TextSuccessBrush", Brushes.SeaGreen);
        var removedBrush = Brush("TextDangerBrush", Brushes.IndianRed);
        var collapsedBrush = Tint(Brush("TextSecondaryBrush", Brushes.Gray), 0.35);

        for (var bucket = 0; bucket < bucketCount; bucket++)
        {
            // Snap bands to whole pixels; fractional tops leave anti-aliasing seams between adjacent bands.
            var top = Math.Round(bucket * bandHeight);
            // When the strip is taller than the row count a band would be a hairline, so keep marks readable.
            var markHeight = Math.Max(MinimumMarkHeight, Math.Round((bucket + 1) * bandHeight) - top);
            if (collapsed[bucket])
            {
                context.FillRectangle(collapsedBrush, new Rect(trackLeft, top, trackWidth, markHeight));
                continue;
            }
            if (removed[bucket] && added[bucket])
            {
                // Both sides changed inside one band; keep the two directions readable side by side.
                var half = trackWidth / 2;
                context.FillRectangle(removedBrush, new Rect(trackLeft, top, half, markHeight));
                context.FillRectangle(addedBrush, new Rect(trackLeft + half, top, trackWidth - half, markHeight));
            }
            else if (removed[bucket])
            {
                context.FillRectangle(removedBrush, new Rect(trackLeft, top, trackWidth, markHeight));
            }
            else if (added[bucket])
            {
                context.FillRectangle(addedBrush, new Rect(trackLeft, top, trackWidth, markHeight));
            }
        }

        var thumb = ThumbRect(height);
        context.FillRectangle(Tint(Brush("TextSecondaryBrush", Brushes.Gray), dragging ? 0.26 : 0.16), thumb);
        context.DrawRectangle(null, new Pen(Brush("BorderStrongBrush", Brushes.Gray), 1), thumb);

        if (currentRow is int row)
        {
            var y = RowToY(row, current.RowCount, height);
            context.FillRectangle(Brush("AccentBrush", Brushes.Green), new Rect(0, Math.Clamp(y - 1, 0, height - 2), width, 2));
        }
    }

    private static double RowToY(int row, int total, double height) =>
        total <= 0 ? 0 : Math.Clamp((double)row / total, 0, 1) * height;

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (projection is not { RowCount: > 0 } || Bounds.Height <= 0) return;
        var y = e.GetPosition(this).Y;
        var thumb = ThumbRect(Bounds.Height);
        // Grabbing inside the thumb keeps the offset so the content stays under the pointer;
        // clicking outside centres the thumb on the pointer.
        grabOffset = thumb.Contains(new Point(0, y)) ? y - thumb.Top : thumb.Height / 2;
        dragging = true;
        Cursor = DragCursor;
        e.Pointer.Capture(this);
        Drag(y);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (dragging) Drag(e.GetPosition(this).Y);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        StopDrag();
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        StopDrag();
    }

    private void StopDrag()
    {
        if (!dragging) return;
        dragging = false;
        Cursor = GrabCursor;
        InvalidateVisual();
    }

    private void Drag(double y)
    {
        var height = Bounds.Height;
        if (height <= 0) return;
        var thumbHeight = ThumbRect(height).Height;
        var top = Math.Clamp(y - grabOffset, 0, Math.Max(0, height - thumbHeight));
        ViewportTopRequested?.Invoke(top / height);
    }

    private IBrush Brush(string key, IBrush fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out var resource) && resource is IBrush brush ? brush : fallback;

    private static IBrush Tint(IBrush brush, double opacity) =>
        brush is ISolidColorBrush solid ? new SolidColorBrush(solid.Color, opacity) : brush;
}
