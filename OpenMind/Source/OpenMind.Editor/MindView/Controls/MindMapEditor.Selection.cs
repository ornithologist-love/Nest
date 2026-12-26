using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace OpenMind.MindView.Controls;

public partial class MindMapEditor
{
    private readonly Border _marquee = new()
    {
        IsVisible = false, IsHitTestVisible = false, BorderThickness = new Thickness(1), ZIndex = 6
    };
    private bool _isSelecting;
    internal bool IsMarqueeSelecting => _isSelecting;
    internal event Action? MarqueeFinished;
    internal bool HasActiveGesture => _isSelecting || _dragNode != null || _isPanningCanvas;
    private bool _showBoundaryAction;
    private Point _marqueeOrigin;
    private HashSet<MindMapNode> _priorSelection = [];
    private bool _additive;
    private IPointer? _capturedPointer;
    private readonly SubtreeDragGhost _nodeDragGhost = new();
    private Point _nodeDragGhostOrigin;
    private readonly List<(Control Visual, double Opacity)> _dimmedDragVisuals = [];

    private readonly Border _treeDropIndicator = new() { IsHitTestVisible = false, IsVisible = false, ZIndex = 12, CornerRadius = new CornerRadius(4) };

    private bool BelowDragThreshold(Point delta) =>
        Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y) * _zoomScale < DragStartDistance;

    private void BeginMarquee(PointerPressedEventArgs e)
    {
        _priorSelection = Commands.SelectedNodes.ToHashSet();
        _additive = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        _marqueeOrigin = e.GetPosition(_canvas);
        _isSelecting = true;
        _showBoundaryAction = false;
        _toolbarNode = null;
        _marquee.Background = AccentTint(0.10);
        _marquee.BorderBrush = GetSelectionBrush();
        Focus();
        if (!_additive) Commands.SelectNodes([]);
        UpdateToolbarVisibility();
        UpdateBoundaryAction();
        _capturedPointer = e.Pointer;
        e.Pointer.Capture(_scrollViewer);
        e.Handled = true;
    }

    private void UpdateMarquee(PointerEventArgs e)
    {
        var point = e.GetPosition(_canvas);
        if (!_marquee.IsVisible && BelowDragThreshold(point - _marqueeOrigin)) return;
        var rect = new Rect(_marqueeOrigin, point).Normalize();
        _marquee.IsVisible = true;
        PlaceRectangle(_marquee, rect);
        var selection = _additive ? new HashSet<MindMapNode>(_priorSelection) : [];
        foreach (var node in _nodeFrames.Keys)
            if (rect.Intersects(DisplayBounds(node))) selection.Add(node);
        Commands.SelectNodes(selection);
        e.Handled = true;
    }

    private void EndMarquee(bool cancel)
    {
        _isSelecting = false;
        _showBoundaryAction = !cancel && _marquee.IsVisible && Commands.SelectedNodes.Count > 0;
        _marquee.IsVisible = false;
        if (cancel) Commands.SelectNodes(_priorSelection);
        _priorSelection.Clear();
        ReleasePointer();
        UpdateBoundaryAction();
        MarqueeFinished?.Invoke();
    }

    private void ReleasePointer()
    {
        var pointer = _capturedPointer;
        _capturedPointer = null;
        pointer?.Capture(null);
    }

    private void CancelInteraction()
    {
        if (_isSelecting) EndMarquee(cancel: true);
        if (_dragNode is not null) EndNodeDrag();
    }

    private void BeginNodePointer(MindMapNode node, Border frame, Border note, PointerPressedEventArgs e)
    {
        if (e.Handled) return;
        var props = e.GetCurrentPoint(frame).Properties;
        var selection = Commands.SelectedNodes;
        if (IsRightPointerPressed(props))
        {
            frame.Focus();
            if (!selection.Contains(node)) SelectNode(node);
            _toolbarNode = null;
            UpdateToolbarVisibility();
            MindMapNodeMenu.Create(Commands, node, frame, n => FocusNode(n), n => FocusFrame(n), ShowNoteEditor,
                () => TopicInspectorRequested?.Invoke(Commands.SelectedNodes.Count != 1), n => FocusFrame(n, reveal: false),
                () => ReferenceEditorRequested?.Invoke(node)).ShowAt(frame, true);
            e.Handled = true;
            return;
        }
        if (!IsLeftPointerPressed(props) || TopicLinkPreview.IsLinkPress(e) || FindVisualAncestor<ReferenceAction>(e.Source) != null || FindVisualAncestor<TextBox>(e.Source)?.IsFocused == true) return;

        e.Handled = true;
        _showBoundaryAction = false;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            _toolbarNode = null;
            frame.Focus();
            Commands.SelectRange(node);
            UpdateToolbarVisibility();
            return;
        }
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            var next = selection.ToHashSet();
            if (!next.Add(node)) next.Remove(node);
            _toolbarNode = null;
            Focus();
            Commands.SelectNodes(next);
            UpdateToolbarVisibility();
            return;
        }
        if (e.ClickCount == 2)
        {
            SelectNode(node);
            if (note.IsVisible && new Rect(note.Bounds.Size).Contains(e.GetPosition(note))) ShowNoteEditor(node);
            else FocusNode(node);
            return;
        }

        frame.Focus();
        var alreadySelected = selection.Count == 1 && selection.Contains(node);
        if (Commands.IsPreview)
        {
            SelectNode(node);
            ShowNodeToolbar(node);
            if (alreadySelected) TopicSelectionReaffirmed?.Invoke();
            return;
        }

        SelectNode(node);
        if (alreadySelected) TopicSelectionReaffirmed?.Invoke();
        _toolbarNode = null;
        UpdateToolbarVisibility();
        _dragNode = node;
        _dragStartPointer = e.GetPosition(_canvas);
        _capturedPointer = e.Pointer;
        e.Pointer.Capture(frame);
    }

    private void HandleNodeDragged(object? sender, PointerEventArgs e)
    {
        if (_dragNode is not { } node || _capturedPointer != e.Pointer) return;
        var point = e.GetPosition(_canvas);
        var delta = point - _dragStartPointer;
        if (!_isDraggingNode)
        {
            if (BelowDragThreshold(delta)) return;
            _isDraggingNode = true;
            StartNodeDragGhost(node);
            UpdateBoundaryAction();
        }

        var drop = IsRootNode(node) ? null : FindTreeDrop(node, point);
        UpdateTreeDropIndicator(drop);
        var canMoveFreely = MindMapTreeLayout.CanMoveFreely(node, IsRootNode(node));
        _nodeDragGhost.MoveTo(_nodeDragGhostOrigin + delta + (canMoveFreely ? default : new Vector(11 / _zoomScale, 10 / _zoomScale)));
        _canvas.Cursor = new Cursor(drop != null ? StandardCursorType.Hand : canMoveFreely ? StandardCursorType.SizeAll : StandardCursorType.No);
        e.Handled = true;
    }

    private void StartNodeDragGhost(MindMapNode source)
    {
        RestoreDraggedVisuals();
        var nodes = new HashSet<MindMapNode>();
        var topics = new List<SubtreeDragGhost.Topic>();
        var pending = new Stack<MindMapNode>();
        pending.Push(source);
        while (pending.TryPop(out var node))
        {
            if (!_metrics.TryGetValue(node, out var metrics) || !_nodeFrames.TryGetValue(node, out var frame)) continue;
            nodes.Add(node);
            Dim(frame);
            var bounds = DisplayBounds(node);
            var title = string.IsNullOrWhiteSpace(node.Title) ? metrics.Placeholder : node.Title;
            IImage? picture = node.Layout.Style.Picture is { } data ? TopicPictures.Preview(data, node.Layout.Style.Visual)?.Source : null;
            topics.Add(new(bounds, SubtreeDragGhost.Label(title, bounds, metrics.Foreground, metrics.FontSize, metrics.FontWeight),
                metrics.IsSolid ? metrics.Background : GetCanvasBackgroundBrush(), metrics.Ink.Line, picture));
            foreach (var child in node.VisibleChildren)
                if (!child.Layout.Floating) pending.Push(child);
        }
        if (topics.Count == 0) return;
        _nodeDragGhostOrigin = new Point(topics.Min(t => t.Bounds.Left) - 3, topics.Min(t => t.Bounds.Top) - 3);
        var edges = new List<SubtreeDragGhost.Edge>();
        foreach (var connector in _connectors)
        {
            if (!nodes.Contains(connector.Child)) continue;
            Dim(connector.Path);
            if (nodes.Contains(connector.Parent) && connector.Path.Data is { } path && connector.Path.Stroke is { } brush)
                edges.Add(new(path, new Pen(brush, connector.Path.StrokeThickness)));
        }
        _nodeDragGhost.Begin(topics, edges, _nodeDragGhostOrigin);

        void Dim(Control visual)
        {
            _dimmedDragVisuals.Add((visual, visual.Opacity));
            visual.Opacity *= 0.30;
        }
    }

    private void RestoreDraggedVisuals()
    {
        foreach (var (visual, opacity) in _dimmedDragVisuals) visual.Opacity = opacity;
        _dimmedDragVisuals.Clear();
    }

    private void HandleNodeDragCompleted(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragNode is not { } node || _capturedPointer != e.Pointer) return;
        var movement = e.GetPosition(_canvas) - _dragStartPointer;
        var moved = _isDraggingNode || !BelowDragThreshold(movement);
        var drop = moved && !IsRootNode(node) ? FindTreeDrop(node, e.GetPosition(_canvas)) : null;
        EndNodeDrag();
        if (!moved) ShowNodeToolbar(node);
        else if (drop is { } hit) Commands.MoveNode(node, hit.Target, hit.Placement);
        else if (MindMapTreeLayout.CanMoveFreely(node, IsRootNode(node))) Commands.MoveOnCanvas(node, movement.X, movement.Y);
        e.Handled = true;
    }

    private void EndNodeDrag()
    {
        _dragNode = null;
        _isDraggingNode = false;
        UpdateTreeDropIndicator(null);
        _canvas.Cursor = Cursor.Default;
        _nodeDragGhost.Clear();
        RestoreDraggedVisuals();
        ReleasePointer();
        ApplySelectionState();
    }

    private TreeDropTarget? FindTreeDrop(MindMapNode source, Point point)
    {
        if (Commands.IsPreview || !ViewportBounds.Contains(point)) return null;
        foreach (var target in _nodeFrames.Keys)
        {
            var bounds = DisplayBounds(target);
            if (!bounds.Contains(point) || !Commands.CanMoveNode(source, target)) continue;
            return TreeDropTarget.At(target, bounds, point, vertical: target.Direction is BranchDirection.Left or BranchDirection.Right,
                childOnly: IsRootNode(target) || target.Layout.Floating);
        }
        return null;
    }

    private void UpdateTreeDropIndicator(TreeDropTarget? hit)
    {
        _treeDropIndicator.IsVisible = hit != null;
        if (hit is not { } target) return;
        _treeDropIndicator.BorderBrush = GetSelectionBrush();
        _treeDropIndicator.BorderThickness = new Thickness(2 / _zoomScale);
        _treeDropIndicator.Background = AccentTint(0.14);
        PlaceRectangle(_treeDropIndicator, target.Indicator(4 / _zoomScale));
    }
}
