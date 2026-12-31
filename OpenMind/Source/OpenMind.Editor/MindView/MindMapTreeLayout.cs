using Avalonia;

namespace OpenMind.MindView;

public static partial class MindMapTreeLayout
{
    internal readonly record struct Placement(Rect Bounds, BranchDirection Direction);
    private readonly record struct Metrics(Size Size, double Height, double Width)
    {
        internal double Span(BranchDirection direction) => direction.IsVertical() ? Width : Height;
    }

    internal static bool CanMoveFreely(MindMapNode node, bool isRoot = false) =>
        isRoot || node.Layout.Floating;

    // Lay out the entire tree in the central topic's local coordinates, then shift it as a whole. Clamping negative coordinates individually would flatten leftward and upward subtrees.
    public static void Arrange(IEnumerable<MindMapNode> roots, Func<MindMapNode, Size>? measured = null,
        Size? padding = null)
    {
        var left = padding?.Width ?? MindViewThemeResources.GetDouble(null, MindViewStyleKeys.DefaultRootXResource, 420);
        var top = padding?.Height ?? MindViewThemeResources.GetDouble(null, MindViewStyleKeys.DefaultRootYResource, 220);
        foreach (var root in roots)
        {
            var plan = PlanCore(root, measured, default, null, default, out var bounds);
            var shift = new Vector(
                Math.Max(48, left + root.Layout.OffsetX) - bounds.Left,
                Math.Max(48, top + root.Layout.OffsetY) - bounds.Top);
            foreach (var (node, position) in plan)
            {
                node.Direction = position.Direction;
                node.ArrangedSize = position.Bounds.Size;
                node.X = position.Bounds.X + shift.X;
                node.Y = position.Bounds.Y + shift.Y;
            }
            top = shift.Y + bounds.Bottom + MindMapLayoutMetrics.DefaultVerticalSpacing;
        }
    }

    // Apply the drag preview offset once to the top-level nodes of the selected branches. Use the same measurement and direction calculations for final placement.
    internal static Dictionary<MindMapNode, Placement> Plan(MindMapNode root,
        Func<MindMapNode, Size>? measured, Point origin = default,
        MindMapNode? moving = null, Vector delta = default) => PlanCore(root, measured, origin, moving, delta, out _);

    private static Dictionary<MindMapNode, Placement> PlanCore(MindMapNode root, Func<MindMapNode, Size>? measured,
        Point origin, MindMapNode? moving, Vector delta, out Rect bounds)
    {
        var levelGap = MindMapLayoutMetrics.DefaultHorizontalSpacing;
        var siblingGap = MindMapLayoutMetrics.DefaultVerticalSpacing;
        if (root.Layout.Style.Visual?.FontSize is double font && font is >= 6 and <= 144)
        {
            levelGap = Math.Max(levelGap, font * 3.55);
            siblingGap = Math.Max(siblingGap, font * 1.25);
        }
        var template = root.Layout.Arrangement;
        var primary = template.Primary();
        var metrics = new Dictionary<MindMapNode, Metrics>();
        var positions = new Dictionary<MindMapNode, Placement>();

        double Gap(bool primaryLevel) => primaryLevel || root.Layout.Style.Visual?.AlignLevels != true
            ? siblingGap : Math.Min(siblingGap, 12);

        Metrics Measure(MindMapNode node, int level)
        {
            var size = measured?.Invoke(node) ?? MindMapLayoutMetrics.EstimateNodeSize(node, level);
            var height = Math.Max(0, node.VisibleChildren.Count(c => !c.Layout.Floating) - 1) * Gap(level == 1);
            var width = height;
            foreach (var child in node.VisibleChildren)
            {
                var childSize = Measure(child, level + 1);
                if (child.Layout.Floating) continue;
                height += childSize.Height;
                width += childSize.Width;
            }

            return metrics[node] = new Metrics(size, Math.Max(size.Height, height), Math.Max(size.Width, width));
        }

        void PlaceChildren(Placement parent, IReadOnlyList<MindMapNode> children, BranchDirection direction, bool firstLevel = true)
        {
            if (children.Count == 0) return;

            // Anchor floating topics to the center of their owning topic without taking up layout space from adjacent branches.
            if (children.Any(c => c.Layout.Floating))
            {
                foreach (var floating in children.Where(c => c.Layout.Floating))
                {
                    var size = metrics[floating].Size;
                    var offset = new Vector(floating.Layout.OffsetX, floating.Layout.OffsetY);
                    if (ReferenceEquals(moving, floating)) offset += delta;
                    var point = parent.Bounds.Center + offset - new Vector(size.Width / 2, size.Height / 2);
                    var flow = floating.Layout.Arrangement.Primary();
                    var placement = new Placement(new Rect(point, size), flow);
                    positions.Add(floating, placement);
                    PlaceChildren(placement, floating.VisibleChildren, flow, false);
                }
                children = children.Where(c => !c.Layout.Floating).ToArray();
                if (children.Count == 0) return;
            }
            var spacing = Gap(firstLevel);
            var distance = firstLevel || root.Layout.Style.Visual?.AlignLevels != true ? levelGap : 34;
            var span = (children.Count - 1) * spacing;
            foreach (var child in children) span += metrics[child].Span(direction);
            var cursor = -span / 2;

            foreach (var child in children)
            {
                var box = metrics[child];
                var extent = box.Span(direction);
                // Keep regular node anchors from older files only for format compatibility. They no longer affect layout.
                var rect = Place(parent.Bounds, direction, box.Size, distance, cursor + extent / 2);
                var next = new Placement(rect, direction);
                positions.Add(child, next);
                PlaceChildren(next, child.VisibleChildren, direction, false);
                cursor += extent + spacing;
            }
        }

        var rootSize = Measure(root, 1).Size;
        if (ReferenceEquals(moving, root)) origin += delta;
        var center = new Placement(new Rect(origin, rootSize), primary);
        positions.Add(root, center);
        if (template.IsSplit())
        {
            var first = new List<MindMapNode>();
            var second = new List<MindMapNode>();
            // The root child order is the only split input. Editing descendants or folding a branch
            // must not move its peers to the opposite side.
            var index = 0;
            foreach (var branch in root.VisibleChildren)
            {
                if (branch.Layout.Floating) { first.Add(branch); continue; }
                (index++ % 2 == 0 ? first : second).Add(branch);
            }
            PlaceChildren(center, first, primary);
            PlaceChildren(center, second, primary.Opposite());
        }
        else PlaceChildren(center, root.VisibleChildren, primary);

        return PackSubtrees(root, positions, siblingGap, out bounds);
    }

    private static Rect Place(Rect parent, BranchDirection direction, Size size, double gap, double shift)
    {
        var center = direction.Anchor(parent, gap + direction.Depth(size) / 2) + direction.CrossAxis() * shift;
        return new Rect(center.X - size.Width / 2, center.Y - size.Height / 2, size.Width, size.Height);
    }
}
