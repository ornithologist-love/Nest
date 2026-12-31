using Avalonia;

namespace OpenMind.MindView;

// Write the central topic's layout template. The default keeps existing documents laid out to the right.
public enum MapArrangement { Right, Left, BothSides, Down, Up, TopAndBottom }

internal enum BranchDirection { Right, Left, Down, Up }

internal static class BranchDirections
{
    internal static BranchDirection Primary(this MapArrangement arrangement) => arrangement switch
    {
        MapArrangement.Left => BranchDirection.Left,
        MapArrangement.Up => BranchDirection.Up,
        MapArrangement.Down or MapArrangement.TopAndBottom => BranchDirection.Down,
        _ => BranchDirection.Right
    };

    internal static bool IsSplit(this MapArrangement arrangement) =>
        arrangement is MapArrangement.BothSides or MapArrangement.TopAndBottom;

    internal static bool IsVertical(this BranchDirection direction) =>
        direction is BranchDirection.Down or BranchDirection.Up;

    internal static BranchDirection Opposite(this BranchDirection direction) => direction switch
    {
        BranchDirection.Right => BranchDirection.Left,
        BranchDirection.Left => BranchDirection.Right,
        BranchDirection.Down => BranchDirection.Up,
        _ => BranchDirection.Down
    };

    internal static Vector Unit(this BranchDirection direction) => direction switch
    {
        BranchDirection.Right => new Vector(1, 0),
        BranchDirection.Left => new Vector(-1, 0),
        BranchDirection.Down => new Vector(0, 1),
        _ => new Vector(0, -1)
    };

    internal static Vector CrossAxis(this BranchDirection direction) =>
        direction.IsVertical() ? new Vector(1, 0) : new Vector(0, 1);

    internal static double Depth(this BranchDirection direction, Size size) =>
        direction.IsVertical() ? size.Height : size.Width;

    internal static Point Anchor(this BranchDirection direction, Rect bounds, double distance = 0) =>
        bounds.Center + direction.Unit() * (direction.Depth(bounds.Size) / 2 + distance);
}

// Support manual branch positions in older files. The current automatic layout ignores these anchors.
public enum BranchSide { Outward, Inward, Before, After }

public readonly record struct BranchAnchor(BranchSide Side, double Gap, double Shift)
{
    internal bool IsValid => Enum.IsDefined(Side) && double.IsFinite(Gap) && double.IsFinite(Shift)
        && Gap is >= 0 and <= 1_000_000 && Math.Abs(Shift) <= 1_000_000;
}
