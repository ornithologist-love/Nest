using OpenMind.MindView;
using OpenMind.Formats.XMind;

namespace OpenMind.ViewModels;

public partial class MainWindowViewModel
{
    private IReadOnlySet<MindMapNode> _selectedNodes = new HashSet<MindMapNode>();

    public IReadOnlySet<MindMapNode> SelectedNodes
    {
        get => _selectedNodes;
        private set
        {
            _selectedBranches = null;
            SetProperty(ref _selectedNodes, value);
        }
    }

    public bool HasSelection => SelectedNodes.Count != 0;
    public bool CanResetPosition => !IsPreview && SelectedNodes.Any(HasRootOffset);
    public string BoundaryCommandText => SelectedBoundary == 0 ? "添加外框" : "移除外框";

    private int SelectedBoundary
    {
        get
        {
            var id = SelectedNode?.Layout.BoundaryId ?? 0;
            return id != 0 && SelectedNodes.All(node => node.Layout.BoundaryId == id) ? id : 0;
        }
    }

    public void SelectNodes(IEnumerable<MindMapNode> nodes)
    {
        _rangeAnchor = null;
        var selection = nodes.ToHashSet();
        if (SelectedNodes.SetEquals(selection)) return;
        SelectedNode = selection.FirstOrDefault();
        if (!SelectedNodes.SetEquals(selection))
        {
            SelectedNodes = selection;
            OnPropertyChanged(nameof(SelectedNodeSummary));
            RefreshSelectedNodeCommands();
        }
    }

    public void SetPalette(MapPalette palette)
    {
        if (IsPreview) return;
        Root.Layout = Root.Layout with { Palette = palette };
        RecordLayout("切换配色");
    }

    public void SetLine(BranchLine line)
    {
        if (IsPreview) return;
        foreach (var node in _observedNodes)
        {
            var style = node.Layout.Style;
            if (style.Visual is not { } visual) continue;
            visual = visual with { LineClass = null, LinePattern = null };
            node.Layout = node.Layout with { Style = style with { Visual = visual } };
        }
        Root.Layout = Root.Layout with { Line = line };
        RecordLayout("切换连线");
    }

    public void SetArrangement(MapArrangement arrangement)
    {
        if (IsPreview) return;
        var changed = Root.Layout.Arrangement != arrangement;
        if (!changed && !_observedNodes.Any(HasRootOffset)) return;
        foreach (var node in _observedNodes)
            if (HasRootOffset(node)) ResetRootOffset(node);
        Root.Layout = Root.Layout with { Arrangement = arrangement };
        RecordLayout(changed ? "切换排列方式" : "恢复自动排列");
    }

    public void StyleSelection(Func<TopicStyle, TopicStyle> update, string label)
    {
        if (IsPreview) return;
        if (!HasSelection) return;
        foreach (var node in SelectedNodes)
        {
            var previous = node.Layout.Style;
            var next = update(previous);
            if (next.Visual is { } visual)
            {
                if (previous.Shape != next.Shape) visual = visual with { Shape = null };
                if (previous.Picture != next.Picture) visual = visual with { ImageWidth = null, ImageHeight = null };
                if (previous.Tone != next.Tone) visual = visual with { Fill = null, Text = null, Border = null, LineColor = null };
                next = next with { Visual = visual };
            }
            if (next == previous) continue;
            node.Layout = node.Layout with { Style = next };
        }
        RecordLayout(label);
    }

    public void StyleMap(Func<TopicVisual, TopicVisual> update, string label)
    {
        if (IsPreview) return;
        var style = Root.Layout.Style;
        Root.Layout = Root.Layout with { Style = style with { Visual = update(style.Visual ?? new TopicVisual()) } };
        RecordLayout(label);
    }

    public bool HasSelectedBoundary => SelectedBoundary != 0;

    public void StyleBoundary(Func<BoundaryVisual, BoundaryVisual> update)
    {
        if (IsPreview) return;
        if (SelectedBoundary is not > 0) return;
        var id = SelectedBoundary;
        var nodes = _observedNodes.Where(n => n.Layout.BoundaryId == id).ToArray();
        var previous = nodes.Select(n => n.Layout.Style.Visual?.Boundary).FirstOrDefault(v => v != null)
            ?? new BoundaryVisual(null, null, null, null);
        var next = update(previous);
        foreach (var node in nodes)
        {
            var style = node.Layout.Style;
            node.Layout = node.Layout with { Style = style with { Visual = (style.Visual ?? new TopicVisual()) with { Boundary = next } } };
        }
        RecordLayout("修改分支外框");
    }

    public void CopyFormatting(bool toChildren)
    {
        if (IsPreview) return;
        if (!HasSingleSelection || SelectedNode is not { } source) return;
        var targets = toChildren ? source.Children.Where(n => !n.Layout.Floating)
            : _observedNodes.FirstOrDefault(n => n.Children.Contains(source))?.Children.Where(n => n != source && !n.Layout.Floating) ?? [];
        var template = source.Layout.Style;
        var look = template.Visual ?? new TopicVisual();
        var changed = false;
        foreach (var node in targets)
        {
            var style = node.Layout.Style;
            var visual = (style.Visual ?? new TopicVisual()) with
            {
                Fill = look.Fill, Text = look.Text, Border = look.Border, BorderWidth = look.BorderWidth,
                BorderPattern = look.BorderPattern, FontFamily = look.FontFamily, FontSize = look.FontSize,
                FontWeight = look.FontWeight, FontStyle = look.FontStyle, Alignment = look.Alignment, Shape = look.Shape,
                LineColor = look.LineColor, LineWidth = look.LineWidth, LineClass = look.LineClass, LinePattern = look.LinePattern
            };
            node.Layout = node.Layout with { Style = style with { Shape = template.Shape, Tone = template.Tone, Visual = visual } };
            changed = true;
        }
        if (changed) RecordLayout(toChildren ? "将格式应用到子主题" : "将格式应用到同级主题");
        else ShowMessage(toChildren ? "没有可应用的子主题" : "没有可应用的同级主题");
    }

    public void ShowMessage(string message) => StatusText = message;

    public void ToggleCollapse(MindMapNode node)
    {
        if (!node.HasBranches) return;
        SelectNodes([node]);
        if (IsPreview) { node.TogglePreviewFold(); return; }
        node.Layout = node.Layout with { Collapsed = !node.IsCollapsed };
        RecordLayout(node.IsCollapsed ? "折叠分支" : "展开分支");
    }

    public void ToggleBoundary()
    {
        if (IsPreview) return;
        if (!HasSelection) return;
        var selected = SelectedBoundary;
        if (selected != 0)
        {
            foreach (var node in _observedNodes)
                if (node.Layout.BoundaryId == selected)
                {
                    var style = node.Layout.Style;
                    node.Layout = node.Layout with { BoundaryId = 0, BoundaryComment = null,
                        Style = style.Visual == null ? style : style with { Visual = style.Visual with { Boundary = null } } };
                }
            RecordLayout("移除外框");
            return;
        }

        var ids = _observedNodes.Select(n => n.Layout.BoundaryId).ToHashSet();
        var id = 1;
        while (ids.Contains(id)) id++;
        foreach (var node in SelectedNodes) node.Layout = node.Layout with { BoundaryId = id, BoundaryComment = null };
        RecordLayout("添加外框");
    }

    public void SetBoundaryComment(int id, string? comment)
    {
        if (IsPreview || id <= 0) return;
        var text = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim();
        var changed = false;
        // Each member carries the group text so partial copies and deleting members preserve it.
        foreach (var node in _observedNodes)
        {
            if (node.Layout.BoundaryId != id || node.Layout.BoundaryComment == text) continue;
            node.Layout = node.Layout with { BoundaryComment = text };
            changed = true;
        }
        if (changed) RecordLayout("修改外框注释");
    }

    public void MoveOnCanvas(MindMapNode node, double deltaX, double deltaY)
    {
        if (IsPreview || !_observedNodes.Contains(node) || !MindMapTreeLayout.CanMoveFreely(node, IsRoot(node))) return;
        if (deltaX == 0 && deltaY == 0) return;
        var layout = node.Layout with { OffsetX = node.Layout.OffsetX + deltaX, OffsetY = node.Layout.OffsetY + deltaY, Anchor = null };
        if (!layout.IsValid || layout == node.Layout) return;
        node.Layout = layout;
        RecordLayout("移动根主题");
    }

    public void ResetPosition()
    {
        if (!CanResetPosition) return;
        foreach (var node in SelectedNodes.Where(HasRootOffset)) ResetRootOffset(node);
        RecordLayout("重置根主题位置");
    }

    private bool HasRootOffset(MindMapNode node) => IsRoot(node) && (node.Layout.OffsetX != 0 || node.Layout.OffsetY != 0);
    private static void ResetRootOffset(MindMapNode node) =>
        node.Layout = node.Layout with { OffsetX = 0, OffsetY = 0, Anchor = null };

    private static void ResetOffset(MindMapNode node) =>
        node.Layout = node.Layout.Automatic();

    private static void ExpandForChild(MindMapNode parent) =>
        parent.Layout = parent.Layout with { Collapsed = false };

    private void RecordLayout(string label)
    {
        RefreshSelectedNodeCommands();
        RecordHistoryStep(label, before: SelectedNodes.Count > 1 ? SelectionIndices(FlattenNodes()) : null);
        StatusText = label;
    }
}
