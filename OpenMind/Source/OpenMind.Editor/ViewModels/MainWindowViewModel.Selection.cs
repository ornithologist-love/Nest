using OpenMind.MindView;

namespace OpenMind.ViewModels;

public partial class MainWindowViewModel
{
    private MindMapNode? _rangeAnchor;
    private List<Branch>? _selectedBranches;

    internal List<MindMapNode> VisibleTopics()
    {
        var nodes = new List<MindMapNode>();
        void Visit(MindMapNode node)
        {
            nodes.Add(node);
            foreach (var child in node.VisibleChildren) Visit(child);
        }
        Visit(Root);
        return nodes;
    }

    public void SelectAllTopics() => SelectNodes(VisibleTopics());

    public void SelectRange(MindMapNode target)
    {
        var anchor = _rangeAnchor ?? SelectedNode ?? target;
        var visible = VisibleTopics();
        var start = visible.IndexOf(anchor);
        var end = visible.IndexOf(target);
        if (start < 0 || end < 0) return;
        var range = visible.GetRange(Math.Min(start, end), Math.Abs(start - end) + 1);
        if (start < end) range.Reverse();
        SelectNodes(range);
        _rangeAnchor = anchor;
    }

    // Collect the outermost branches in document order. Keep the central topic and skip the subtree of each matched parent.
    private readonly record struct Branch(MindMapNode Parent, MindMapNode Node, int Index);

    private List<Branch> SelectedBranches()
    {
        // Menus and toolbars query multiple commands at once. Traverse the tree only once until the selection or tree structure changes.
        if (_selectedBranches != null) return _selectedBranches;
        var result = new List<Branch>();
        void Visit(MindMapNode parent)
        {
            for (var i = 0; i < parent.Children.Count; i++)
            {
                var child = parent.Children[i];
                if (SelectedNodes.Contains(child)) result.Add(new Branch(parent, child, i));
                else Visit(child);
            }
        }
        if (HasSelection) Visit(Root);
        return _selectedBranches = result;
    }

    private static MindMapNode CloneBranch(MindMapNode node, Dictionary<MindMapNode, MindMapNode>? index = null)
    {
        var copy = new MindMapNode(node.Title)
        {
            Note = node.Note, AccentColor = node.AccentColor, Layout = node.Layout
        };
        index?.Add(node, copy);
        foreach (var child in node.Children) copy.Children.Add(CloneBranch(child, index));
        return copy;
    }

    // Apply batch changes to the detached tree. Rebuild the canvas and outline once and record a single history entry.
    private void EditBranches(string label,
        Func<Dictionary<MindMapNode, MindMapNode>, IEnumerable<MindMapNode>> apply)
    {
        var before = SelectionIndices(FlattenNodes());
        var index = new Dictionary<MindMapNode, MindMapNode>();
        var root = CloneBranch(Root, index);
        var selection = apply(index).ToArray();
        PrepareRootForDisplay(root);
        Roots[0] = root;
        SelectNodes(selection);
        RecordHistoryStep(label, before: before);
        StatusText = label;
    }

    public void DeleteSelected() => RemoveSelected(Tr("edit.delete"));

    private void RemoveSelected(string action)
    {
        if (IsPreview) return;
        var branches = SelectedBranches();
        if (branches.Count == 0) return;
        var first = branches[0];
        EditBranches(Tr("history.branchAction", action, branches.Count), index =>
        {
            for (var i = branches.Count - 1; i >= 0; i--)
                index[branches[i].Parent].Children.RemoveAt(branches[i].Index);
            var parent = index[first.Parent];
            return [first.Index > 0 ? parent.Children[first.Index - 1] : parent];
        });
    }

    // Assign new boundary IDs to copies. The destination determines the top-level offset and branch color index.
    private void PrepareCopies(IEnumerable<MindMapNode> copies, bool keepFloating = true)
    {
        var used = _observedNodes.Select(n => n.Layout.BoundaryId).ToHashSet();
        var ids = new Dictionary<int, int>();
        var next = 1;
        void Remap(MindMapNode node)
        {
            var id = node.Layout.BoundaryId;
            if (id > 0)
            {
                if (!ids.TryGetValue(id, out var replacement))
                {
                    while (used.Contains(next)) next++;
                    ids[id] = replacement = next++;
                }
                node.Layout = node.Layout with { BoundaryId = replacement };
            }
            foreach (var child in node.Children) Remap(child);
        }

        foreach (var node in copies)
        {
            node.Layout = node.Layout.Floating && keepFloating
                ? node.Layout with { OffsetX = node.Layout.OffsetX + 28, OffsetY = node.Layout.OffsetY + 48 }
                : node.Layout.Automatic() with { BranchSlot = 0 };
            Remap(node);
        }
    }

    public void DuplicateSelected()
    {
        if (IsPreview) return;
        var branches = SelectedBranches();
        if (branches.Count == 0) return;
        var copies = branches.Select(b => CloneBranch(b.Node)).ToArray();
        PrepareCopies(copies);
        EditBranches(Tr("history.duplicateCount", copies.Length), index =>
        {
            var positions = new Dictionary<MindMapNode, int>();
            foreach (var branch in branches) positions[branch.Parent] = branch.Index + 1;
            for (var i = 0; i < branches.Count; i++)
            {
                var parent = branches[i].Parent;
                index[parent].Children.Insert(positions[parent]++, copies[i]);
            }
            return copies;
        });
    }

    private void InsertBranches(MindMapNode target, IReadOnlyList<MindMapNode> copies)
    {
        if (IsPreview) return;
        if (copies.Count == 0) return;
        PrepareCopies(copies, IsRoot(target));
        EditBranches(Tr("history.pasteCount", copies.Count), index =>
        {
            var parent = index[target];
            ExpandForChild(parent);
            foreach (var copy in copies) parent.Children.Add(copy);
            return copies;
        });
    }

    // Nodes with the same parent can change levels or order as a group. If they have different parents, do not act on any node individually.
    private List<Branch>? SiblingSelection()
    {
        if (!CanDeleteSelectedNode) return null;
        var branches = SelectedBranches();
        return branches.Count > 0 && branches.All(b => b.Parent == branches[0].Parent) ? branches : null;
    }

    private void MoveSiblings(bool down)
    {
        if (IsPreview) return;
        if (HasSingleSelection)
        {
            if (down) MoveNodeDown(SelectedNode);
            else MoveNodeUp(SelectedNode);
            return;
        }
        if (SiblingSelection() is not { } branches) return;
        var parent = branches[0].Parent;
        if (down ? branches[^1].Index == parent.Children.Count - 1 : branches[0].Index == 0) return;
        EditBranches(down ? Tr("topic.moveDown") : Tr("topic.moveUp"), index =>
        {
            var children = index[parent].Children;
            foreach (var branch in down ? branches.AsEnumerable().Reverse() : branches)
                children.Move(branch.Index, branch.Index + (down ? 1 : -1));
            return branches.Select(b => index[b.Node]);
        });
    }

    private void ChangeLevel(bool promote)
    {
        if (IsPreview) return;
        if (HasSingleSelection)
        {
            if (promote) PromoteNode(SelectedNode);
            else DemoteNode(SelectedNode);
            return;
        }
        if (SiblingSelection() is not { } branches) return;
        var first = branches[0];
        var parent = first.Parent;
        if (promote ? IsRoot(parent) : first.Index == 0) return;
        var destination = promote ? FindParent(parent)! : parent.Children[first.Index - 1];
        var position = promote ? destination.Children.IndexOf(parent) + 1 : destination.Children.Count;
        EditBranches(promote ? Tr("topic.promote") : Tr("topic.demote"), index =>
        {
            var target = index[destination];
            ExpandForChild(target);
            for (var i = branches.Count - 1; i >= 0; i--)
                index[parent].Children.RemoveAt(branches[i].Index);
            foreach (var branch in branches)
            {
                var node = index[branch.Node];
                ResetOffset(node);
                if (IsRoot(destination)) node.Layout = node.Layout with { BranchSlot = 0 };
                target.Children.Insert(position++, node);
            }
            return branches.Select(b => index[b.Node]);
        });
    }

    private IEnumerable<MindMapNode> FoldTargets() => HasSingleSelection
        ? SelectedNodes.Where(n => n.HasBranches)
        : SelectedBranches().Select(b => b.Node).Where(n => n.HasBranches);

    public bool CanToggleCollapse => HasSelection && FoldTargets().Any();
    public string CollapseCommandText => FoldTargets().Any(n => !n.IsCollapsed) ? Tr("topic.collapseBranch") : Tr("topic.expandBranch");

    public void ToggleSelectedBranch()
    {
        if (IsPreview)
        {
            foreach (var node in FoldTargets().ToArray()) node.TogglePreviewFold();
            return;
        }
        if (HasSingleSelection)
        {
            if (CanToggleCollapse) ToggleCollapse(SelectedNode!);
            return;
        }
        var targets = FoldTargets().ToArray();
        if (targets.Length == 0) return;
        var collapse = targets.Any(n => !n.IsCollapsed);
        var branches = SelectedBranches();
        EditBranches(collapse ? Tr("topic.collapseBranch") : Tr("topic.expandBranch"), index =>
        {
            foreach (var target in targets)
                index[target].Layout = target.Layout with { Collapsed = collapse };
            return branches.Select(b => index[b.Node]);
        });
    }
}
