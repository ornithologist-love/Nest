using Avalonia;
using Avalonia.Media;

namespace OpenMind.MindView;

internal static class BranchGeometry
{
    internal const double ToggleDistance = 10;

    // Each side has its own fork point, no farther from the parent than half the shortest gap.
    internal static double JoinDistance(Rect parent, Rect child, BranchDirection flow)
    {
        var span = child.Center - parent.Center;
        var axis = flow.Unit();
        var gap = span.X * axis.X + span.Y * axis.Y - (flow.Depth(parent.Size) + flow.Depth(child.Size)) / 2;
        return Math.Clamp(gap / 2, 0, ToggleDistance);
    }

    internal static Geometry Connect(Rect parent, Rect child, BranchDirection flow, double joinDistance, BranchLine line)
    {
        var vertical = flow.IsVertical();
        var start = flow.Anchor(parent, joinDistance);
        var end = flow.Opposite().Anchor(child);
        var crossOffset = vertical ? end.X - start.X : end.Y - start.Y;
        if (Math.Abs(crossOffset) < 1e-6)
        {
            // Snap arithmetic noise away so every axial route draws one straight segment.
            end = vertical ? new Point(start.X, end.Y) : new Point(end.X, start.Y);
            line = BranchLine.Straight;
        }
        return Create(start, end, line, vertical);
    }

    internal static Geometry Stem(Rect parent, BranchDirection flow, double joinDistance) =>
        Create(flow.Anchor(parent), flow.Anchor(parent, joinDistance), BranchLine.Straight, flow.IsVertical());

    public static Geometry Create(Point start, Point end, BranchLine line, bool vertical = false)
    {
        var geometry = new StreamGeometry();
        using var context = geometry.Open();
        context.BeginFigure(start, isFilled: false);
        var axis = vertical ? new Vector(0, end.Y - start.Y) : new Vector(end.X - start.X, 0);
        switch (line)
        {
            case BranchLine.Straight:
                context.LineTo(end);
                break;
            case BranchLine.RoundedFold:
            {
                // Keep both tangents the same length to avoid overly long arcs on branches with a large vertical span.
                var run = axis.Length;
                var rise = Math.Abs(vertical ? end.X - start.X : end.Y - start.Y);
                if (run < 1 || rise < 0.5) { context.LineTo(end); break; }
                var unit = axis / run;
                var tail = Math.Min(run * 0.45, 18 + run * 0.18);
                var corner = end - unit * tail;
                var delta = new Vector(corner.X - start.X, corner.Y - start.Y);
                var tangent = delta / delta.Length;
                var cosine = Math.Clamp(tangent.X * unit.X + tangent.Y * unit.Y, 0, 1);
                var inset = Math.Min(Math.Min(tail * 0.82, delta.Length * 0.48),
                    34 * Math.Sqrt((1 - cosine) / (1 + cosine)));
                var cosHalf = Math.Sqrt((1 + cosine) / 2);
                var handle = inset * (4.0 / 3) * cosHalf / (1 + cosHalf);
                context.LineTo(corner - tangent * inset);
                context.CubicBezierTo(corner - tangent * (inset - handle),
                    corner + unit * (inset - handle), corner + unit * inset);
                context.LineTo(end);
                break;
            }
            case BranchLine.RoundedElbow:
            {
                var cross = new Vector(end.X - start.X, end.Y - start.Y) - axis;
                var radius = Math.Min(12, Math.Min(axis.Length, cross.Length) / 2);
                if (radius < 0.1) { context.LineTo(end); break; }
                var along = axis * (radius / axis.Length);
                var across = cross * (radius / cross.Length);
                var a = start + axis * 0.5;
                var b = end - axis * 0.5;
                context.LineTo(a - along);
                const double k = 0.44771525;
                context.CubicBezierTo(a - along * k, a + across * k, a + across);
                context.LineTo(b - across);
                context.CubicBezierTo(b - across * k, b + along * k, b + along);
                context.LineTo(end);
                break;
            }
            case BranchLine.Elbow:
                context.LineTo(start + axis * 0.5);
                context.LineTo(end - axis * 0.5);
                context.LineTo(end);
                break;
            default:
                context.CubicBezierTo(start + axis * 0.55, end - axis * 0.55, end);
                break;
        }
        return geometry;
    }
}
