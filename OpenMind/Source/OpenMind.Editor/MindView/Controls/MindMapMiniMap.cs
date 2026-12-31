using global::Avalonia;
using global::Avalonia.Controls;
using global::Avalonia.Input;
using global::Avalonia.Media;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace OpenMind.MindView.Controls;

public class MindMapMiniMap : Control
{
    public static readonly StyledProperty<ObservableCollection<MindMapNode>?> RootsProperty =
        AvaloniaProperty.Register<MindMapMiniMap, ObservableCollection<MindMapNode>?>(nameof(Roots));

    public static readonly StyledProperty<Rect> ViewportBoundsProperty =
        AvaloniaProperty.Register<MindMapMiniMap, Rect>(nameof(ViewportBounds));

    private double PreviewPadding => GetResourceDouble(MindViewStyleKeys.MiniMapPreviewPaddingResource, 14);

    private readonly List<MindMapNode> _observedNodes = [];
    private readonly List<INotifyCollectionChanged> _observedCollections = [];
    private Func<Point, Point>? _toCanvasPoint;

    public event EventHandler<Point>? MapPointRequested;

    public MindMapMiniMap()
    {
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) =>
        {
            InvalidateVisual();
        };
    }

    public ObservableCollection<MindMapNode>? Roots
    {
        get => GetValue(RootsProperty);
        set => SetValue(RootsProperty, value);
    }

    public Rect ViewportBounds
    {
        get => GetValue(ViewportBoundsProperty);
        set => SetValue(ViewportBoundsProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == RootsProperty)
        {
            RewireTree();
        }

        if (change.Property == RootsProperty
            || change.Property == ViewportBoundsProperty)
        {
            InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || _toCanvasPoint is null)
        {
            return;
        }

        MapPointRequested?.Invoke(this, _toCanvasPoint(e.GetPosition(this)));
        e.Handled = true;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        var background = GetResourceBrush(MindViewStyleKeys.MiniMapBackgroundBrushResource);
        var border = new Pen(GetResourceBrush(MindViewStyleKeys.MiniMapBorderBrushResource), 1);
        context.DrawRectangle(background, border, new RoundedRect(Bounds, 6));

        var nodes = FlattenNodes();
        if (nodes.Count == 0)
        {
            _toCanvasPoint = null;
            return;
        }

        var nodeLookup = nodes.ToDictionary(node => node.Node);
        var mapBounds = GetMapBounds(nodes);
        // Draw the minimap using scaled node coordinates so it always shows the current map structure and viewport position.
        var scale = Math.Min(
            Math.Max(0.01, (Bounds.Width - PreviewPadding * 2) / mapBounds.Width),
            Math.Max(0.01, (Bounds.Height - PreviewPadding * 2) / mapBounds.Height));

        var contentWidth = mapBounds.Width * scale;
        var contentHeight = mapBounds.Height * scale;
        var offset = new Vector(
            (Bounds.Width - contentWidth) / 2 - mapBounds.X * scale,
            (Bounds.Height - contentHeight) / 2 - mapBounds.Y * scale);

        Point ToPreview(Point point) => new(point.X * scale + offset.X, point.Y * scale + offset.Y);
        _toCanvasPoint = point => new Point((point.X - offset.X) / scale, (point.Y - offset.Y) / scale);

        if (Roots is not null)
        {
            foreach (var root in Roots)
            {
                DrawConnectors(context, root, nodeLookup, ToPreview);
            }
        }

        foreach (var node in nodes)
        {
            DrawNode(context, node, ToPreview);
        }

        if (ViewportBounds.Width > 0 && ViewportBounds.Height > 0)
        {
            var topLeft = ToPreview(ViewportBounds.Position);
            var bottomRight = ToPreview(ViewportBounds.BottomRight);
            var rect = new Rect(topLeft, bottomRight).Intersect(Bounds.Deflate(4));
            if (rect.Width > 2 && rect.Height > 2)
            {
                context.DrawRectangle(
                    GetResourceBrush(MindViewStyleKeys.MiniMapViewportBrushResource),
                    new Pen(GetResourceBrush(MindViewStyleKeys.SelectionBrushResource), 1.2),
                    rect);
            }
        }
    }

    private void RewireTree()
    {
        foreach (var node in _observedNodes)
        {
            node.PropertyChanged -= HandleNodeChanged;
        }

        foreach (var collection in _observedCollections)
        {
            collection.CollectionChanged -= HandleTreeChanged;
        }

        _observedNodes.Clear();
        _observedCollections.Clear();

        if (Roots is null)
        {
            return;
        }

        Roots.CollectionChanged += HandleTreeChanged;
        _observedCollections.Add(Roots);

        foreach (var root in Roots)
        {
            WatchNode(root);
        }
    }

    private void WatchNode(MindMapNode node)
    {
        _observedNodes.Add(node);
        node.PropertyChanged += HandleNodeChanged;
        node.Children.CollectionChanged += HandleTreeChanged;
        _observedCollections.Add(node.Children);

        foreach (var child in node.Children)
        {
            WatchNode(child);
        }
    }

    private void HandleNodeChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MindMapNode.Title)
            or nameof(MindMapNode.Note)
            or nameof(MindMapNode.X)
            or nameof(MindMapNode.Y)
            or nameof(MindMapNode.Layout)
            or nameof(MindMapNode.AccentColor))
        {
            InvalidateVisual();
        }
    }

    private void HandleTreeChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RewireTree();
        InvalidateVisual();
    }

    private List<PreviewNode> FlattenNodes()
    {
        var nodes = new List<PreviewNode>();
        if (Roots is null)
        {
            return nodes;
        }

        foreach (var root in Roots)
        {
            AppendNode(root, 1, nodes, new MindMapColors(this), root.Layout.Palette, null);
        }

        return nodes;
    }

    private static void AppendNode(MindMapNode node, int level, List<PreviewNode> nodes,
        MindMapColors colors, MapPalette palette, TopicInk? parent)
    {
        var ink = colors.Resolve(node, parent, level, palette);
        var size = node.ArrangedSize == default ? MindMapLayoutMetrics.EstimateNodeSize(node, level) : node.ArrangedSize;
        nodes.Add(new PreviewNode(node, level, size, ink));
        foreach (var child in node.VisibleChildren)
        {
            AppendNode(child, level + 1, nodes, colors, palette, ink);
        }
    }

    private static Rect GetMapBounds(IReadOnlyCollection<PreviewNode> nodes)
    {
        var minX = nodes.Min(node => node.Node.X);
        var minY = nodes.Min(node => node.Node.Y);
        var maxX = nodes.Max(node => node.Node.X + node.Size.Width);
        var maxY = nodes.Max(node => node.Node.Y + node.Size.Height);
        return new Rect(minX - 40, minY - 32, maxX - minX + 80, maxY - minY + 64);
    }

    private void DrawConnectors(
        DrawingContext context,
        MindMapNode parent,
        IReadOnlyDictionary<MindMapNode, PreviewNode> nodes,
        Func<Point, Point> toPreview)
    {
        var line = Roots is { Count: > 0 } ? Roots[0].Layout.Line : default;
        if (!nodes.TryGetValue(parent, out var parentPreview))
        {
            return;
        }

        foreach (var child in parent.VisibleChildren)
        {
            if (!nodes.TryGetValue(child, out var childPreview))
            {
                continue;
            }

            var flow = child.Direction;
            var start = toPreview(flow.Anchor(parentPreview.Bounds));
            var end = toPreview(flow.Opposite().Anchor(childPreview.Bounds));
            var geometry = BranchGeometry.Create(start, end, line, flow.IsVertical());
            if (!child.Layout.Floating) context.DrawGeometry(null, new Pen(childPreview.Ink.Line, 1), geometry);
            DrawConnectors(context, child, nodes, toPreview);
        }
    }

    private void DrawNode(DrawingContext context, PreviewNode node, Func<Point, Point> toPreview)
    {
        var topLeft = toPreview(new Point(node.Node.X, node.Node.Y));
        var bottomRight = toPreview(new Point(node.Node.X + node.Size.Width, node.Node.Y + node.Size.Height));
        var rect = new Rect(topLeft, bottomRight);
        var kind = MindMapLayoutMetrics.GetVisualKind(node.Level);

        if (kind == MindMapNodeVisualKind.Leaf)
        {
            var lineHeight = Math.Clamp(rect.Height * 0.18, 1.2, 3.2);
            var lineRect = new Rect(rect.X, rect.Center.Y - lineHeight / 2, Math.Max(6, rect.Width), lineHeight);
            context.DrawRectangle(WithOpacity(node.Ink.Line, 0.85), null, lineRect);
            return;
        }

        context.DrawRectangle(node.Ink.Solid, null, new RoundedRect(rect, 4));
    }

    private sealed record PreviewNode(MindMapNode Node, int Level, Size Size, TopicInk Ink)
    {
        internal Rect Bounds => new Rect(new Point(Node.X, Node.Y), Size);
    }

    private IBrush GetResourceBrush(string key) => MindViewThemeResources.GetBrush(this, key);

    private static IBrush WithOpacity(IBrush brush, double opacity)
    {
        return brush is ISolidColorBrush solidColorBrush
            ? new SolidColorBrush(solidColorBrush.Color, opacity)
            : brush;
    }

    private double GetResourceDouble(string key, double fallback)
    {
        return MindViewThemeResources.GetDouble(this, key, fallback);
    }

}
