using OpenMind.MindView;
using global::Avalonia;
using global::Avalonia.Animation;
using global::Avalonia.Collections;
using global::Avalonia.Controls;
using global::Avalonia.Controls.Primitives;
using global::Avalonia.Data;
using global::Avalonia.Input;
using global::Avalonia.Interactivity;
using global::Avalonia.Layout;
using global::Avalonia.Media;
using global::Avalonia.Threading;
using global::Avalonia.VisualTree;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace OpenMind.MindView.Controls;

public partial class MindMapEditor
{
    private void HandleTitleKeyDown(MindMapNode node, TextBox? editor, KeyEventArgs e)
    {
        if (editor?.SelectionStart == editor?.SelectionEnd && TryHandleTitleNavigation(node, editor, e))
        {
            return;
        }

        var action = MindMapKeyboardGestureRouter.ResolveTitleAction(
            e.Key,
            e.KeyModifiers,
            string.IsNullOrEmpty(editor?.Text));

        switch (action)
        {
            case MindMapKeyboardAction.AddFromEnter:
                FocusNode(Commands.HandleMapEnter(node));
                e.Handled = true;
                return;

            case MindMapKeyboardAction.AddChildFromTab:
                FocusNode(Commands.HandleMapTab(node));
                e.Handled = true;
                return;

            case MindMapKeyboardAction.Promote:
                if (Commands.PromoteNode(node)) FocusNode(node);
                e.Handled = true;
                return;

            case MindMapKeyboardAction.MoveUp:
                if (Commands.MoveNodeUp(node))
                {
                    FocusNode(node);
                }
                e.Handled = true;
                return;

            case MindMapKeyboardAction.MoveDown:
                if (Commands.MoveNodeDown(node))
                {
                    FocusNode(node);
                }
                e.Handled = true;
                return;

            case MindMapKeyboardAction.DeleteEmptyTitle:
                if (!IsRootNode(node) && node.Children.Count == 0 && node.Note.Length == 0
                    && node.Layout.Style is { Picture: null, Emoji: null, Badge: null })
                {
                    FocusNode(Commands.DeleteNode(node), reveal: false);
                    e.Handled = true;
                }
                return;
        }
    }

    private void HandleNoteKeyDown(MindMapNode node, TextBox? editor, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None) return;
        var action = MindMapKeyboardGestureRouter.ResolveNoteAction(
            e.Key,
            string.IsNullOrEmpty(editor?.Text));
        if (action != MindMapKeyboardAction.DeleteEmptyNote)
        {
            return;
        }

        node.Note = string.Empty;
        _editingNoteNodes.Remove(node);
        UpdateNoteEditorVisibility(node);
        FocusNode(node);
        e.Handled = true;
    }

    private void HandleFrameKeyDown(MindMapNode node, KeyEventArgs e)
    {
        if (e.Handled) return;
        if (e.Key == Key.Escape)
        {
            SelectNode(node);
            FocusFrame(node);
            e.Handled = true;
            return;
        }
        if (HasVisualAncestor<TextBox>(e.Source) || Commands.SelectedNodes.Count != 1) return;
        node = Commands.SelectedNodes.First();
        if (e.Key == Key.F2 && e.KeyModifiers == KeyModifiers.None)
        {
            FocusNode(node);
            e.Handled = true;
            return;
        }
        if (node.IsCollapsed && CanNavigateWithArrowKey(e)
            && (ArrowDirection(e.Key) == ToggleDirection(node)
                || IsRootNode(node) && Design.Arrangement.IsSplit()
                    && ArrowDirection(e.Key).IsVertical() == DirectionOf(node).IsVertical()))
        {
            Commands.ToggleCollapse(node);
            FocusFrame(node);
            e.Handled = true;
            return;
        }

        if (TryHandleFrameNavigation(node, e))
        {
            return;
        }

        var action = MindMapKeyboardGestureRouter.ResolveFrameAction(
            e.Key,
            e.KeyModifiers);
        switch (action)
        {
            case MindMapKeyboardAction.DeleteSelected:
                Commands.DeleteSelected();
                FocusFrame(Commands.SelectedNodes.FirstOrDefault(), reveal: false);
                e.Handled = true;
                return;

            case MindMapKeyboardAction.AddFromEnter:
                FocusNode(Commands.HandleMapEnter(node));
                e.Handled = true;
                return;

            case MindMapKeyboardAction.AddChildFromTab:
                FocusNode(Commands.HandleMapTab(node));
                e.Handled = true;
                return;

            case MindMapKeyboardAction.Promote:
                if (Commands.PromoteNode(node))
                {
                    FocusFrame(node);
                }
                e.Handled = true;
                return;

            case MindMapKeyboardAction.MoveUp:
                if (Commands.MoveNodeUp(node))
                {
                    FocusFrame(node);
                }
                e.Handled = true;
                return;

            case MindMapKeyboardAction.MoveDown:
                if (Commands.MoveNodeDown(node))
                {
                    FocusFrame(node);
                }
                e.Handled = true;
                return;
        }
    }

    private bool TryHandleTitleNavigation(MindMapNode node, TextBox? editor, KeyEventArgs e)
    {
        if (!CanNavigateWithArrowKey(e))
        {
            return false;
        }

        if (e.Key == Key.Left && !IsCaretAtStart(editor))
        {
            return false;
        }

        if (e.Key == Key.Right && !IsCaretAtEnd(editor))
        {
            return false;
        }

        return TryNavigateToDirectionalNode(node, e.Key, focusTitleEditor: true, e);
    }

    private bool TryHandleFrameNavigation(MindMapNode node, KeyEventArgs e)
    {
        return CanNavigateWithArrowKey(e)
            && TryNavigateToDirectionalNode(node, e.Key, focusTitleEditor: false, e);
    }

    private bool TryNavigateToDirectionalNode(
        MindMapNode current,
        Key key,
        bool focusTitleEditor,
        KeyEventArgs e)
    {
        var target = FindStructuralNavigationTarget(current, key);
        if (target is null)
        {
            return false;
        }

        if (focusTitleEditor)
        {
            FocusNode(target);
        }
        else
        {
            FocusFrame(target);
        }

        EnsureNodeVisible(target);
        e.Handled = true;
        return true;
    }

    private static BranchDirection ArrowDirection(Key key) => key switch
    {
        Key.Left => BranchDirection.Left,
        Key.Right => BranchDirection.Right,
        Key.Up => BranchDirection.Up,
        Key.Down => BranchDirection.Down,
        _ => throw new ArgumentOutOfRangeException(nameof(key))
    };

    private MindMapNode? FindStructuralNavigationTarget(MindMapNode current, Key key)
    {
        var arrow = ArrowDirection(key);
        var flow = DirectionOf(current);
        var parent = FindParent(current);
        if (parent != null && arrow == flow.Opposite()) return parent;
        var child = current.VisibleChildren.FirstOrDefault(n => DirectionOf(n) == arrow);
        if (child != null || parent == null || arrow.IsVertical() == flow.IsVertical()) return child;

        // Outline order may interleave both sides of a two-sided map. Select the nearest sibling on the same side in the given screen direction.
        var origin = DisplayBounds(current).Center;
        var unit = arrow.Unit();
        var nearest = double.PositiveInfinity;
        MindMapNode? target = null;
        foreach (var sibling in parent.VisibleChildren)
        {
            if (sibling == current || DirectionOf(sibling) != flow) continue;
            var center = DisplayBounds(sibling).Center;
            var distance = (center.X - origin.X) * unit.X + (center.Y - origin.Y) * unit.Y;
            if (distance <= 0 || distance >= nearest) continue;
            nearest = distance;
            target = sibling;
        }
        return target;
    }

    private void EnsureNodeVisible(MindMapNode node)
    {
        if (_zoomScale <= 0 || _scrollViewer.Viewport.Width <= 0 || _scrollViewer.Viewport.Height <= 0)
        {
            return;
        }

        var size = GetRenderedNodeSize(node);
        var inset = new Thickness(36 / _zoomScale, 56 / _zoomScale, 40 / _zoomScale, 36 / _zoomScale);
        var bounds = new Rect(node.X, node.Y, size.Width, size.Height).Inflate(inset);
        var viewport = ViewportBounds;
        if (bounds.Left >= viewport.Left
            && bounds.Top >= viewport.Top
            && bounds.Right <= viewport.Right
            && bounds.Bottom <= viewport.Bottom)
        {
            return;
        }

        var offsetX = _scrollViewer.Offset.X;
        var offsetY = _scrollViewer.Offset.Y;
        if (bounds.Left < viewport.Left)
        {
            offsetX = bounds.Left * _zoomScale;
        }
        else if (bounds.Right > viewport.Right)
        {
            offsetX = bounds.Right * _zoomScale - _scrollViewer.Viewport.Width;
        }

        if (bounds.Top < viewport.Top)
        {
            offsetY = bounds.Top * _zoomScale;
        }
        else if (bounds.Bottom > viewport.Bottom)
        {
            offsetY = bounds.Bottom * _zoomScale - _scrollViewer.Viewport.Height;
        }

        _scrollViewer.Offset = ClampScrollOffset(new Vector(offsetX, offsetY));
        UpdateViewportBounds();
    }

    private static bool CanNavigateWithArrowKey(KeyEventArgs e)
    {
        return e.KeyModifiers == KeyModifiers.None
            && e.Key is Key.Left or Key.Right or Key.Up or Key.Down;
    }

    private static bool IsCaretAtStart(TextBox? editor)
    {
        return editor is null || editor.CaretIndex <= 0;
    }

    private static bool IsCaretAtEnd(TextBox? editor)
    {
        return editor is null || editor.CaretIndex >= (editor.Text?.Length ?? 0);
    }

    private void HandleCanvasPanStarted(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled || _isPanningCanvas || _dragNode is not null || _isSelecting || !IsCanvasPanSource(e.Source))
            return;
        var props = e.GetCurrentPoint(_scrollViewer).Properties;
        if (IsLeftPointerPressed(props) && !_isSpacePressed)
        {
            if (e.ClickCount == 2 && e.KeyModifiers == KeyModifiers.None && Roots is { Count: > 0 } && !Commands.IsPreview)
            {
                var point = e.GetPosition(_canvas);
                var center = DisplayBounds(Roots[0]).Center;
                e.Handled = true;
                FocusNode(Commands.AddFloating(point.X - center.X, point.Y - center.Y));
                return;
            }
            BeginMarquee(e);
            return;
        }
        if (!IsLeftPointerPressed(props) && !IsMiddlePointerPressed(props) && !IsRightPointerPressed(props))
            return;

        _isPanningCanvas = true;
        _panStartPointer = e.GetPosition(_scrollViewer);
        _panStartOffset = _scrollViewer.Offset;
        _canvas.Cursor = new Cursor(StandardCursorType.SizeAll);
        _scrollViewer.Cursor = new Cursor(StandardCursorType.SizeAll);
        e.Pointer.Capture(_scrollViewer);
        e.Handled = true;
    }

    private void HandleCanvasPanned(object? sender, PointerEventArgs e)
    {
        if (_isSelecting && _capturedPointer == e.Pointer)
        {
            UpdateMarquee(e);
            return;
        }
        if (!_isPanningCanvas)
        {
            return;
        }

        var current = e.GetPosition(_scrollViewer);
        var delta = current - _panStartPointer;
        _scrollViewer.Offset = ClampScrollOffset(new Vector(
            _panStartOffset.X - delta.X,
            _panStartOffset.Y - delta.Y));
        UpdateViewportBounds();
        e.Handled = true;
    }

    private void HandleCanvasPanCompleted(object? sender, PointerReleasedEventArgs e)
    {
        if (_isSelecting && _capturedPointer == e.Pointer)
        {
            UpdateMarquee(e);
            EndMarquee(cancel: false);
            e.Handled = true;
            return;
        }
        if (!_isPanningCanvas)
        {
            return;
        }

        StopCanvasPan();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void StopCanvasPan()
    {
        _isPanningCanvas = false;
        _canvas.Cursor = Cursor.Default;
        _scrollViewer.Cursor = Cursor.Default;
    }

    private void HandleKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        if (e.Key == Key.Escape && (_dragNode != null || _isSelecting))
        {
            CancelInteraction();
            e.Handled = true;
            return;
        }
        if (ReferenceEquals(e.Source, this) && SelectedNode != null && SelectedNodes?.Count == 1)
            HandleFrameKeyDown(SelectedNode, e);
        if (e.Key != Key.Space || HasVisualAncestor<TextBox>(e.Source))
        {
            return;
        }

        _isSpacePressed = true;
    }

    private void HandleKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space)
        {
            _isSpacePressed = false;
        }
    }

    private void HandlePointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!IsCanvasWheelSource(e.Source))
        {
            return;
        }

        if (HasZoomModifier(e.KeyModifiers))
        {
            ZoomAtPointer(e.Delta.Y, e.GetPosition(_scrollViewer));
            e.Handled = true;
            return;
        }

        if (TryPanWithWheel(e))
        {
            e.Handled = true;
        }
    }

    private void HandleTouchPadMagnify(object? sender, PointerDeltaEventArgs e)
    {
        if (ReferenceEquals(_lastHandledTouchPadMagnifyEvent, e))
        {
            return;
        }

        if (!IsCanvasGestureSource(e.Source))
        {
            return;
        }

        var zoomFactor = ToTouchPadZoomFactor(e.Delta);
        if (Math.Abs(zoomFactor - 1) < double.Epsilon)
        {
            return;
        }

        SetZoom(_zoomScale * zoomFactor, e.GetPosition(_scrollViewer));
        _lastHandledTouchPadMagnifyEvent = e;
        e.Handled = true;
    }

    private void HandlePinch(object? sender, PinchEventArgs e)
    {
        if (ReferenceEquals(_lastHandledPinchEvent, e))
        {
            return;
        }

        if (!IsCanvasGestureSource(e.Source))
        {
            return;
        }

        if (!_isPinching)
        {
            _isPinching = true;
            _pinchStartZoom = _zoomScale;
        }

        var zoomFactor = NormalizePinchScale(e.Scale);
        if (Math.Abs(zoomFactor - 1) < double.Epsilon)
        {
            return;
        }

        SetZoom(_pinchStartZoom * zoomFactor, GetPinchAnchor(e));
        _lastHandledPinchEvent = e;
        e.Handled = true;
    }

    private void HandlePinchEnded(object? sender, RoutedEventArgs e)
    {
        _isPinching = false;
        _pinchStartZoom = _zoomScale;
        _lastHandledPinchEvent = null;
        e.Handled = true;
    }

    private static bool HasZoomModifier(KeyModifiers modifiers)
    {
        var commandModifier = OperatingSystem.IsMacOS()
            ? KeyModifiers.Meta
            : KeyModifiers.Control;
        return modifiers.HasFlag(commandModifier);
    }

    public void ZoomOut()
    {
        SetZoom(_zoomScale / ZoomFactor, GetViewportCenter());
    }

    public void ZoomIn()
    {
        SetZoom(_zoomScale * ZoomFactor, GetViewportCenter());
    }

    public void ResetZoom()
    {
        SetZoom(1, GetViewportCenter());
    }

    public void CenterRoot()
    {
        var root = Roots?.FirstOrDefault();
        if (root is null)
        {
            return;
        }

        Dispatcher.UIThread.Post(() => CenterNode(root), DispatcherPriority.Loaded);
    }

    private MindMapViewportState? _documentViewportToRestore;

    internal MindMapViewportState? CaptureDocumentViewport()
    {
        if (_documentViewportToRestore is { } pending) return pending;
        if (_frameMapRequested || ViewportBounds.Width <= 0 || Roots is not { Count: > 0 } || !_nodeFrames.ContainsKey(Roots[0])) return null;
        return new(_zoomScale, ViewportBounds.Center - DisplayBounds(Roots[0]).Center);
    }

    internal void RestoreDocumentViewport(MindMapViewportState? state)
    {
        _documentViewportToRestore = state;
        _frameMapRequested = true;
        SetZoom(state?.Zoom ?? 1, GetViewportCenter());
        Dispatcher.UIThread.Post(TryFrameMap, DispatcherPriority.Loaded);
    }

    internal void DismissDocumentTools()
    {
        _activeToolsFlyout?.Hide();
        _editingNoteNodes.Clear();
    }

    public void FrameMap()
    {
        _documentViewportToRestore = null;
        _frameMapRequested = true;
        Dispatcher.UIThread.Post(TryFrameMap, DispatcherPriority.Loaded);
    }

    public void CenterViewportAt(Point canvasPoint)
    {
        var offset = new Vector(
            canvasPoint.X * _zoomScale - _scrollViewer.Viewport.Width / 2,
            canvasPoint.Y * _zoomScale - _scrollViewer.Viewport.Height / 2);
        _scrollViewer.Offset = ClampScrollOffset(offset);
        UpdateViewportBounds();
    }

    private bool TryPanWithWheel(PointerWheelEventArgs e)
    {
        if (!IsCanvasWheelSource(e.Source))
        {
            return false;
        }

        var panX = e.Delta.X;
        var panY = e.Delta.Y;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && Math.Abs(panX) < double.Epsilon)
        {
            panX = panY;
            panY = 0;
        }

        if (Math.Abs(panX) < double.Epsilon && Math.Abs(panY) < double.Epsilon)
        {
            return false;
        }

        _scrollViewer.Offset = ClampScrollOffset(new Vector(
            _scrollViewer.Offset.X - ToWheelPanDistance(panX),
            _scrollViewer.Offset.Y - ToWheelPanDistance(panY)));
        UpdateViewportBounds();
        return true;
    }

    private double ToWheelPanDistance(double delta)
    {
        if (Math.Abs(delta) <= 3)
        {
            return delta * WheelPanStep;
        }

        return delta;
    }

    private double ToTouchPadZoomFactor(Vector delta)
    {
        var value = Math.Abs(delta.Y) >= Math.Abs(delta.X)
            ? delta.Y
            : delta.X;
        if (Math.Abs(value) < double.Epsilon)
        {
            return 1;
        }

        var steps = Math.Abs(value) <= 0.2
            ? value * TouchPadMagnifySensitivity
            : value;
        steps = Math.Clamp(steps, -TouchPadMagnifyMaxSteps, TouchPadMagnifyMaxSteps);
        return Math.Pow(ZoomFactor, steps);
    }

    private static double NormalizePinchScale(double scale)
    {
        if (double.IsNaN(scale) || double.IsInfinity(scale) || scale <= 0)
        {
            return 1;
        }

        return Math.Clamp(scale, 0.25, 4);
    }

    private Point GetPinchAnchor(PinchEventArgs e)
    {
        if (e.Source is Visual source
            && !ReferenceEquals(source, _scrollViewer)
            && source.TranslatePoint(e.ScaleOrigin, _scrollViewer) is { } point)
        {
            return point;
        }

        return e.ScaleOrigin;
    }

    private void ZoomAtPointer(double wheelDelta, Point viewportAnchor)
    {
        if (Math.Abs(wheelDelta) < double.Epsilon)
        {
            return;
        }

        SetZoom(_zoomScale * Math.Pow(ZoomFactor, wheelDelta), viewportAnchor);
    }

    private Point GetViewportCenter()
    {
        return new Point(_scrollViewer.Viewport.Width / 2, _scrollViewer.Viewport.Height / 2);
    }

    private void SetZoom(double zoom, Point viewportAnchor)
    {
        if (_scrollViewer.Viewport.Width <= 0 || _scrollViewer.Viewport.Height <= 0)
        {
            viewportAnchor = GetViewportCenter();
        }

        var anchor = new Point(
            (_scrollViewer.Offset.X + viewportAnchor.X) / _zoomScale,
            (_scrollViewer.Offset.Y + viewportAnchor.Y) / _zoomScale);

        _zoomScale = Math.Clamp(zoom, MinZoom, MaxZoom);
        _zoomHost.LayoutTransform = CreateZoomTransform(_zoomScale);
        EnsureCanvasSize();
        _zoomHost.InvalidateMeasure();
        UpdateZoomText();
        _scrollViewer.Offset = ClampScrollOffset(new Vector(
            anchor.X * _zoomScale - viewportAnchor.X,
            anchor.Y * _zoomScale - viewportAnchor.Y));
        UpdateViewportBounds();
    }

    private static ScaleTransform CreateZoomTransform(double zoom)
    {
        return new ScaleTransform(zoom, zoom);
    }

    private Vector ClampScrollOffset(Vector offset)
    {
        var maxX = Math.Max(0, _scrollViewer.Extent.Width - _scrollViewer.Viewport.Width);
        var maxY = Math.Max(0, _scrollViewer.Extent.Height - _scrollViewer.Viewport.Height);
        return new Vector(
            Math.Clamp(offset.X, 0, maxX),
            Math.Clamp(offset.Y, 0, maxY));
    }

    internal void CenterNode(MindMapNode node)
    {
        var nodeSize = GetRenderedNodeSize(node);
        var center = new Point(node.X + nodeSize.Width / 2, node.Y + nodeSize.Height / 2);
        CenterViewportAt(center);
    }

    private void TryFrameMap()
    {
        var viewport = _scrollViewer.Viewport;
        if (!_frameMapRequested || _isRebuildingVisuals || _geometryPending
            || _zoomScale <= 0 || viewport.Width <= 0 || viewport.Height <= 0
            || Roots is not { Count: > 0 } || _nodeFrames.Count == 0) return;

        _frameMapRequested = false;
        EnsureCanvasSize();
        var root = Roots[0];
        var bounds = DisplayBounds(root);
        if (_documentViewportToRestore is { } state)
        {
            _documentViewportToRestore = null;
            CenterViewportAt(bounds.Center + state.CenterFromRoot);
            return;
        }
        var area = bounds;
        foreach (var node in _nodeFrames.Keys) area = area.Union(DisplayBounds(node));

        area = IncludeBoundaryFrames(area);

        // Keep the view clear of the floating toolbars at the top and bottom, and leave some space around node borders.
        const double dockInset = 72;
        if ((root.Layout.Style.Visual != null || root.Children.Any(n => n.Layout.Floating)) && viewport.Width > 80 && viewport.Height > 2 * dockInset)
        {
            var scale = Math.Min((viewport.Width - 64) / Math.Max(1, area.Width),
                (viewport.Height - 2 * dockInset) / Math.Max(1, area.Height));
            var zoom = Math.Clamp(scale, Math.Max(MinZoom, 0.35), 1);
            if (Math.Abs(zoom - _zoomScale) > 0.001) SetZoom(zoom, GetViewportCenter());
            CenterViewportAt(area.Center);
            return;
        }

        // Leave room for one-sided maps to grow and center two-sided maps. Keep all topics visible whenever the whole map fits.
        var center = bounds.Center;
        var arrangement = root.Layout.Arrangement;
        if (!arrangement.IsSplit() && root.VisibleChildren.Count > 0)
        {
            var directions = root.VisibleChildren.Select(DirectionOf).Distinct().Take(2).ToArray();
            if (directions.Length == 1)
            {
                var direction = directions[0];
                var length = direction.Depth(viewport);
                var inset = Math.Max(RootViewportInset, length * 0.22);
                var distance = (length / 2 - inset) / _zoomScale - direction.Depth(bounds.Size) / 2;
                center += direction.Unit() * Math.Max(0, distance);
            }
        }

        double Fit(double goal, double min, double max, double pixels)
        {
            var half = (pixels / 2 - 40) / _zoomScale;
            return max - min < 2 * half ? Math.Clamp(goal, max - half, min + half) : goal;
        }
        CenterViewportAt(new Point(
            Fit(center.X, area.Left, area.Right, viewport.Width),
            Fit(center.Y, area.Top, area.Bottom, viewport.Height - 2 * (dockInset - 40))));
    }

    private void HandleScrollViewerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ScrollViewer.ViewportProperty)
        {
            EnsureCanvasSize();
        }

        if (e.Property == ScrollViewer.OffsetProperty
            || e.Property == ScrollViewer.ViewportProperty
            || e.Property == ScrollViewer.ExtentProperty)
        {
            UpdateViewportBounds();
            TryFrameMap();
        }
    }

    private void UpdateViewportBounds()
    {
        if (_zoomScale <= 0 || _scrollViewer.Viewport.Width <= 0 || _scrollViewer.Viewport.Height <= 0)
        {
            ViewportBounds = default;
            return;
        }

        ViewportBounds = new Rect(
            _scrollViewer.Offset.X / _zoomScale,
            _scrollViewer.Offset.Y / _zoomScale,
            _scrollViewer.Viewport.Width / _zoomScale,
            _scrollViewer.Viewport.Height / _zoomScale);
    }

    private bool IsCanvasPanSource(object? source)
    {
        if (source is not Visual visual)
        {
            return false;
        }

        for (var current = visual; current is not null; current = current.GetVisualParent())
        {
            if (current is TextBox or Button or ScrollBar or Thumb or BoundaryHeader)
            {
                return false;
            }

            if (_nodeFrames.Values.Contains(current))
            {
                return false;
            }

            if (ReferenceEquals(current, _nodeToolbar) || ReferenceEquals(current, _formatBar))
            {
                return false;
            }

            if (ReferenceEquals(current, _scrollViewer))
            {
                return true;
            }
        }

        return true;
    }

    private bool IsCanvasWheelSource(object? source)
    {
        if (source is not Visual visual)
        {
            return false;
        }

        for (var current = visual; current is not null; current = current.GetVisualParent())
        {
            if (current is TextBox or Button or ScrollBar or Thumb)
            {
                return false;
            }

            if (ReferenceEquals(current, _nodeToolbar) || ReferenceEquals(current, _formatBar))
            {
                return false;
            }

            if (ReferenceEquals(current, _scrollViewer))
            {
                return true;
            }
        }

        return true;
    }

    private bool IsCanvasGestureSource(object? source)
    {
        return source is not Visual || IsCanvasWheelSource(source);
    }

    private static bool HasVisualAncestor<T>(object? source)
        where T : Visual
    {
        return FindVisualAncestor<T>(source) is not null;
    }

    private static T? FindVisualAncestor<T>(object? source)
        where T : Visual
    {
        if (source is not Visual visual)
        {
            return null;
        }

        for (var current = visual; current is not null; current = current.GetVisualParent())
        {
            if (current is T match)
            {
                return match;
            }
        }

        return null;
    }

    private void UpdateZoomText()
    {
        ZoomText = $"{_zoomScale:P0}";
        UpdateViewportBounds();
    }

    private static bool IsRightPointerPressed(PointerPointProperties properties)
    {
        return properties.IsRightButtonPressed
            || properties.PointerUpdateKind == PointerUpdateKind.RightButtonPressed;
    }

    private static bool IsLeftPointerPressed(PointerPointProperties properties)
    {
        return properties.IsLeftButtonPressed
            || properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed;
    }

    private static bool IsMiddlePointerPressed(PointerPointProperties properties)
    {
        return properties.IsMiddleButtonPressed
            || properties.PointerUpdateKind == PointerUpdateKind.MiddleButtonPressed;
    }
}
