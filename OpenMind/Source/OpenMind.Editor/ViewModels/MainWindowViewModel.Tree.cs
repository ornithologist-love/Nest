using OpenMind.MindView;

namespace OpenMind.ViewModels;

public partial class MainWindowViewModel
{
    private void AutoLayout()
    {
        MindMapTreeLayout.Arrange(Roots);
    }

    public void AddSiblingToSelected()
    {
        AddSibling(SelectedNode);
    }

    public void AddChildToSelected()
    {
        AddChild(SelectedNode);
    }

    public void PromoteSelected() => ChangeLevel(promote: true);
    public void DemoteSelected() => ChangeLevel(promote: false);
    public void MoveSelectedUp() => MoveSiblings(down: false);
    public void MoveSelectedDown() => MoveSiblings(down: true);

    public void ToggleEditorMode()
    {
        if (IsMarkdownMode)
        {
            PendingMarkdownEditsRequested?.Invoke();
            IsMarkdownMode = false;
            StatusText = Tr("status.appliedMarkdown");
            return;
        }

        SyncMarkdownFromTree();
        IsMarkdownMode = true;
        StatusText = Tr("status.markdownView");
    }

    public void Undo()
    {
        if (!CanUndo)
        {
            return;
        }

        var step = History[HistoryIndex--];
        RestoreHistoryEntry(History[HistoryIndex], step.Selection, step.Before);
        StatusText = FormatText(Tr("status.undone"), History[HistoryIndex].Label);
    }

    public void Redo()
    {
        if (!CanRedo)
        {
            return;
        }

        HistoryIndex++;
        var step = History[HistoryIndex];
        RestoreHistoryEntry(step, step.Selection, step.After);
        StatusText = FormatText(Tr("status.redone"), History[HistoryIndex].Label);
    }

    public bool IsRoot(MindMapNode? node)
    {
        return Roots.Count > 0 && ReferenceEquals(node, Root);
    }

    public int GetLevel(MindMapNode node)
    {
        return Roots.Count == 0 ? 0 : GetLevel(Root, node, 1);
    }

    public IReadOnlyList<MindMapNode> FlattenNodes()
    {
        var nodes = new List<MindMapNode>();
        foreach (var root in Roots)
        {
            AppendFlattened(root, nodes);
        }

        return nodes;
    }

    public MindMapNode HandleOutlineEnter(MindMapNode node)
    {
        return HandleMapEnter(node);
    }

    public MindMapNode HandleMapEnter(MindMapNode node)
    {
        return IsRoot(node) ? AddChild(node, string.Empty) : AddSibling(node, string.Empty);
    }

    public MindMapNode HandleMapTab(MindMapNode node)
    {
        return AddChild(node);
    }

    public MindMapNode AddFloating(double x, double y)
    {
        if (IsPreview) return Root;
        var node = CreateNode("");
        var style = Root.Children.FirstOrDefault(c => c.Layout.Floating)?.Layout.Style.Visual;
        if (style != null) style = style with { Boundary = null, Markers = null, ImageWidth = null, ImageHeight = null };
        node.Layout = new TopicLayout(Floating: true, OffsetX: x, OffsetY: y,
            Style: new TopicStyle(Shape: TopicShape.Rounded, Visual: style));
        Root.Children.Add(node);
        SelectedNode = node;
        RecordHistoryStep(Tr("history.addFloating"));
        StatusText = Tr("status.addedFloating");
        return node;
    }

    public void AttachBranch(MindMapNode node) => MoveNode(node, Root, MindMapDropPlacement.Child);

    public void DetachBranch(MindMapNode node)
    {
        if (IsPreview) return;
        if (node.Layout.Floating || IsRoot(node) || FindParent(node) is not { } parent) return;
        var x = node.X - Root.X + (node.ArrangedSize.Width - Root.ArrangedSize.Width) / 2;
        var y = node.Y - Root.Y + (node.ArrangedSize.Height - Root.ArrangedSize.Height) / 2;
        parent.Children.Remove(node);
        node.Layout = node.Layout.Automatic() with { Floating = true, OffsetX = x, OffsetY = y, BoundaryId = 0, BoundaryComment = null };
        Root.Children.Add(node);
        SelectedNode = node;
        RecordHistoryStep(Tr("topic.makeFloating"));
    }

    public MindMapNode AddChild(MindMapNode? parent, string title = "")
    {
        if (IsPreview) return parent ?? SelectedNode ?? Root;
        parent ??= SelectedNode ?? Root;

        ExpandForChild(parent);
        var child = CreateNode(title);
        if (parent.Children.FirstOrDefault(c => !c.Layout.Floating)?.Layout.Style is { Visual: { } visual } style)
            child.Layout = new TopicLayout(Style: new TopicStyle(Shape: style.Shape,
                Visual: visual with { ImageWidth = null, ImageHeight = null, Markers = null, Boundary = null, Role = null }));
        parent.Children.Add(child);
        SelectedNode = child;
        RecordHistoryStep(Tr("history.addChild"));
        StatusText = Tr("status.addedChild");
        return child;
    }

    public MindMapNode AddSibling(MindMapNode? node, string title = "")
    {
        if (IsPreview) return node ?? SelectedNode ?? Root;
        node ??= SelectedNode ?? Root;
        if (IsRoot(node))
        {
            return AddChild(node, title);
        }

        if (node.Layout.Floating && title.Length == 0)
            return AddFloating(node.Layout.OffsetX, node.Layout.OffsetY + Math.Max(60, node.ArrangedSize.Height + 24));
        var parent = FindParent(node) ?? Root;
        var sibling = CreateNode(title);
        if (node.Layout.Style.Visual is { } visual)
            sibling.Layout = new TopicLayout(Style: new TopicStyle(Shape: node.Layout.Style.Shape,
                Visual: visual with { ImageWidth = null, ImageHeight = null, Markers = null, Boundary = null, Role = null }));
        var index = parent.Children.IndexOf(node);
        parent.Children.Insert(index + 1, sibling);
        SelectedNode = sibling;
        RecordHistoryStep(Tr("history.addSibling"));
        StatusText = Tr("status.addedSibling");
        return sibling;
    }

    public MindMapNode DeleteNode(MindMapNode? node)
    {
        if (IsPreview) return node ?? SelectedNode ?? Root;
        node ??= SelectedNode ?? Root;
        if (IsRoot(node))
        {
            SelectedNode = Root;
            return Root;
        }

        var parent = FindParent(node);
        if (parent is null) return SelectedNode ?? Root;
        var before = SelectionIndices(FlattenNodes());
        var index = parent.Children.IndexOf(node);
        var focusTarget = index > 0 ? parent.Children[index - 1] : parent;

        parent.Children.Remove(node);
        SelectedNode = focusTarget;
        RecordHistoryStep(Tr("history.delete"), before: before);
        StatusText = Tr("status.deleted");
        return focusTarget;
    }

    public bool DemoteNode(MindMapNode? node)
    {
        if (!CanDemoteNode(node) || node is null)
        {
            return false;
        }

        var parent = FindParent(node)!;
        var index = parent.Children.IndexOf(node);
        var newParent = parent.Children[index - 1];
        parent.Children.RemoveAt(index);
        ExpandForChild(newParent);
        ResetOffset(node);
        newParent.Children.Add(node);
        SelectedNode = node;
        RecordHistoryStep(Tr("history.demote"));
        StatusText = Tr("status.demoted");
        return true;
    }

    public bool CanDemoteNode(MindMapNode? node)
    {
        if (IsPreview) return false;
        if (node is null || IsRoot(node))
        {
            return false;
        }

        var parent = FindParent(node);
        return parent is not null && parent.Children.IndexOf(node) > 0;
    }

    public bool PromoteNode(MindMapNode? node)
    {
        if (!CanPromoteNode(node) || node is null)
        {
            return false;
        }

        var parent = FindParent(node)!;
        var grandParent = FindParent(parent)!;
        parent.Children.Remove(node);
        var parentIndex = grandParent.Children.IndexOf(parent);
        ResetOffset(node);
        grandParent.Children.Insert(parentIndex + 1, node);
        SelectedNode = node;
        RecordHistoryStep(Tr("history.promote"));
        StatusText = Tr("status.promoted");
        return true;
    }

    public bool CanMoveNodeUp(MindMapNode? node)
    {
        if (IsPreview) return false;
        if (node is null || IsRoot(node))
        {
            return false;
        }

        var parent = FindParent(node);
        return parent is not null && parent.Children.IndexOf(node) > 0;
    }

    public bool MoveNodeUp(MindMapNode? node)
    {
        return MoveNodeWithinSiblings(node, -1, Tr("topic.moveUp"), Tr("status.movedUp"));
    }

    public bool CanMoveNodeDown(MindMapNode? node)
    {
        if (IsPreview) return false;
        if (node is null || IsRoot(node))
        {
            return false;
        }

        var parent = FindParent(node);
        if (parent is null)
        {
            return false;
        }

        var index = parent.Children.IndexOf(node);
        return index >= 0 && index < parent.Children.Count - 1;
    }

    public bool MoveNodeDown(MindMapNode? node)
    {
        return MoveNodeWithinSiblings(node, 1, Tr("topic.moveDown"), Tr("status.movedDown"));
    }

    public bool CanPromoteNode(MindMapNode? node)
    {
        if (IsPreview) return false;
        if (node is null || IsRoot(node))
        {
            return false;
        }

        var parent = FindParent(node);
        return parent is not null && !IsRoot(parent) && FindParent(parent) is not null;
    }

    public bool CanMoveNode(MindMapNode? node, MindMapNode? target)
    {
        if (IsPreview) return false;
        return node is not null
            && target is not null
            && _observedNodes.Contains(node) && _observedNodes.Contains(target)
            && !IsRoot(node)
            && !ReferenceEquals(node, target)
            && !IsDescendant(node, target);
    }

    public bool MoveNode(MindMapNode? node, MindMapNode? target, MindMapDropPlacement placement)
    {
        if (!CanMoveNode(node, target) || node is null || target is null)
        {
            return false;
        }

        var oldParent = FindParent(node);
        if (oldParent is null)
        {
            return false;
        }

        if (IsRoot(target) && placement is MindMapDropPlacement.Before or MindMapDropPlacement.After)
        {
            placement = MindMapDropPlacement.Child;
        }

        var newParent = placement == MindMapDropPlacement.Child
            ? target
            : FindParent(target) ?? Root;
        var insertionIndex = placement switch
        {
            MindMapDropPlacement.Before => newParent.Children.IndexOf(target),
            MindMapDropPlacement.After => newParent.Children.IndexOf(target) + 1,
            _ => newParent.Children.Count
        };

        var oldIndex = oldParent.Children.IndexOf(node);
        if (oldIndex < 0)
        {
            return false;
        }

        var sameParent = ReferenceEquals(oldParent, newParent);
        if (sameParent && oldIndex < insertionIndex) insertionIndex--;
        if (sameParent && oldIndex == insertionIndex && !node.Layout.Floating && !newParent.IsCollapsed) return false;
        ExpandForChild(newParent);
        ResetOffset(node);
        if (!sameParent)
        {
            oldParent.Children.RemoveAt(oldIndex);
            newParent.Children.Insert(insertionIndex, node);
        }
        else if (oldIndex != insertionIndex) oldParent.Children.Move(oldIndex, insertionIndex);
        SelectedNode = node;
        RecordHistoryStep(Tr("history.moved"));
        StatusText = Tr("history.moved");
        return true;
    }

    private bool MoveNodeWithinSiblings(MindMapNode? node, int offset, string historyLabel, string statusText)
    {
        if (IsPreview) return false;
        if (node is null || IsRoot(node))
        {
            return false;
        }

        var parent = FindParent(node);
        if (parent is null)
        {
            return false;
        }

        var oldIndex = parent.Children.IndexOf(node);
        var newIndex = oldIndex + offset;
        if (oldIndex < 0 || newIndex < 0 || newIndex >= parent.Children.Count)
        {
            return false;
        }

        parent.Children.Move(oldIndex, newIndex);
        SelectedNode = node;
        RecordHistoryStep(historyLabel);
        StatusText = statusText;
        return true;
    }
}
