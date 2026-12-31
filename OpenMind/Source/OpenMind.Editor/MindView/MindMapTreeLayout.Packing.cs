using Avalonia;
#if HERON_EMBED_GRAPH_ROW_PACKING
using Heron.Embedded.Graphs;
#else
using Heron.ClientControls.Graphs;
#endif

namespace OpenMind.MindView;

public static partial class MindMapTreeLayout
{
    private sealed class Subtree(MindMapNode node, Placement preferred)
    {
        internal MindMapNode Node { get; } = node;
        internal Placement Preferred { get; } = preferred;
        internal Rect Frame { get; } = new(preferred.Bounds.Size);
        internal Rect Bounds { get; set; } = new(preferred.Bounds.Size);
        internal Rect? OwnBoundaryMember { get; set; }
        internal Rect AttachedBounds { get; set; } = new(preferred.Bounds.Size);
        internal Dictionary<int, Rect> Boundaries { get; } = [];
        internal Vector Offset { get; set; }
        internal List<Subtree> Children { get; } = [];
    }

    // Calculate the intended positions first, then work up from the leaves to reserve space using actual subtree bounds. Write all coordinates at once.
    // Collision avoidance is part of the derived layout. Preserve the manual positions of independent topics and recalculate after text edits, folding, or dragging.
    private static Dictionary<MindMapNode, Placement> PackSubtrees(MindMapNode root,
        Dictionary<MindMapNode, Placement> preferred, double gap, out Rect bounds)
    {
        var align = root.Layout.Style.Visual?.AlignLevels == true;
        var tree = Build(root);
        var origin = tree.Preferred.Bounds.Position - default(Point);
        bounds = tree.Bounds.Translate(origin);
        Write(tree, origin);
        return preferred;

        Subtree Build(MindMapNode node)
        {
            var tree = new Subtree(node, preferred[node]);
            var spacing = node != root && align ? Math.Min(gap, 12) : gap;
            var children = node.VisibleChildren.Select(Build).ToArray();
            if (node.Layout.BoundaryId != 0)
            {
                var member = tree.Frame;
                if (node.HasBranches)
                {
                    var flow = children.FirstOrDefault(child => !child.Node.Layout.Floating)?.Preferred.Direction
                        ?? tree.Preferred.Direction;
                    member = BoundaryGeometry.WithToggle(member, flow.Anchor(member, BranchGeometry.ToggleDistance));
                }
                tree.OwnBoundaryMember = member;
            }

            foreach (var group in children.Where(child => !child.Node.Layout.Floating)
                         .GroupBy(child => child.Preferred.Direction).OrderBy(group => group.Key.IsVertical()))
                PackDirection(tree, group.Key, group, spacing);

            if (tree.OwnBoundaryMember is { } own)
            {
                if (BoundaryGeometry.IncludesDescendants(node)) own = own.Union(tree.AttachedBounds);
                IncludeBoundary(tree, node.Layout.BoundaryId, own);
            }

            if (children.Any(child => child.Node.Layout.Floating))
            {
                var frames = new List<Rect>();
                CollectNodeFrames(tree, default, frames);
                foreach (var child in children.Where(child => child.Node.Layout.Floating))
                {
                    var wanted = child.Preferred.Bounds.Position - tree.Preferred.Bounds.Position;
                    var occupied = frames.Concat(tree.Boundaries.Values.Select(BoundaryGeometry.Frame));
                    child.Offset = AvoidFloatingCollisions(child.Bounds, wanted, occupied, spacing);
                    Add(tree, child);
                    CollectNodeFrames(child, child.Offset, frames);
                }
            }
            return tree;
        }

        void Write(Subtree tree, Vector offset)
        {
            preferred[tree.Node] = tree.Preferred with { Bounds = tree.Frame.Translate(offset) };
            foreach (var child in tree.Children) Write(child, offset + child.Offset);
        }
    }

    private static void PackDirection(Subtree parent, BranchDirection flow, IEnumerable<Subtree> children, double gap)
    {
        var vertical = flow.IsVertical();
        var axis = flow.Unit();
        var crossAxis = flow.CrossAxis();
        double Project(Vector offset) => offset.X * axis.X + offset.Y * axis.Y;
        double Cross(Vector offset) => vertical ? offset.X : offset.Y;
        double CrossStart(Rect box) => vertical ? box.Left : box.Top;
        double CrossEnd(Rect box) => vertical ? box.Right : box.Bottom;
        double FarEdge(Rect box) => Project(flow.Anchor(box) - default(Point));
        double NearEdge(Rect box) => Project(flow.Opposite().Anchor(box) - default(Point));

        var items = children.Select(child => (Child: child,
            Wanted: child.Preferred.Bounds.Position - parent.Preferred.Bounds.Position))
            .OrderBy(item => Cross(item.Wanted) + CrossEnd(item.Child.Frame) / 2).ToArray();
        var sizes = items.Select(item => CrossEnd(item.Child.Bounds) - CrossStart(item.Child.Bounds)).ToArray();
        var preferred = items.Select(item => Cross(item.Wanted) + (CrossStart(item.Child.Bounds) + CrossEnd(item.Child.Bounds)) / 2).ToArray();
        var centers = GraphRowPacking.Pack(preferred, sizes, gap);
        // Keep sibling order and subtree clearance, then anchor the fan to its middle ports.
        // Odd: the middle child's line is axial. Even: the middle pair straddles the axis.
        // The outermost ports need not be symmetric when branches have different sizes.
        double PortAt(int i)
        {
            var child = items[i].Child;
            return centers[i] + (CrossStart(child.Frame) + CrossEnd(child.Frame)
                - CrossStart(child.Bounds) - CrossEnd(child.Bounds)) / 2;
        }
        var parentPort = (CrossStart(parent.Frame) + CrossEnd(parent.Frame)) / 2;
        var middle = items.Length / 2;
        var crossShift = parentPort - (PortAt((items.Length - 1) / 2) + PortAt(middle)) / 2;
        var crossObstacles = parent.Children.Where(other => other.Preferred.Direction.IsVertical() != vertical)
            .Select(other => other.Bounds.Translate(other.Offset)).ToArray();
        for (var i = 0; i < items.Length; i++)
        {
            var (child, wanted) = items[i];
            var depth = Math.Max(Project(wanted), FarEdge(parent.Frame) + BranchGeometry.ToggleDistance * 2 - NearEdge(child.Bounds));
            if (parent.OwnBoundaryMember is { } own && !BoundaryGeometry.IncludesDescendants(parent.Node)
                && !child.Boundaries.ContainsKey(parent.Node.Layout.BoundaryId))
                depth = Math.Max(depth, FarEdge(BoundaryGeometry.Frame(own)) + gap - NearEdge(child.Bounds));
            var cross = centers[i] - (CrossStart(child.Bounds) + CrossEnd(child.Bounds)) / 2;
            var across = crossAxis * (cross + crossShift);
            var box = child.Bounds.Translate(across);
            // Lay out horizontal branches first. If an upward or downward branch overlaps a horizontal subtree, move it farther out in its own direction.
            foreach (var obstacle in crossObstacles)
                if (CrossStart(box) < CrossEnd(obstacle) + gap && CrossStart(obstacle) < CrossEnd(box) + gap)
                    depth = Math.Max(depth, FarEdge(obstacle) + gap - NearEdge(child.Bounds));
            child.Offset = across + axis * depth;
            Add(parent, child);
        }
    }

    private static void Add(Subtree parent, Subtree child)
    {
        parent.Children.Add(child);
        parent.Bounds = parent.Bounds.Union(child.Bounds.Translate(child.Offset));
        if (!child.Node.Layout.Floating)
            parent.AttachedBounds = parent.AttachedBounds.Union(child.AttachedBounds.Translate(child.Offset));
        foreach (var (id, bounds) in child.Boundaries)
            IncludeBoundary(parent, id, bounds.Translate(child.Offset));
    }

    // Keep the raw member union separate so padding and the header are applied only once.
    private static void IncludeBoundary(Subtree tree, int id, Rect member)
    {
        var bounds = tree.Boundaries.TryGetValue(id, out var previous) ? previous.Union(member) : member;
        tree.Boundaries[id] = bounds;
        tree.Bounds = tree.Bounds.Union(BoundaryGeometry.Frame(bounds));
    }

    private static void CollectNodeFrames(Subtree tree, Vector offset, List<Rect> frames)
    {
        frames.Add(tree.Frame.Translate(offset));
        foreach (var child in tree.Children) CollectNodeFrames(child, offset + child.Offset, frames);
    }

    private static Vector AvoidFloatingCollisions(Rect bounds, Vector wanted, IEnumerable<Rect> occupied, double gap)
    {
        var box = bounds.Translate(wanted);
        if (!occupied.Any(rect => rect.Inflate(gap).Intersects(box))) return wanted;

        // Hold one axis fixed, find all ranges on the other axis that would overlap nodes, and choose the nearest available boundary.
        double Escape(bool vertical)
        {
            var blocked = new List<(double Start, double End)>();
            foreach (var frame in occupied)
            {
                var rect = frame.Inflate(gap);
                if (vertical ? box.Left < rect.Right && rect.Left < box.Right : box.Top < rect.Bottom && rect.Top < box.Bottom)
                    blocked.Add(vertical ? (rect.Top - box.Bottom, rect.Bottom - box.Top) : (rect.Left - box.Right, rect.Right - box.Left));
            }
            blocked.Sort((a, b) => a.Start.CompareTo(b.Start));
            var start = double.NegativeInfinity;
            var end = double.NegativeInfinity;
            foreach (var interval in blocked)
            {
                if (interval.Start >= end)
                {
                    if (start < 0 && end > 0) break;
                    (start, end) = interval;
                }
                else end = Math.Max(end, interval.End);
            }
            return start < 0 && end > 0 ? (Math.Abs(start) < end ? start : end) : 0;
        }
        var x = Escape(vertical: false);
        var y = Escape(vertical: true);
        return wanted + (Math.Abs(x) < Math.Abs(y) ? new Vector(x, 0) : new Vector(0, y));
    }
}
