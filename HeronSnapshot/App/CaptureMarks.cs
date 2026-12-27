using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Snap;

internal enum MarkKind { Rectangle, Arrow, Ellipse, Freehand, Text, Mosaic }
internal enum MosaicTexture { Fine, Coarse, Grain }

internal sealed class CaptureMark
{
    internal const double TextSize = 22;
    private static readonly IBrush Grain = CreateGrain();
    private readonly MarkKind kind;
    private readonly Point start;
    private readonly List<Point> points;
    private Point end;

    internal CaptureMark(MarkKind kind, Point start, IBrush ink, double scale, MosaicTexture texture = MosaicTexture.Coarse)
    {
        this.kind = kind;
        this.start = start;
        Ink = ink;
        Scale = scale;
        Texture = texture;
        end = start;
        points = kind == MarkKind.Freehand ? [start] : [];
    }

    internal string Text { get; init; } = "";
    internal IBrush Ink { get; }
    internal double Scale { get; }
    internal MosaicTexture Texture { get; }
    internal Point Origin => start;
    internal bool IsText => kind == MarkKind.Text;

    private int BlockSize => Math.Max(2, (int)Math.Round((Texture == MosaicTexture.Fine ? 7 : 14) * Scale));

    internal CaptureMark Transform(Func<Point, Point> map, double scale)
    {
        var result = new CaptureMark(kind, map(start), Ink, Scale * scale, Texture)
        {
            end = map(end),
            Text = Text
        };
        if (kind == MarkKind.Freehand)
        {
            result.points.Clear();
            foreach (var point in points) result.points.Add(map(point));
        }
        return result;
    }

    internal bool ContainsText(Point point, Rect selection)
    {
        if (!IsText || selection.Right <= start.X) return false;
        var text = FormatText(TextSize * Scale, selection.Right - start.X, 1);
        return new Rect(start, new Size(text.WidthIncludingTrailingWhitespace, text.Height)).Contains(point);
    }

    private FormattedText FormatText(double size, double width, double pixelsPerDip) => new(
        Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
        new Typeface(new FontFamily("Segoe UI"), FontStyle.Normal, FontWeight.SemiBold, FontStretch.Normal),
        size, Ink) { MaxTextWidth = width };

    internal void Extend(Point point, double scale, bool finish = false)
    {
        end = point;
        if (kind == MarkKind.Freehand &&
            (finish ? points[^1] != point : new Vector(points[^1].X - point.X, points[^1].Y - point.Y).Length >= 4 * scale))
            points.Add(point);
    }

    internal bool CanCommit(double scale) => kind switch
    {
        MarkKind.Freehand => true,
        MarkKind.Mosaic => Math.Abs(start.X - end.X) >= 3 * scale && Math.Abs(start.Y - end.Y) >= 3 * scale,
        _ => new Vector(end.X - start.X, end.Y - start.Y).Length >= 3 * scale
    };

    internal void Paint(DrawingContext dc, Func<Point, Point> map, double visualScale, double pixelsPerDip,
        Bitmap image, Rect imageBounds, Rect selection)
    {
        var a = map(start);
        var b = map(end);
        var area = new Rect(a, b).Normalize();
        double stroke = 3 * Scale * visualScale;
        var pen = new Pen(Ink, stroke)
        {
            LineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round
        };

        switch (kind)
        {
            case MarkKind.Rectangle:
                dc.DrawRectangle(null, pen, area);
                break;
            case MarkKind.Ellipse:
                dc.DrawEllipse(null, pen, new Point(area.X + area.Width / 2, area.Y + area.Height / 2),
                    area.Width / 2, area.Height / 2);
                break;
            case MarkKind.Arrow:
                var direction = new Vector(b.X - a.X, b.Y - a.Y);
                if (direction.Length < 0.1) break;
                direction /= direction.Length;
                Vector side = new(-direction.Y, direction.X);
                dc.DrawLine(pen, a, b);
                dc.DrawLine(pen, b, b - direction * (4 * stroke) + side * (2 * stroke));
                dc.DrawLine(pen, b, b - direction * (4 * stroke) - side * (2 * stroke));
                break;
            case MarkKind.Freehand:
                if (points.Count == 1)
                    dc.DrawEllipse(Ink, null, a, stroke / 2, stroke / 2);
                else
                    dc.DrawGeometry(null, pen, FreehandGeometry(map));
                break;
            case MarkKind.Text:
                double width = map(selection.TopRight).X - a.X;
                if (width <= 0) break;
                dc.DrawText(FormatText(TextSize * Scale * visualScale, width, pixelsPerDip), a);
                break;
            case MarkKind.Mosaic:
                PaintMosaic(dc, map, image, imageBounds, selection);
                break;
        }
    }

    // Adapted from iPrtSc FreehandStrokeAnnotation (MIT). Preserve the endpoints
    // while smoothing the mouse samples, then interpolate with cubic Béziers.
    private Geometry FreehandGeometry(Func<Point, Point> map)
    {
        var current = points.ToArray();
        var next = new Point[current.Length];
        for (int pass = 0; pass < 2 && current.Length > 2; pass++)
        {
            next[0] = current[0];
            next[^1] = current[^1];
            for (int i = 1; i < current.Length - 1; i++)
            {
                next[i] = new Point(
                    0.25 * current[i - 1].X + 0.5 * current[i].X + 0.25 * current[i + 1].X,
                    0.25 * current[i - 1].Y + 0.5 * current[i].Y + 0.25 * current[i + 1].Y);
            }
            (current, next) = (next, current);
        }

        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            path.BeginFigure(map(current[0]), false);
            if (current.Length == 2)
                path.LineTo(map(current[1]));
            else
            {
                for (int i = 0; i < current.Length - 1; i++)
                {
                    var p0 = current[Math.Max(0, i - 1)];
                    var p1 = current[i];
                    var p2 = current[i + 1];
                    var p3 = current[Math.Min(current.Length - 1, i + 2)];
                    path.CubicBezierTo(map(p1 + (p2 - p0) / 6), map(p2 - (p3 - p1) / 6), map(p2));
                }
            }
            path.EndFigure(false);
        }
        return geometry;
    }

    // Adapted from iPrtSc PixelateAnnotation (MIT). Anchor the cells to screen
    // pixels and re-clip the downsampled patch to the rectangle being marked.
    private void PaintMosaic(DrawingContext dc, Func<Point, Point> map, Bitmap image, Rect imageBounds, Rect selection)
    {
        var area = new Rect(start, end).Normalize().Intersect(selection).Intersect(imageBounds);
        if (area.Width < 1 || area.Height < 1) return;
        double sx = image.PixelSize.Width / imageBounds.Width;
        double sy = image.PixelSize.Height / imageBounds.Height;
        int block = Math.Max(2, (int)Math.Round(BlockSize * sx));
        int originX = (int)Math.Round((selection.Left - imageBounds.Left) * sx);
        int originY = (int)Math.Round((selection.Top - imageBounds.Top) * sy);
        int left = Math.Max(0, Align((area.Left - imageBounds.Left) * sx, originX, Math.Floor));
        int top = Math.Max(0, Align((area.Top - imageBounds.Top) * sy, originY, Math.Floor));
        int right = Math.Min(image.PixelSize.Width, Align((area.Right - imageBounds.Left) * sx, originX, Math.Ceiling));
        int bottom = Math.Min(image.PixelSize.Height, Align((area.Bottom - imageBounds.Top) * sy, originY, Math.Ceiling));
        int Align(double value, int origin, Func<double, double> round) =>
            origin + (int)round((value - origin) / block) * block;
        int width = right - left;
        int height = bottom - top;
        if (width <= 0 || height <= 0) return;
        using var small = new RenderTargetBitmap(new PixelSize(Math.Max(1, (width + block - 1) / block),
            Math.Max(1, (height + block - 1) / block)), new Vector(96, 96));
        using (var target = small.CreateDrawingContext())
            target.DrawImage(image, new Rect(left, top, width, height), new Rect(small.Size));

        var painted = new Rect(map(area.TopLeft), map(area.BottomRight));
        using var clip = dc.PushClip(painted);
        using var interpolation = dc.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = Avalonia.Media.Imaging.BitmapInterpolationMode.None });
        Point SourcePixel(int x, int y) => new(imageBounds.Left + x / sx, imageBounds.Top + y / sy);
        dc.DrawImage(small, new Rect(map(SourcePixel(left, top)), map(SourcePixel(right, bottom))));
        if (Texture == MosaicTexture.Grain) dc.DrawRectangle(Grain, null, painted);
    }

    private static IBrush CreateGrain()
    {
        var dark = new SolidColorBrush(Color.FromArgb(46, 0, 0, 0));
        var light = new SolidColorBrush(Color.FromArgb(49, 255, 255, 255));
        var tiles = new DrawingGroup
        {
            Children =
            {
                new GeometryDrawing { Brush = Brushes.Transparent, Geometry = new RectangleGeometry(new Rect(0, 0, 5, 5)) },
                new GeometryDrawing { Brush = light, Geometry = new RectangleGeometry(new Rect(0, 1, 1, 1)) },
                new GeometryDrawing { Brush = dark, Geometry = new RectangleGeometry(new Rect(3, 0, 1, 1)) },
                new GeometryDrawing { Brush = light, Geometry = new RectangleGeometry(new Rect(2, 3, 1, 1)) },
                new GeometryDrawing { Brush = dark, Geometry = new RectangleGeometry(new Rect(4, 4, 1, 1)) }
            }
        };
        var result = new DrawingBrush(tiles)
        {
            TileMode = TileMode.Tile,
            DestinationRect = new RelativeRect(0, 0, 5, 5, RelativeUnit.Absolute)
        };

        return result;
    }
}
