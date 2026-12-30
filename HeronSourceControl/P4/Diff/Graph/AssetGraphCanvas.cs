using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Heron.ClientControls.Graphs;
using Avalonia.Media;
using HeronUAssetDiff.Core;

namespace HeronUAssetDiff;

internal sealed class AssetGraphCanvas : GraphViewport
{
    private static readonly Typeface Regular = new(FontFamily.Default), Bold = new(FontFamily.Default, weight: FontWeight.SemiBold);
    private static readonly StreamGeometry ExecutionPort = StreamGeometry.Parse("M-5,-5 L0,-5 L5,0 L0,5 L-5,5 Z");
    private IBrush Body => GraphBrush("BgSurfaceBrush");
    private IBrush Text => GraphBrush("TextPrimaryBrush");
    private IBrush Muted => GraphBrush("TextSecondaryBrush");
    private IBrush Highlight => GraphBrush("BorderSelectedBrush");
    private IBrush Added => GraphBrush("TextSuccessBrush");
    private IBrush Removed => GraphBrush("TextDangerBrush");
    private IBrush Modified => GraphBrush("TextWarningBrush");
    private IBrush Blue => GraphBrush("SyntaxTypeBrush");
    private IBrush Violet => GraphBrush("SyntaxKeywordBrush");
    private IBrush Aqua => GraphBrush("TextLinkBrush");
    private IBrush Comment => GraphBrush("TextSecondaryBrush");

    private readonly Dictionary<(string, IBrush, double, double, bool), FormattedText> labels = [];
    private readonly List<(GraphWire Wire, StreamGeometry Path, Rect Area)> paths = [];
    private readonly HashSet<string> adjacent = [];
    private readonly HashSet<(string, string?)> connected = [];
    private Dictionary<string, GraphBox> boxes = [];
    private string? selection;
    private GraphCard? hovered;
    private HashSet<string>? matches;

    public event Action<GraphCard?>? Selected;
    public event Action<GraphCard>? Activated;
    public GraphCard? Current => selection != null ? boxes.GetValueOrDefault(selection)?.Card : null;

    public AssetGraphCanvas()
    {
        MaximumFitZoom = 1.22;
        ActualThemeVariantChanged += (_, _) => labels.Clear();
        GraphHovered += point => Hover(point is { } p ? Hit(p) : null);
        GraphClicked += (point, count) =>
        {
            var card = Hit(point);
            if (count == 2 && card != null) Activated?.Invoke(card);
            else SelectCard(card?.Id, false);
        };
    }

    public void ShowPage(GraphPage page)
    {
        Hover(null);
        labels.Clear();
        paths.Clear();
        connected.Clear();
        adjacent.Clear();
        selection = null;
        matches = null;
        boxes = GraphBox.Arrange(page);
        var extent = boxes.Values.Select(b => b.Bounds).Aggregate((a, b) => a.Union(b));
        var layout = extent;
        int upper = 0, lower = 0;
        foreach (var wire in page.Wires)
        {
            var route = wire.Route;
            var from = boxes[route.From].Anchor(route.Output, true);
            var to = boxes[route.To].Anchor(route.Input, false);
            connected.Add((route.From, route.Output));
            connected.Add((route.To, route.Input));
            double? lane = null;
            if (to.X <= from.X + 8)
            {
                var region = page.Mode == GraphMode.Blueprint
                    ? boxes[route.From].Bounds.Union(boxes[route.To].Bounds) : layout;
                bool above = from.Y + to.Y <= 2 * layout.Center.Y;
                lane = above ? region.Top - 34 - 14 * (upper++ % 8) : region.Bottom + 34 + 14 * (lower++ % 8);
            }
            var path = GraphConnector.Curve(from, to, lane);
            var area = path.Bounds.Inflate(8);
            extent = extent.Union(area);
            paths.Add((wire, path, area));
        }
        ResetView(extent);
    }

    public void SetMatches(HashSet<string>? ids)
    {
        matches = ids;
        InvalidateVisual();
    }

    public void SelectCard(string? id, bool center)
    {
        selection = id;
        adjacent.Clear();
        if (id != null)
        {
            foreach (var (wire, _, _) in paths)
            {
                if (wire.Route.From == id) adjacent.Add(wire.Route.To);
                if (wire.Route.To == id) adjacent.Add(wire.Route.From);
            }
            if (center) FocusOn(boxes[id].Bounds.Center);
        }
        Selected?.Invoke(Current);
        InvalidateVisual();
    }

    private void Hover(GraphCard? card)
    {
        if (ReferenceEquals(hovered, card)) return;
        hovered = card;
        ToolTip.SetTip(this, card == null ? null : new TextBlock
        {
            Text = string.Join("\n", new[] { card.Title, card.Subtitle, card.Note, card.Warning }.Where(s => !string.IsNullOrEmpty(s))),
            MaxWidth = 400, MaxLines = 6, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
        });
        InvalidateVisual();
    }

    private GraphCard? Hit(Point point) => boxes.Values.LastOrDefault(box => box.Bounds.Contains(point))?.Card;

    protected override void DrawGraph(DrawingContext dc, Rect visible)
    {
        visible = visible.Inflate(20);
        foreach (var box in boxes.Values)
        {
            if (box.Card.CommentSize == null || !visible.Intersects(box.Bounds)) continue;
            var accent = selection == box.Card.Id ? Highlight : DiffColor(box.Card.Kind) ?? Comment;
            using (dc.PushOpacity(.08)) dc.DrawRectangle(accent, null, box.Bounds);
            dc.DrawRectangle(null, new Pen(accent, 1.3), box.Bounds);
            Label(dc, box.Card.Title, box.Bounds.X + 12, box.Bounds.Y + 6, box.Bounds.Width - 24, accent, 15, true);
        }
        foreach (var (wire, geometry, area) in paths)
        {
            if (!visible.Intersects(area)) continue;
            var focus = hovered?.Id ?? selection;
            bool focused = focus == wire.Route.From || focus == wire.Route.To;
            var color = DiffColor(wire.Kind) ?? PinColor(wire.Type);
            bool dashed = wire.Kind == ComparisonKind.Removed || wire.Type == AssetGraphWires.SoftWire;
            using var opacity = dc.PushOpacity(focused ? 1 : selection != null ? .32 : .86);
            double thickness = focused ? 3.4 : wire.Type == "exec" ? 2.6 : 2.1;
            dc.DrawGeometry(null, new Pen(color, thickness, dashed ? DashStyle.Dash : null), geometry);
            if (wire.Route.Input == null)
            {
                var end = boxes[wire.Route.To].Anchor(null, false);
                GraphConnector.Arrow(dc, new Pen(color, thickness), end);
            }
        }
        foreach (var box in boxes.Values)
        {
            if (box.Card.CommentSize != null || !visible.Intersects(box.Bounds)) continue;
            bool active = selection == box.Card.Id;
            bool dim = !active && box.Card != hovered && !adjacent.Contains(box.Card.Id) && (matches != null
                ? !matches.Contains(box.Card.Id) : selection != null);
            using var opacity = dc.PushOpacity(dim ? .73 : 1);
            DrawBox(dc, box, active);
        }
    }

    private void DrawBox(DrawingContext dc, GraphBox box, bool active)
    {
        var card = box.Card;
        var rect = box.Bounds;
        var accent = card.Style switch
        {
            NodeStyle.Event => Removed, NodeStyle.Variable => Added, NodeStyle.Flow => Violet,
            NodeStyle.Asset => Aqua, NodeStyle.Comment => Comment, NodeStyle.Shadow => Modified, _ => Blue,
        };
        var change = DiffColor(card.Kind);
        bool match = matches?.Contains(card.Id) == true;
        var outline = active || match || card == hovered ? Highlight : change ?? GraphBrush("BorderStrongBrush");
        if (active)
        {
            using var halo = dc.PushOpacity(.14);
            dc.DrawRectangle(Highlight, null, rect.Inflate(5));
        }
        dc.DrawRectangle(Body, new Pen(outline, active ? 2.5 : change != null || match || card == hovered ? 1.8 : 1.25), rect);
        dc.DrawRectangle(accent, null, new Rect(rect.X + 12, rect.Y + 13, 3, 30));
        if (ZoomFactor < .16) return;
        string tag = card.Warning != null ? Tr("diff.warning") : card.Kind switch
        {
            ComparisonKind.Added => Tr("diff.added"), ComparisonKind.Removed => Tr("diff.removed"), ComparisonKind.Modified => Tr("common.modified"), _ => "",
        };
        // Keep titles legible when a CL tree and the inspector share the window.
        // Fixed detail levels bound the number of cached text layouts while zooming.
        bool compact = ZoomFactor < .7;
        bool medium = ZoomFactor < .9;
        double width = rect.Width - (tag == "" ? 34 : compact ? 60 : 96);
        double titleSize = ZoomFactor < .43 ? 25 : compact ? 20 : medium ? 17 : 15;
        Label(dc, card.Title, rect.X + 24, rect.Y + (compact ? 27 - titleSize * .68 : 6), width, Text, titleSize, true);
        if (!compact)
            Label(dc, card.Subtitle, rect.X + 24, rect.Y + 30, rect.Width - 36, Muted, medium ? 14 : 12);
        if (tag != "")
        {
            var fg = card.Warning != null ? Modified : change!;
            if (compact)
            {
                var symbol = card.Warning != null ? "!" : card.Kind switch
                {
                    ComparisonKind.Added => "+", ComparisonKind.Removed => "−", ComparisonKind.Modified => "Δ", _ => "!",
                };
                Label(dc, symbol, rect.Right - 26, rect.Top + 12, 24, fg, 21, true);
            }
            else
            {
                using (dc.PushOpacity(.12))
                    dc.DrawRectangle(fg, null, new Rect(rect.Right - 70, rect.Top + 8, 60, 21));
                Label(dc, tag, rect.Right - 64, rect.Top + 10, 54, fg, medium ? 13 : 12, true);
            }
        }
        if (box.Inputs.Length + box.Outputs.Length > 0)
        {
            dc.DrawLine(new Pen(GraphBrush("DividerBrush")), new(rect.X + 12, rect.Top + 54), new(rect.Right - 12, rect.Top + 54));
            DrawPorts(box.Inputs, box.Outputs.Length, false);
            DrawPorts(box.Outputs, box.Inputs.Length, true);
        }
        if (ZoomFactor >= .43 && card.Note is { Length: > 0 } note)
            Label(dc, note, rect.Left + 14, rect.Bottom - 26, rect.Width - 28, Modified, compact ? 17 : medium ? 14 : 12);

        void DrawPorts(GraphPort[] ports, int oppositeCount, bool output)
        {
            for (int i = 0; i < ports.Length; ++i)
            {
                var pin = ports[i];
                double y = rect.Y + GraphBox.FirstPort + GraphBox.Row * i;
                var anchor = new Point(output ? rect.Right : rect.Left, y);
                var color = PinColor(pin.Category);
                var changed = DiffColor(pin.Kind);
                bool attached = connected.Contains((card.Id, pin.Key));
                if (changed != null) dc.DrawEllipse(null, new Pen(changed, 1.5), anchor, 8, 8);
                if (pin.Category == "exec")
                {
                    using var marker = dc.PushTransform(Matrix.CreateTranslation(anchor.X, anchor.Y));
                    dc.DrawGeometry(attached ? color : Body, new Pen(color, 1.4), ExecutionPort);
                }
                else dc.DrawEllipse(attached ? color : Body, new Pen(color, 1.8), anchor, 4.5, 4.5);
                if (ZoomFactor < .43) continue;
                double limit = (i < oppositeCount ? rect.Width / 2 - 20 : rect.Width - 28);
                string line = !output && !attached && pin.Value.Length > 0 ? $"{pin.Label}  ·  {pin.Value}" : pin.Label;
                double size = compact ? 18 : medium ? 15 : 13;
                Label(dc, line, output ? rect.Right - 14 : rect.Left + 14, y - size * .68, limit,
                    changed ?? GraphBrush("TextDefaultBrush"), size, changed != null, output);
            }
        }
    }

    private void Label(DrawingContext dc, string text, double x, double y, double width, IBrush brush,
        double size, bool bold = false, bool right = false)
    {
        if (text.Length == 0) return;
        if (text.Length > 160) text = text[..160] + "…";
        var key = (text, brush, size, width, bold);
        if (!labels.TryGetValue(key, out var label))
        {
            if (labels.Count > 8192) labels.Clear();
            label = new FormattedText(text.ReplaceLineEndings(" "), CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                bold ? Bold : Regular, size, brush) { MaxTextWidth = width, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
            labels.Add(key, label);
        }
        dc.DrawText(label, new(right ? x - label.Width : x, y));
    }

    private IBrush? DiffColor(ComparisonKind kind) => kind switch
    {
        ComparisonKind.Added => Added, ComparisonKind.Removed => Removed, ComparisonKind.Modified => Modified, _ => null,
    };

    private IBrush PinColor(string category) => category switch
    {
        "exec" => Text, "bool" => Removed, "string" or "text" => GraphBrush("SyntaxStringBrush"), "name" or "class" => Violet,
        "real" or "float" or "double" => Added, "int" or "int64" or "byte" or AssetGraphWires.SoftWire => Aqua,
        "struct" => Modified, _ => Blue,
    };
}
