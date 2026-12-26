using Avalonia;

namespace OpenMind.MindView;

internal static class BoundaryGeometry
{
    internal const double HeaderHeight = 26;
    private const double Padding = 10;
    private const double ToggleRadius = 7;

    internal static bool IncludesDescendants(MindMapNode node) =>
        node.Layout.BoundaryId != 0 && (node.Layout.Floating || node.Layout.Style.Visual?.Boundary != null);

    internal static Rect WithToggle(Rect bounds, Point center) => bounds.Union(
        new Rect(center.X - ToggleRadius, center.Y - ToggleRadius, ToggleRadius * 2, ToggleRadius * 2));

    internal static Rect Frame(Rect bounds) => bounds.Inflate(new Thickness(Padding, Padding + HeaderHeight, Padding, Padding));

    internal static Rect Header(Rect frame) => new(frame.X + 3, frame.Y + 1, frame.Width - 6, HeaderHeight);
}
