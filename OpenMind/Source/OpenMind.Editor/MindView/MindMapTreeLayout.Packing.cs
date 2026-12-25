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
        internal Vector Offset { get; set; }
        internal List<Subtree> Children { get; } = [];
    }

    // 先算出原本要放的位置，再从叶子向上按实际子树包围盒留位，最后一次性写出坐标。
    // 避让是派生布局，不写回独立主题的手动位置；改文字、折叠或再拖动时可以重新计算。
    private static Dictionary<MindMapNode, Placement> PackSubtrees(MindMapNode root,
        Dictionary<MindMapNode, Placement> preferred, double gap)
    {
        var align = root.Layout.Style.Visual?.AlignLevels == true;
        var tree = Build(root);
        Write(tree, tree.Preferred.Bounds.Position - default(Point));
        return preferred;

        Subtree Build(MindMapNode node)
        {
            var tree = new Subtree(node, preferred[node]);
            var spacing = node != root && align ? Math.Min(gap, 12) : gap;
            var children = node.VisibleChildren.Select(Build).ToArray();
            foreach (var group in children.Where(child => !child.Node.Layout.Floating)
                         .GroupBy(child => child.Preferred.Direction).OrderBy(group => group.Key.IsVertical()))
                PackDirection(tree, group.Key, group, spacing);

            if (children.Any(child => child.Node.Layout.Floating))
            {
                var occupied = new List<Rect>();
                CollectFrames(tree, default, occupied);
                foreach (var child in children.Where(child => child.Node.Layout.Floating))
                {
                    var wanted = child.Preferred.Bounds.Position - tree.Preferred.Bounds.Position;
                    child.Offset = AvoidFloatingCollisions(child.Bounds, wanted, occupied, spacing);
                    Add(tree, child);
                    CollectFrames(child, child.Offset, occupied);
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
            var cross = centers[i] - (CrossStart(child.Bounds) + CrossEnd(child.Bounds)) / 2;
            var across = crossAxis * (cross + crossShift);
            var box = child.Bounds.Translate(across);
            // 横向分支先排；向上／下的分支若撞进横向子树，就沿自己的方向向外让开。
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
    }

    private static void CollectFrames(Subtree tree, Vector offset, List<Rect> frames)
    {
        frames.Add(tree.Frame.Translate(offset));
        foreach (var child in tree.Children) CollectFrames(child, offset + child.Offset, frames);
    }

    private static Vector AvoidFloatingCollisions(Rect bounds, Vector wanted, List<Rect> occupied, double gap)
    {
        var box = bounds.Translate(wanted);
        if (!occupied.Any(rect => rect.Inflate(gap).Intersects(box))) return wanted;

        // 固定一个轴，在另一个轴上求所有会撞到节点的区间，取最近的可用边界。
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
