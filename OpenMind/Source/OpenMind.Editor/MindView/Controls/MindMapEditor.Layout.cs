using global::Avalonia;
using global::Avalonia.Controls;
using global::Avalonia.Media;

namespace OpenMind.MindView.Controls;

public partial class MindMapEditor
{
    private MindMapColors? _colors;
    private MindMapColors PaletteColors => _colors ??= new MindMapColors(this);
    private TopicLayout Design => Roots is { Count: > 0 } ? Roots[0].Layout : default;
    private readonly Dictionary<MindMapNode, TopicInk> _inks = [];
    private readonly Dictionary<MindMapNode, NodeMetrics> _metrics = [];

    private void UpdateNodePosition(MindMapNode node)
    {
        if (!_nodeFrames.TryGetValue(node, out var control))
        {
            return;
        }

        Canvas.SetLeft(control, node.X);
        Canvas.SetTop(control, node.Y);
        if (!_geometryPending && ReferenceEquals(node, _toolbarNode)) PositionNodeAddChildButton();
    }

    private readonly Dictionary<(MindMapNode Parent, BranchDirection Flow), double> _branchJunctions = [];
    private readonly Dictionary<(MindMapNode Parent, BranchDirection Flow), global::Avalonia.Controls.Shapes.Path> _branchStems = [];

    private void UpdateConnectors()
    {
        _branchJunctions.Clear();
        foreach (var connector in _connectors)
        {
            if (!_nodeFrames.ContainsKey(connector.Parent) || !_nodeFrames.ContainsKey(connector.Child)) continue;
            var flow = DirectionOf(connector.Child);
            var key = (connector.Parent, flow);
            var inset = BranchGeometry.JoinDistance(DisplayBounds(connector.Parent), DisplayBounds(connector.Child), flow);
            _branchJunctions[key] = Math.Min(_branchJunctions.GetValueOrDefault(key, BranchGeometry.ToggleDistance), inset);
        }
        foreach (var connector in _connectors)
        {
            var flow = DirectionOf(connector.Child);
            var key = (connector.Parent, flow);
            if (!_branchJunctions.TryGetValue(key, out var inset)) continue;
            var parent = DisplayBounds(connector.Parent);
            connector.Path.Data = BranchGeometry.Connect(parent, DisplayBounds(connector.Child), flow, inset,
                MindMapDocumentCodec.LineFor(connector.Parent.Layout.Style.Visual, Design.Line));
            if (!_branchStems.TryGetValue(key, out var stem))
            {
                stem = new global::Avalonia.Controls.Shapes.Path { IsHitTestVisible = false, StrokeLineCap = PenLineCap.Round };
                _connectorLayer.Children.Insert(0, stem);
                _branchStems.Add(key, stem);
            }
            stem.Stroke = MindMapColors.Brush(connector.Parent.Layout.Style.Visual?.LineColor) ?? _inks[connector.Parent].Line;
            stem.StrokeThickness = LineWidth(connector.Parent);
            stem.IsVisible = inset > 0;
            stem.Data = BranchGeometry.Stem(parent, flow, inset);
        }
        foreach (var stale in _branchStems.Keys.Where(key => !_branchJunctions.ContainsKey(key)).ToArray())
        {
            _connectorLayer.Children.Remove(_branchStems[stale]);
            _branchStems.Remove(stale);
        }
        UpdateConnectorClip();
        UpdateDecorations();
    }

    private void UpdateConnectorClip()
    {
        if (_connectors.Count == 0 || _nodeFrames.Count == 0)
        {
            _connectorLayer.Clip = null;
            return;
        }

        // Transparent and text-only topics leave lines visible through them. Clip out all node bounds on the same layer to keep lines off the text.
        var frames = _nodeFrames.Keys.Select(node => DisplayBounds(node)).ToArray();
        var bounds = frames[0];
        foreach (var frame in frames) bounds = bounds.Union(frame);
        var clip = new StreamGeometry();
        using (var context = clip.Open())
        {
            context.SetFillRule(FillRule.EvenOdd);
            AddRect(bounds.Inflate(32));
            foreach (var frame in frames) AddRect(frame);

            void AddRect(Rect rect)
            {
                context.BeginFigure(rect.TopLeft, isFilled: true);
                context.LineTo(rect.TopRight);
                context.LineTo(rect.BottomRight);
                context.LineTo(rect.BottomLeft);
                context.EndFigure(isClosed: true);
            }
        }
        _connectorLayer.Clip = clip;
    }

    private void EnsureCanvasSize()
    {
        var nodes = _nodeFrames.Keys.ToList();
        var horizontalPadding = GetCanvasHorizontalPadding();
        var verticalPadding = GetCanvasVerticalPadding();
        var width = nodes.Count == 0
            ? MinCanvasWidth + horizontalPadding
            : nodes.Max(node => node.X + GetRenderedNodeSize(node).Width + horizontalPadding);
        var height = nodes.Count == 0
            ? MinCanvasHeight + verticalPadding
            : nodes.Max(node => node.Y + GetRenderedNodeSize(node).Height + verticalPadding);

        if (nodes.Count != 0 && _boundaries.Count != 0)
        {
            var bounds = IncludeBoundaryFrames(DisplayBounds(nodes[0]));
            width = Math.Max(width, bounds.Right + horizontalPadding);
            height = Math.Max(height, bounds.Bottom + verticalPadding);
        }
        _canvas.Width = Math.Max(MinCanvasWidth + horizontalPadding, width);
        _canvas.Height = Math.Max(MinCanvasHeight + verticalPadding, height);
    }

    private double GetCanvasHorizontalPadding()
    {
        var viewportWidth = _scrollViewer.Viewport.Width;
        if (viewportWidth <= 0 || _zoomScale <= 0)
        {
            return MinCanvasHorizontalPadding;
        }

        return Math.Max(MinCanvasHorizontalPadding, viewportWidth / _zoomScale);
    }

    private double GetCanvasVerticalPadding()
    {
        var viewportHeight = _scrollViewer.Viewport.Height;
        if (viewportHeight <= 0 || _zoomScale <= 0)
        {
            return MinCanvasVerticalPadding;
        }

        return Math.Max(MinCanvasVerticalPadding, viewportHeight / _zoomScale);
    }

    private Size GetRenderedNodeSize(MindMapNode node)
    {
        if (node.ArrangedSize is { Width: > 0, Height: > 0 }) return node.ArrangedSize;
        return EstimateFrameSize(node);
    }

    private Size MeasureFrameSize(MindMapNode node)
    {
        if (_nodeFrames.TryGetValue(node, out var frame))
        {
            // Measure the current contents, not the last arranged bounds (which may still
            // belong to the previous title, note, link presentation or theme).
            frame.Measure(Size.Infinity);
            if (frame.DesiredSize is { Width: > 0, Height: > 0 } size) return size;
        }
        return EstimateFrameSize(node);
    }

    private Size EstimateFrameSize(MindMapNode node)
    {
        var metrics = GetNodeMetrics(node);
        return MindMapLayoutMetrics.EstimateNodeSize(node, GetNodeLevel(node), metrics.Placeholder);
    }

    private NodeMetrics GetNodeMetrics(MindMapNode node)
    {
        if (_metrics.TryGetValue(node, out var cached)) return cached;
        var level = GetNodeLevel(node);
        var size = MindMapLayoutMetrics.GetSizeMetrics(level);
        var ink = _inks[node];
        var style = node.Layout.Style;
        var shape = style.Shape == TopicShape.Auto ? level switch
        {
            1 => TopicShape.Solid,
            2 => TopicShape.Rounded,
            _ => TopicShape.Plain
        } : style.Shape;

        var solid = shape == TopicShape.Solid;
        var plain = shape is TopicShape.Plain or TopicShape.Underline;
        var underline = shape == TopicShape.Underline;
        var radius = shape switch
        {
            TopicShape.Rectangle or TopicShape.Underline or TopicShape.Diamond or TopicShape.Hexagon => new CornerRadius(0),
            TopicShape.Capsule => new CornerRadius(21),
            _ when level == 1 => GetResourceCornerRadius(MindViewStyleKeys.RootCornerRadiusResource, new CornerRadius(7)),
            _ when level == 2 => GetResourceCornerRadius(MindViewStyleKeys.BranchCornerRadiusResource, new CornerRadius(6)),
            _ => GetResourceCornerRadius(MindViewStyleKeys.LeafCornerRadiusResource, new CornerRadius(5))
        };
        var padding = shape == TopicShape.Capsule ? new Thickness(14, 5)
            : !plain && level > 2 ? new Thickness(9, 4)
            : plain && level < 3 ? new Thickness(5, 2) : size.Padding;
        var thickness = underline ? new Thickness(0, 0, 0, 2) : new Thickness(plain || solid ? 0 : 1);
        var visual = style.Visual;
        var fontSize = visual?.FontSize is >= 6 and <= 144 ? visual.FontSize.Value : size.FontSize;
        var weight = visual?.FontWeight switch
        {
            "bold" => FontWeight.Bold, "normal" => FontWeight.Regular,
            var value when int.TryParse(value, out var n) && n is >= 100 and <= 900 => (FontWeight)n,
            _ => level <= 2 ? FontWeight.SemiBold : FontWeight.Regular
        };
        if (visual is { Shape: not null } && !plain)
        {
            if (visual.BorderWidth is >= 0 and <= 12) thickness = new Thickness(visual.BorderWidth.Value);
            padding = level > 2 ? new Thickness(fontSize * 0.46, fontSize * 0.44)
                : new Thickness(fontSize, fontSize * 0.58);
            if (shape == TopicShape.Rounded) radius = new CornerRadius(8);
        }
        if (visual?.BorderWidth is >= 0 and <= 12 && shape != TopicShape.Plain)
            thickness = underline ? new Thickness(0, 0, 0, visual.BorderWidth.Value) : new Thickness(visual.BorderWidth.Value);
        else if (solid && (visual?.Border != null || visual?.BorderPattern != null)) thickness = new Thickness(1);
        if (shape is TopicShape.Diamond or TopicShape.Hexagon)
            padding = new Thickness(Math.Max(20, fontSize * 1.4), Math.Max(8, fontSize * .65));
        return _metrics[node] = new NodeMetrics(
            size.MinWidth, size.MaxWidth, size.MinHeight, radius,
            Background: solid ? ink.Solid : plain ? Brushes.Transparent : ink.Fill,
            BorderBrush: shape == TopicShape.Plain ? Brushes.Transparent : underline ? MindMapColors.Brush(visual?.Border) ?? ink.Line : ink.Edge,
            BorderThickness: thickness, Padding: padding,
            BoxShadow: solid && level == 1 ? GetResourceBoxShadows(MindViewStyleKeys.RootBoxShadowResource, "0 6 18 0 #16000000") : default,
            Foreground: solid ? ink.OnSolid : plain && visual?.Text == null && style.Tone == TopicTone.Auto ? GetPrimaryTextBrush() : ink.Text,
            FontSize: fontSize, FontWeight: weight,
            Placeholder: level == 1 ? CenterTopicPlaceholder : TopicPlaceholder, IsSolid: solid || visual?.Fill != null, IsUnderline: underline,
            HoverBackground: solid ? ink.Solid : plain ? ink.Fill : ink.Selected,
            SelectedBackground: solid ? ink.Solid : ink.Selected,
            Ink: ink);
    }

    private sealed record Connector(MindMapNode Parent, MindMapNode Child, global::Avalonia.Controls.Shapes.Path Path);

    private sealed record ConnectorWorkItem(MindMapNode Parent, MindMapNode Child);

    private sealed record NodeMetrics(
        double MinWidth,
        double MaxWidth,
        double MinHeight,
        CornerRadius CornerRadius,
        IBrush Background,
        IBrush BorderBrush,
        Thickness BorderThickness,
        Thickness Padding,
        BoxShadows BoxShadow,
        IBrush Foreground,
        double FontSize,
        FontWeight FontWeight,
        string Placeholder,
        bool IsSolid,
        bool IsUnderline,
        IBrush HoverBackground,
        IBrush SelectedBackground,
        TopicInk Ink);

    private void ApplyTheme()
    {
        _colors = null;
        var canvasBrush = MindMapColors.Brush(Design.Style.Visual?.Canvas) ?? GetCanvasBackgroundBrush();
        _canvas.MinWidth = MinCanvasWidth;
        _canvas.MinHeight = MinCanvasHeight;
        _canvas.Background = Brushes.Transparent;
        _viewport.Background = canvasBrush;
        _scrollViewer.Background = Brushes.Transparent;
        _canvasGrid.IsVisible = Design.Style.Visual?.Canvas == null;
        _canvasGrid.Foreground = GetResourceBrush("FgMetaBrush");
    }

    private IBrush GetCanvasBackgroundBrush()
    {
        return GetResourceBrush(MindViewStyleKeys.CanvasBackgroundBrushResource);
    }

    private IBrush GetSelectionBrush()
    {
        return GetResourceBrush(MindViewStyleKeys.SelectionBrushResource);
    }

    private IBrush GetPanelBorderBrush()
    {
        return GetResourceBrush(MindViewStyleKeys.PanelBorderBrushResource);
    }

    private IBrush GetPrimaryTextBrush()
    {
        return GetResourceBrush(MindViewStyleKeys.PrimaryTextBrushResource);
    }

    private IBrush GetSecondaryTextBrush()
    {
        return GetResourceBrush(MindViewStyleKeys.SecondaryTextBrushResource);
    }

    private IBrush GetResourceBrush(string key) => MindViewThemeResources.GetBrush(this, key);

    private double GetResourceDouble(string key, double fallback)
    {
        return MindViewThemeResources.GetDouble(this, key, fallback);
    }

    private int GetResourceInt32(string key, int fallback)
    {
        return MindViewThemeResources.GetInt32(this, key, fallback);
    }

    private Thickness GetResourceThickness(string key, Thickness fallback)
    {
        return MindViewThemeResources.GetThickness(this, key, fallback);
    }

    private CornerRadius GetResourceCornerRadius(string key, CornerRadius fallback)
    {
        return MindViewThemeResources.GetCornerRadius(this, key, fallback);
    }

    private BoxShadows GetResourceBoxShadows(string key, string fallback)
    {
        return MindViewThemeResources.GetBoxShadows(this, key, fallback);
    }
}
