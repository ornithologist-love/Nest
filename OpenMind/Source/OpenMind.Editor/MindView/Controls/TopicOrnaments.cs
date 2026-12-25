using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace OpenMind.MindView.Controls;

internal sealed class TopicFrame : Border
{
    internal string? Pattern { get; init; }
    internal IBrush? Stroke { get; init; }
    internal double StrokeWidth { get; init; }
    internal TopicShape Polygon { get; init; }
    internal bool Underline { get; init; }
    internal IBrush? PolygonFill { get; set; }
    private StrokeLayer? _strokeLayer;

    internal void SetPolygonFill(IBrush fill)
    {
        PolygonFill = fill;
        _strokeLayer?.InvalidateVisual();
    }

    internal void SetContent(Control? content = null)
    {
        if (Polygon == TopicShape.Auto && (Stroke == null || StrokeWidth <= 0)) { Child = content; return; }
        var layer = new Grid();
        _strokeLayer = new StrokeLayer(this)
        {
            IsHitTestVisible = false,
            Margin = new Thickness(-Padding.Left, -Padding.Top, -Padding.Right, -Padding.Bottom)
        };
        if (Polygon != TopicShape.Auto) layer.Children.Add(_strokeLayer);
        if (content != null) layer.Children.Add(content);
        if (Polygon == TopicShape.Auto) layer.Children.Add(_strokeLayer);
        Child = layer;
    }
}

internal sealed class StrokeLayer(TopicFrame frame) : Control
{
    internal static global::Avalonia.Collections.AvaloniaList<double>? Dashes(string? pattern) => pattern?.ToLowerInvariant() switch
    {
        "dash" or "dashed" => new() { 4, 2.5 },
        "dot" or "dotted" => new() { 0.5, 2.25 },
        "dash-dot" => new() { 4, 2, 0.5, 2 },
        _ => null
    };

    public override void Render(DrawingContext context)
    {
        var stroke = frame.Stroke;
        var width = frame.StrokeWidth;
        var pattern = frame.Pattern;
        var corner = frame.CornerRadius;
        if (frame.Polygon != TopicShape.Auto && Bounds.Width > 0 && Bounds.Height > 0)
        {
            var area = new Rect(Bounds.Size).Deflate(width / 2);
            var mid = area.Center;
            var cornerCut = Math.Min(area.Width * .22, 18);
            Point[] points = frame.Polygon == TopicShape.Diamond
                ? [new(mid.X, area.Top), new(area.Right, mid.Y), new(mid.X, area.Bottom), new(area.Left, mid.Y)]
                : [new(area.Left + cornerCut, area.Top), new(area.Right - cornerCut, area.Top), new(area.Right, mid.Y),
                   new(area.Right - cornerCut, area.Bottom), new(area.Left + cornerCut, area.Bottom), new(area.Left, mid.Y)];
            var polygon = new StreamGeometry();
            using (var g = polygon.Open())
            {
                g.BeginFigure(points[0], true);
                foreach (var point in points.Skip(1)) g.LineTo(point);
                g.EndFigure(true);
            }
            var dashes = Dashes(pattern);
            context.DrawGeometry(frame.PolygonFill, stroke != null && width > 0
                ? new Pen(stroke, width, dashes == null ? null : new DashStyle(dashes, 0), lineJoin: PenLineJoin.Round) : null, polygon);
            return;
        }
        if (stroke == null || width <= 0 || Bounds.Width <= width || Bounds.Height <= width) return;
        var rect = new Rect(Bounds.Size).Deflate(width / 2);
        var radius = Math.Min(corner.TopLeft, Math.Min(rect.Width, rect.Height) / 2);
        if (frame.Underline)
        {
            var underlineDashes = Dashes(pattern);
            context.DrawLine(new Pen(stroke, width, underlineDashes == null ? null : new DashStyle(underlineDashes, 0)), rect.BottomLeft, rect.BottomRight);
            return;
        }
        if (pattern == "handdrawn-solid")
        {
            var path = new StreamGeometry();
            using (var g = path.Open())
            {
                var r = radius;
                var x = rect.X;
                var y = rect.Y;
                var w = rect.Width;

                g.BeginFigure(new Point(x + r, y), false);
                g.QuadraticBezierTo(new Point(x + w * .42, y + 1.8), new Point(rect.Right - r, y));
                g.QuadraticBezierTo(rect.TopRight, new Point(rect.Right - .5, y + r));
                g.LineTo(new Point(rect.Right - 1, rect.Bottom - r));
                g.QuadraticBezierTo(rect.BottomRight, new Point(rect.Right - r, rect.Bottom));
                g.QuadraticBezierTo(new Point(x + w * .6, rect.Bottom - 2), new Point(x + r, rect.Bottom));
                g.QuadraticBezierTo(rect.BottomLeft, new Point(x, rect.Bottom - r));
                g.LineTo(new Point(x + .8, y + r));
                g.QuadraticBezierTo(rect.TopLeft, new Point(x + r, y));
                g.EndFigure(true);
            }
            context.DrawGeometry(null, new Pen(stroke, width, lineJoin: PenLineJoin.Round), path);
            return;
        }
        var dashesForBorder = Dashes(pattern);
        IDashStyle? dash = dashesForBorder == null ? null : new DashStyle(dashesForBorder, 0);
        context.DrawRectangle(null, new Pen(stroke, width, dash), rect, radius, radius);
    }
}

internal sealed class TopicMarker(string id) : Control
{
    public override void Render(DrawingContext context)
    {
        var center = new Rect(Bounds.Size).Center;
        var r = Math.Min(center.X, center.Y) - 1;
        if (r <= 0) return;
        if (id.StartsWith("task-"))
        {
            var green = new SolidColorBrush(Color.Parse("#11BD78"));
            context.DrawEllipse(Brushes.White, new Pen(green), center, r, r);
            var steps = id switch
            {
                "task-done" => 8,
                _ when id.EndsWith("oct") && int.TryParse(id[5..^3], out var n) => Math.Clamp(n, 0, 8),
                _ => 0
            };
            var sector = new StreamGeometry();
            using (var g = sector.Open())
            {
                g.BeginFigure(center, true);
                for (int i = 0; i <= steps * 6; i++)
                {
                    var angle = i * Math.PI / 24;
                    g.LineTo(center + new Vector(Math.Sin(angle) * r, -Math.Cos(angle) * r));
                }
                g.EndFigure(true);
            }
            context.DrawGeometry(green, null, sector);
        }
        else
        {
            var brush = id == "tag-yellow" ? new SolidColorBrush(Color.Parse("#F5CC03"))
                : MindMapColors.Brush(id[4..]) ?? new SolidColorBrush(Colors.Gray);
            context.DrawEllipse(brush, new Pen(Brushes.White, 1.5), center, r, r);
        }
    }
}
