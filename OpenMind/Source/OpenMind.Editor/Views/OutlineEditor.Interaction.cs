using Avalonia;
using global::Avalonia.Controls;
using global::Avalonia.Input;
using global::Avalonia.Media;
using global::Avalonia.Threading;
using global::Avalonia.VisualTree;
using OpenMind.MindView;
using OpenMind.MindView.Controls;
using OutlineTextBox = global::Avalonia.Controls.TextBox;

namespace OpenMind.Views;

public partial class OutlineEditor
{
    internal Action<bool>? RequestTopicInspector { get; set; }
    private MindMapNode? _dragRow;
    private IPointer? _rowPointer;
    private Point _rowDragStart;
    private bool _rowDragging;
    private TreeDropTarget? _rowDrop;
    private readonly Canvas _outlineDragLayer = new() { IsHitTestVisible = false };
    private readonly SubtreeDragGhost _outlineDragGhost = new();

    private void HandleTitleKeyDown(MindMapNode node, OutlineTextBox? editor, KeyEventArgs e)
    {
        var viewModel = ViewModel;
        if (viewModel is null)
        {
            return;
        }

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
                FocusNode(viewModel.HandleMapEnter(node));
                e.Handled = true;
                return;

            case MindMapKeyboardAction.Promote:
                if (viewModel.PromoteNode(node))
                {
                    if (editor == null) FocusRow(node);
                    else FocusNode(node);
                }
                e.Handled = true;
                return;

            case MindMapKeyboardAction.AddChildFromTab:
                FocusNode(viewModel.HandleMapTab(node));
                e.Handled = true;
                return;

            case MindMapKeyboardAction.MoveUp:
                if (viewModel.MoveNodeUp(node))
                {
                    if (editor == null) FocusRow(node);
                    else FocusNode(node);
                }
                e.Handled = true;
                return;

            case MindMapKeyboardAction.MoveDown:
                if (viewModel.MoveNodeDown(node))
                {
                    if (editor == null) FocusRow(node);
                    else FocusNode(node);
                }
                e.Handled = true;
                return;

            case MindMapKeyboardAction.DeleteEmptyTitle:
                if (!viewModel.IsRoot(node) && node.Children.Count == 0 && node.Note.Length == 0
                    && node.Layout.Style is { Picture: null, Emoji: null, Badge: null })
                {
                    FocusNode(viewModel.DeleteNode(node));
                    e.Handled = true;
                }
                return;
        }
    }

    private void HandleRowPointerPressed(MindMapNode node, Control anchor, PointerPressedEventArgs e)
    {
        if (ViewModel is not { } controller || e.Handled) return;
        var point = e.GetCurrentPoint(anchor);
        if (IsRightPointerPressed(point.Properties))
        {
            anchor.Focus();
            if (!controller.SelectedNodes.Contains(node)) SelectNode(node);
            ShowNodeMenu(node, anchor);
            e.Handled = true;
            return;
        }
        if (!IsLeftPointerPressed(point.Properties) || TopicLinkPreview.IsLinkPress(e) || FindVisualAncestor<OutlineTextBox>(e.Source)?.IsFocused == true)
            return;

        e.Handled = true;
        anchor.Focus();
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            controller.SelectRange(node);
            return;
        }
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            var next = controller.SelectedNodes.ToHashSet();
            if (!next.Add(node)) next.Remove(node);
            controller.SelectNodes(next);
            return;
        }
        SelectNode(node);
        var handle = _branchHandles[node];
        var onArrow = node.Children.Count != 0 && new Rect(handle.Bounds.Size).Contains(e.GetPosition(handle));
        if (onArrow)
        {
            ToggleRow(node);
            return;
        }
        if (e.ClickCount == 2 && !controller.IsPreview)
        {
            var note = _noteFrames[node];
            if (note.IsVisible && new Rect(note.Bounds.Size).Contains(e.GetPosition(note))) ShowNoteEditor(node);
            else FocusNode(node);
            return;
        }
        if (controller.IsPreview || controller.IsRoot(node)) return;
        _dragRow = node;
        _rowPointer = e.Pointer;
        _rowDragStart = e.GetPosition(this);
        e.Pointer.Capture(anchor);
    }

    private void HandleRowPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragRow is not { } source || _rowPointer != e.Pointer) return;
        var point = e.GetPosition(this);
        var delta = point - _rowDragStart;
        if (!_rowDragging && delta.X * delta.X + delta.Y * delta.Y < 36) return;
        if (!_rowDragging)
        {
            _rowDragging = true;
            StartOutlineDragGhost(source);
        }
        _outlineDragGhost.MoveTo(point + new Vector(13, 12));
        UpdateRowDrop(FindRowDrop(source, point));
        Cursor = new Cursor(_rowDrop != null ? StandardCursorType.Hand : StandardCursorType.No);
        e.Handled = true;
    }

    private void StartOutlineDragGhost(MindMapNode source)
    {
        const int maxRows = 7;
        var topics = new List<SubtreeDragGhost.Topic>();
        var edges = new List<SubtreeDragGhost.Edge>();
        var pending = new Stack<(MindMapNode Node, int Depth, Rect? Parent)>();
        pending.Push((source, 0, null));
        var width = Math.Clamp(Bounds.Width - 56, 92, 240);
        var accent = Token("AccentBrush");
        var stroke = new Pen(accent, 1.25);
        var fill = Token("BgSurfaceBrush");
        var text = GetPrimaryTextBrush();
        while (topics.Count < maxRows && pending.TryPop(out var item))
        {
            var indent = Math.Min(item.Depth, 4) * 10;
            var bounds = new Rect(indent + 2, topics.Count * 25 + 2, width - indent, 22);
            if (item.Parent is { } parent)
            {
                var line = BranchGeometry.Create(new Point(parent.Left + 5, parent.Bottom), new Point(bounds.Left, bounds.Center.Y), BranchLine.Elbow, true);
                edges.Add(new(line, stroke));
            }
            var label = string.IsNullOrWhiteSpace(item.Node.Title) ? Tr("defaults.topic") : item.Node.Title;
            topics.Add(new(bounds, SubtreeDragGhost.Label(label, bounds, text, 12, item.Depth == 0 ? FontWeight.SemiBold : FontWeight.Normal), fill, accent));
            foreach (var child in item.Node.VisibleChildren.Reverse()) pending.Push((child, item.Depth + 1, bounds));
        }
        if (pending.Count > 0)
        {
            var bounds = new Rect(12, topics.Count * 25 + 2, width - 10, 22);
            topics.Add(new(bounds, SubtreeDragGhost.Label(Tr("topic.moreChildren"), bounds, text, 12, FontWeight.Normal), fill, accent));
        }
        _outlineDragGhost.Begin(topics, edges, default);
    }

    private void HandleRowPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragRow is not { } source || _rowPointer != e.Pointer) return;
        var target = _rowDragging ? FindRowDrop(source, e.GetPosition(this)) : null;
        EndRowDrag();
        if (target is { } hit && ViewModel?.MoveNode(source, hit.Target, hit.Placement) == true) FocusRow(source);
        e.Handled = true;
    }

    private TreeDropTarget? FindRowDrop(MindMapNode source, Point point)
    {
        if (ViewModel is not { IsPreview: false } vm || !new Rect(Bounds.Size).Contains(point)) return null;
        if (this.TranslatePoint(point, _scrollViewer) is not { } viewPoint
            || !new Rect(_scrollViewer.Bounds.Size).Contains(viewPoint)) return null;
        foreach (var (target, frame) in _rowFrames)
        {
            if (frame.TranslatePoint(default, this) is not { } origin) continue;
            var bounds = new Rect(origin, frame.Bounds.Size);
            if (!bounds.Contains(point)) continue;
            if (!vm.CanMoveNode(source, target)) return null;
            return TreeDropTarget.At(target, bounds, point, vertical: true, childOnly: vm.IsRoot(target) || target.Layout.Floating);
        }
        return null;
    }

    private void UpdateRowDrop(TreeDropTarget? drop)
    {
        var previous = _rowDrop;
        _rowDrop = drop;
        if (previous is { } old && _rowFrames.TryGetValue(old.Target, out var oldFrame))
        {
            oldFrame.BorderBrush = Brushes.Transparent;
            oldFrame.BorderThickness = new Thickness(RowFrameBorderThickness);
            oldFrame.Background = SelectedNodes?.Contains(old.Target) == true ? Token("NavSelectedBgBrush") : Brushes.Transparent;
        }
        if (drop is not { } hit || !_rowFrames.TryGetValue(hit.Target, out var frame)) return;
        frame.BorderBrush = Token("AccentBrush");
        frame.BorderThickness = hit.Placement switch
        {
            MindMapDropPlacement.Before => new Thickness(0, 2, 0, 0),
            MindMapDropPlacement.After => new Thickness(0, 0, 0, 2),
            _ => new Thickness(1)
        };
        if (hit.Placement == MindMapDropPlacement.Child) frame.Background = Token("NavSelectedBgBrush");
    }

    private void EndRowDrag()
    {
        var pointer = _rowPointer;
        _dragRow = null;
        _rowPointer = null;
        _rowDragging = false;
        _outlineDragGhost.Clear();
        UpdateRowDrop(null);
        Cursor = global::Avalonia.Input.Cursor.Default;
        pointer?.Capture(null);
    }

    private void ToggleRow(MindMapNode node)
    {
        ViewModel?.ToggleCollapse(node);
        FocusRow(node);
    }

    internal void FocusRow(MindMapNode node)
    {
        if (_isRebuildQueued) Rebuild();
        if (_rowFrames.TryGetValue(node, out var row))
        {
            row.Focus();
            row.BringIntoView();
        }
    }

    private void HandleRowKeyDown(MindMapNode node, KeyEventArgs e)
    {
        if (e.Handled || ViewModel is not { } controller) return;
        if (e.Key == Key.Escape)
        {
            if (_dragRow != null) EndRowDrag();
            FocusRow(node);
            e.Handled = true;
            return;
        }
        if (HasVisualAncestor<OutlineTextBox>(e.Source)) return;
        if (controller.SelectedNodes.Count != 1) return;
        node = controller.SelectedNodes.First();
        if (e.KeyModifiers == KeyModifiers.None)
        {
            if (e.Key == Key.F2)
            {
                FocusNode(node);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Right && node.IsCollapsed
                || e.Key == Key.Left && node.VisibleChildren.Count > 0)
            {
                ToggleRow(node);
                e.Handled = true;
                return;
            }
            var target = e.Key switch
            {
                Key.Up => FindAdjacentOutlineNode(node, -1),
                Key.Down => FindAdjacentOutlineNode(node, 1),
                Key.Left => FindOutlineParent(node),
                Key.Right => node.VisibleChildren.FirstOrDefault(),
                _ => null
            };
            if (target is not null)
            {
                SelectNode(target);
                FocusRow(target);
                e.Handled = true;
                return;
            }
        }

        if (e.Key is Key.Enter or Key.Tab or Key.Up or Key.Down)
            HandleTitleKeyDown(node, null, e);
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

    private void ShowNodeMenu(MindMapNode node, Control? anchor)
    {
        anchor ??= _rowFrames.GetValueOrDefault(node);
        if (anchor is not null && ViewModel is { } controller)
        {
            MindMapNodeMenu.Create(controller, node, anchor, FocusNode, FocusRow, ShowNoteEditor,
                RequestTopicInspector is { } inspect ? () => inspect(controller.SelectedNodes.Count != 1) : null).ShowAt(anchor, true);
        }
    }

    internal void ShowNoteEditor(MindMapNode node)
    {
        if (ViewModel?.IsPreview == true) return;
        // Notes and titles share the same MindMapNode; visibility depends on edit state and content.
        _editingNoteNodes.Add(node);
        SelectNode(node);
        UpdateNoteVisibility(node);
        Dispatcher.UIThread.Post(() =>
        {
            if (_noteEditors.TryGetValue(node, out var editor))
            {
                editor.Focus();
                editor.CaretIndex = editor.Text?.Length ?? 0;
            }
        });
    }

    private void CollapseEmptyNoteEditor(MindMapNode node)
    {
        if (!string.IsNullOrWhiteSpace(node.Note))
        {
            return;
        }

        _editingNoteNodes.Remove(node);
        UpdateNoteVisibility(node);
    }

    private void CollapseEmptyNoteEditorsExcept(MindMapNode? nodeToKeep)
    {
        foreach (var node in _editingNoteNodes.ToList())
        {
            if (!ReferenceEquals(node, nodeToKeep) && string.IsNullOrWhiteSpace(node.Note))
            {
                _editingNoteNodes.Remove(node);
                UpdateNoteVisibility(node);
            }
        }
    }

    private void UpdateNoteVisibility(MindMapNode node)
    {
        if (!_noteFrames.TryGetValue(node, out var frame))
        {
            return;
        }

        frame.IsVisible = _editingNoteNodes.Contains(node) || !string.IsNullOrWhiteSpace(node.Note);
    }

    private void SelectNode(MindMapNode node)
    {
        if (ViewModel is { } controller) controller.SelectNodes([node]);
        else SetCurrentValue(SelectedNodeProperty, node);
        ApplySelectionState();
    }

    internal void FocusNode(MindMapNode? node)
    {
        if (ViewModel?.IsPreview == true)
        {
            if (node != null) { SelectNode(node); FocusRow(node); }
            return;
        }
        if (node is null)
        {
            return;
        }

        _pendingFocusNode = node;
        SetCurrentValue(SelectedNodeProperty, node);
        if (_isRebuildQueued) Rebuild();
        else TryFocusPendingNode();
    }

    private void ApplySelectionState()
    {
        foreach (var (node, frame) in _rowFrames)
        {
            var selected = SelectedNodes?.Contains(node) ?? ReferenceEquals(node, SelectedNode);
            frame.Background = selected ? Token("NavSelectedBgBrush") : Brushes.Transparent;

            if (_noteFrames.TryGetValue(node, out var noteFrame))
            {
                UpdateNoteVisibility(node);
                noteFrame.Background = Brushes.Transparent;
                noteFrame.BorderBrush = Brushes.Transparent;
            }
        }


    }

    private static bool HasVisualAncestor<T>(object? source)
        where T : Visual
    {
        return FindVisualAncestor<T>(source) is not null;
    }

    private static T? FindVisualAncestor<T>(object? source)
        where T : Visual
    {
        if (source is T sourceMatch)
        {
            return sourceMatch;
        }

        if (source is not Visual visual)
        {
            return null;
        }

        for (var current = visual; current is not null; current = current.GetVisualParent())
        {
            if (current is T ancestorMatch)
            {
                return ancestorMatch;
            }
        }

        return null;
    }

    private void HandleNoteKeyDown(MindMapNode node, OutlineTextBox? editor, KeyEventArgs e)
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
        UpdateNoteVisibility(node);
        FocusNode(node);
        e.Handled = true;
    }

    private bool TryHandleTitleNavigation(MindMapNode node, OutlineTextBox? editor, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None)
        {
            return false;
        }

        var target = e.Key switch
        {
            Key.Up => FindAdjacentOutlineNode(node, -1),
            Key.Down => FindAdjacentOutlineNode(node, 1),
            Key.Left when IsCaretAtStart(editor) => FindOutlineParent(node),
            Key.Right when IsCaretAtEnd(editor) => node.VisibleChildren.FirstOrDefault(),
            _ => null
        };

        if (target is null)
        {
            return false;
        }

        FocusNode(target);
        e.Handled = true;
        return true;
    }

    private MindMapNode? FindAdjacentOutlineNode(MindMapNode node, int offset)
    {
        var nodes = GetOutlineNodes();
        var index = nodes.IndexOf(node);
        var targetIndex = index + offset;
        return index >= 0 && targetIndex >= 0 && targetIndex < nodes.Count
            ? nodes[targetIndex]
            : null;
    }

    private List<MindMapNode> GetOutlineNodes()
    {
        var nodes = new List<MindMapNode>();
        if (Roots is null)
        {
            return nodes;
        }

        foreach (var root in Roots)
        {
            CollectOutlineNodes(root, nodes);
        }

        return nodes;
    }

    private static void CollectOutlineNodes(MindMapNode node, ICollection<MindMapNode> nodes)
    {
        nodes.Add(node);
        foreach (var child in node.VisibleChildren)
        {
            CollectOutlineNodes(child, nodes);
        }
    }

    private MindMapNode? FindOutlineParent(MindMapNode node)
    {
        if (Roots is null)
        {
            return null;
        }

        foreach (var root in Roots)
        {
            var parent = FindOutlineParent(root, node);
            if (parent is not null)
            {
                return parent;
            }
        }

        return null;
    }

    private static MindMapNode? FindOutlineParent(MindMapNode parent, MindMapNode node)
    {
        if (parent.Children.Contains(node))
        {
            return parent;
        }

        foreach (var child in parent.Children)
        {
            var match = FindOutlineParent(child, node);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private static bool IsCaretAtStart(OutlineTextBox? editor)
    {
        return editor is null || editor.CaretIndex <= 0;
    }

    private static bool IsCaretAtEnd(OutlineTextBox? editor)
    {
        return editor is null || editor.CaretIndex >= (editor.Text?.Length ?? 0);
    }

}
