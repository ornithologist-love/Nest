using Avalonia;

namespace OpenMind.MindView;

internal readonly record struct TreeDropTarget(MindMapNode Target, Rect Bounds, MindMapDropPlacement Placement, bool Vertical)
{
    internal static TreeDropTarget At(MindMapNode target, Rect bounds, Point point, bool vertical, bool childOnly)
    {
        var offset = vertical ? point.Y - bounds.Y : point.X - bounds.X;
        var extent = vertical ? bounds.Height : bounds.Width;
        var edge = Math.Min(extent / 4, 18);
        var placement = childOnly ? MindMapDropPlacement.Child : offset < edge ? MindMapDropPlacement.Before
            : offset > extent - edge ? MindMapDropPlacement.After : MindMapDropPlacement.Child;
        return new(target, bounds, placement, vertical);
    }

    internal Rect Indicator(double thickness)
    {
        if (Placement == MindMapDropPlacement.Child) return Bounds;
        var after = Placement == MindMapDropPlacement.After;
        return Vertical
            ? new Rect(Bounds.X, (after ? Bounds.Bottom : Bounds.Top) - thickness / 2, Bounds.Width, thickness)
            : new Rect((after ? Bounds.Right : Bounds.Left) - thickness / 2, Bounds.Y, thickness, Bounds.Height);
    }
}
