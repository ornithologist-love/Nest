using System.Collections.Specialized;
using System.ComponentModel;
using OpenMind.MindView;

namespace OpenMind.ViewModels;

public partial class MainWindowViewModel
{
    private void MarkDocumentDirty()
    {
        if (_isRestoringHistory)
        {
            return;
        }

        IsDirty = true;
        QueueAutomaticSave(ActiveDocumentTab);
    }

    private void MarkDocumentClean()
    {
        EndTyping();
        IsDirty = false;
    }

    private static void AppendFlattened(MindMapNode node, List<MindMapNode> nodes)
    {
        nodes.Add(node);
        foreach (var child in node.Children)
        {
            AppendFlattened(child, nodes);
        }
    }

    private static int GetLevel(MindMapNode current, MindMapNode target, int level)
    {
        if (ReferenceEquals(current, target))
        {
            return level;
        }

        foreach (var child in current.Children)
        {
            var childLevel = GetLevel(child, target, child.Layout.Floating ? 1 : level + 1);
            if (childLevel > 0)
            {
                return childLevel;
            }
        }

        return 0;
    }

    private void WatchTree()
    {
        Roots.CollectionChanged += HandleChildrenChanged;
        foreach (var root in Roots)
        {
            WatchNode(root);
        }
    }

    private void WatchNode(MindMapNode node)
    {
        if (!_observedNodes.Add(node))
        {
            return;
        }

        node.PropertyChanged += HandleNodePropertyChanged;
        node.Children.CollectionChanged += HandleChildrenChanged;

        foreach (var child in node.Children)
        {
            WatchNode(child);
        }
    }

    private void UnwatchNode(MindMapNode node)
    {
        if (!_observedNodes.Remove(node))
        {
            return;
        }

        node.PropertyChanged -= HandleNodePropertyChanged;
        node.Children.CollectionChanged -= HandleChildrenChanged;

        foreach (var child in node.Children)
        {
            UnwatchNode(child);
        }
    }

    private void HandleNodePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isRestoringHistory || _pastingReference || IsPreview || sender is not MindMapNode node) return;
        if (e.PropertyName is nameof(MindMapNode.Title) or nameof(MindMapNode.Note))
        {
            if (IsMarkdownMode) SyncMarkdownFromTree();
            RecordTextEdit(node, e.PropertyName);
        }
    }

    private void HandleChildrenChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _selectedBranches = null;
        if (e.OldItems is not null)
        {
            foreach (MindMapNode node in e.OldItems)
            {
                UnwatchNode(node);
            }
        }

        if (e.Action != NotifyCollectionChangedAction.Move && e.NewItems is not null
            && Roots.Count > 0 && ReferenceEquals(sender, Root.Children))
            AssignBranchSlots(Root, e.NewItems is [MindMapNode branch] ? branch : null);

        if (e.NewItems is not null)
        {
            foreach (MindMapNode node in e.NewItems)
            {
                WatchNode(node);
            }
        }

        if (IsMarkdownMode) SyncMarkdownFromTree();
        RefreshTreeSummary();
    }

    internal IReadOnlyList<MindMapNode> TopicAncestors(MindMapNode node)
    {
        var result = new List<MindMapNode>();
        if (node.Layout.Floating) return result;
        for (var parent = FindParent(node); parent != null; parent = parent.Layout.Floating ? null : FindParent(parent))
            result.Add(parent);
        result.Reverse();
        return result;
    }

    private MindMapNode? FindParent(MindMapNode node)
    {
        return Roots.Count == 0 ? null : FindParent(Root, node);
    }

    private static MindMapNode? FindParent(MindMapNode candidateParent, MindMapNode node)
    {
        if (candidateParent.Children.Contains(node))
        {
            return candidateParent;
        }

        foreach (var child in candidateParent.Children)
        {
            var parent = FindParent(child, node);
            if (parent is not null)
            {
                return parent;
            }
        }

        return null;
    }

    private static bool IsDescendant(MindMapNode candidateAncestor, MindMapNode candidateDescendant)
    {
        foreach (var child in candidateAncestor.Children)
        {
            if (ReferenceEquals(child, candidateDescendant) || IsDescendant(child, candidateDescendant))
            {
                return true;
            }
        }

        return false;
    }

    private void RefreshTreeSummary()
    {
        OnPropertyChanged(nameof(NodeCount));
        OnPropertyChanged(nameof(OutlineStatus));
        OnPropertyChanged(nameof(SelectedNodeSummary));
        OnPropertyChanged(nameof(IsBlankDocument));
        RefreshMarkdownStats();
        RefreshSelectedNodeCommands();
    }

    private MindMapNode CreateNode(string title, params MindMapNode[] children)
    {
        return new MindMapNode(title, children);
    }

    private MindMapNode CreateBlankRoot()
    {
        return CreateNode(string.Empty);
    }

    private void SyncMarkdownFromTree()
    {
        if (_isSyncingMarkdownFromTree || _isApplyingMarkdown || Roots.Count == 0)
        {
            return;
        }

        try
        {
            _isSyncingMarkdownFromTree = true;
            MarkdownText = MindMapDocumentCodec.ToMarkdown(Root, includeLayout: false);
        }
        finally
        {
            _isSyncingMarkdownFromTree = false;
        }
    }

    // The Markdown editor shows only the body. Preserve layout by position when renaming topics. When adding or deleting lines, match nearby branches with the same name first.
    private static void CarryLayout(MindMapNode before, MindMapNode after)
    {
        after.Layout = before.Layout with { Collapsed = before.IsCollapsed && after.Children.Count > 0 };
        after.AccentColor = before.AccentColor;
        if (before.Children.Count == after.Children.Count)
        {
            for (var i = 0; i < before.Children.Count; i++) CarryLayout(before.Children[i], after.Children[i]);
            return;
        }

        var matching = before.Children.GroupBy(n => n.Title)
            .ToDictionary(group => group.Key, group => new Queue<MindMapNode>(group));
        foreach (var child in after.Children)
            if (matching.TryGetValue(child.Title, out var candidates) && candidates.TryDequeue(out var old))
                CarryLayout(old, child);
    }

    // Parse the body only when the user edits Markdown. Reuse the existing node tree when saving or switching views.
    private void ApplyMarkdownToTree()
    {
        try
        {
            _isApplyingMarkdown = true;
            var root = MindMapDocumentCodec.FromMarkdown(MarkdownText);
            CarryLayout(Root, root);
            PrepareRootForDisplay(root);

            Roots[0] = root;
            SelectedNode = root;
            RefreshTreeSummary();
        }
        finally
        {
            _isApplyingMarkdown = false;
        }

        RecordHistoryStep(Tr("history.editMarkdown"), markdownEdit: true);
    }

    // Track text and tree structure separately. Preserve blank lines, lists, and hash signs in notes during undo to avoid parsing them as nodes.
    internal readonly record struct TopicState(string Title, string Note, string AccentColor, int ChildCount, TopicLayout Layout)
    {
        public static TopicState Capture(MindMapNode node) =>
            new(node.Title, node.Note, node.AccentColor, node.Children.Count, node.Layout);
    }

    internal sealed record HistoryEntry(string Label, TopicState[] Topics, string? Markdown, int Selection,
        int[]? Before, int[]? After);

    private int[] SelectionIndices(IReadOnlyList<MindMapNode> nodes)
    {
        var indices = new List<int>(SelectedNodes.Count);
        for (var i = 0; i < nodes.Count; i++)
            if (SelectedNodes.Contains(nodes[i])) indices.Add(i);
        return indices.ToArray();
    }
    private MindMapNode? _lastEditNode;
    private string? _lastEditField;
    private long _lastEditTime;

    private void EndTyping()
    {
        _lastEditNode = null;
        _lastEditField = null;
    }

    private void RecordTextEdit(MindMapNode node, string field)
    {
        var now = Environment.TickCount64;
        if (_lastEditNode == node && _lastEditField == field && now - _lastEditTime < 900
            && HistoryIndex == History.Count - 1 && !IsMarkdownMode)
        {
            var entry = History[HistoryIndex];
            entry.Topics[entry.Selection] = TopicState.Capture(node);
            MarkDocumentDirty();
        }
        else
        {
            RecordHistoryStep(Tr("topic.edit"), editing: node);
        }
        _lastEditNode = node;
        _lastEditField = field;
        _lastEditTime = now;
    }

    private void RecordHistoryStep(string label, string? snapshot = null, MindMapNode? editing = null, bool markdownEdit = false,
        int[]? before = null, bool initializing = false)
    {
        if (_isRestoringHistory || Roots.Count == 0 || IsPreview && !initializing) return;

        var nodes = FlattenNodes();
        var selected = editing ?? SelectedNode;
        var selection = 0;
        var topics = new TopicState[nodes.Count];
        for (var i = 0; i < nodes.Count; i++)
        {
            if (nodes[i] == selected) selection = i;
            topics[i] = TopicState.Capture(nodes[i]);
        }

        var markdown = IsMarkdownMode ? snapshot ?? MarkdownText : null;
        if (HistoryIndex >= 0 && History[HistoryIndex] is { } current
            && current.Markdown == markdown && topics.AsSpan().SequenceEqual(current.Topics)) return;

        if (HistoryIndex < History.Count - 1)
            History.RemoveRange(HistoryIndex + 1, History.Count - HistoryIndex - 1);

        var entry = new HistoryEntry(label, topics, markdown, selection, before,
            before is null ? null : SelectionIndices(nodes));
        var now = Environment.TickCount64;
        if (markdownEdit && _lastEditField == nameof(MarkdownText) && now - _lastEditTime < 900 && HistoryIndex >= 0)
        {
            History[HistoryIndex] = entry;
        }
        else
        {
            History.Add(entry);
            if (History.Count > MaxHistorySteps) History.RemoveAt(0);
            HistoryIndex = History.Count - 1;
        }

        EndTyping();
        if (markdownEdit)
        {
            _lastEditField = nameof(MarkdownText);
            _lastEditTime = now;
        }
        RefreshHistoryState();
        if (!initializing) MarkDocumentDirty();
    }

    private void RestoreHistoryEntry(HistoryEntry entry, int selection, int[]? selected)
    {
        EndTyping();
        _isRestoringHistory = true;
        _isApplyingMarkdown = true;
        try
        {
            var nodes = FlattenNodes();
            var sameTree = nodes.Count == entry.Topics.Length;
            for (var i = 0; sameTree && i < nodes.Count; i++)
                sameTree = nodes[i].Children.Count == entry.Topics[i].ChildCount;

            if (sameTree)
            {
                // Reuse the current text box and input method context when undoing text-only changes.
                for (var i = 0; i < nodes.Count; i++)
                {
                    var topic = entry.Topics[i];
                    nodes[i].Title = topic.Title;
                    nodes[i].Note = topic.Note;
                    nodes[i].AccentColor = topic.AccentColor;
                    nodes[i].Layout = topic.Layout;
                }
            }
            else
            {
                var index = 0;
                MindMapNode ReadNode()
                {
                    var topic = entry.Topics[index++];
                    var node = new MindMapNode(topic.Title) { Note = topic.Note, AccentColor = topic.AccentColor, Layout = topic.Layout };
                    for (var i = 0; i < topic.ChildCount; i++) node.Children.Add(ReadNode());
                    return node;
                }
                var root = ReadNode();
                PrepareRootForDisplay(root);
                Roots[0] = root;
                nodes = FlattenNodes();
            }
            if (selected != null)
            {
                // The indices before and after a structural change refer to their respective trees. Restore the full selection on undo.
                SelectNodes(selected.Select(i => nodes[i]));
            }
            else
            {
                var restored = nodes[sameTree ? selection : entry.Selection];
                for (var ancestor = FindParent(restored); ancestor is not null; ancestor = FindParent(ancestor))
                    if (ancestor.IsCollapsed) restored = ancestor;
                SelectNodes([restored]);
            }
            if (IsMarkdownMode) MarkdownText = entry.Markdown ?? MindMapDocumentCodec.ToMarkdown(Root, includeLayout: false);
            IsDirty = true;
            QueueAutomaticSave(ActiveDocumentTab);
            RefreshTreeSummary();
        }
        finally
        {
            _isApplyingMarkdown = false;
            _isRestoringHistory = false;
            RefreshHistoryState();
        }
    }

    private void RefreshHistoryState()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        OnPropertyChanged(nameof(HistorySummary));
    }

    private void PrepareRootForDisplay(MindMapNode root)
    {
        AssignBranchSlots(root);
        MindMapTreeLayout.Arrange([root]);
    }

    // Colors stay with branches. Renaming, reordering siblings, and collapsing branches leave existing color indices unchanged.
    private static void AssignBranchSlots(MindMapNode root, MindMapNode? added = null)
    {
        // When a branch becomes a main branch again, its original color index may already be in use. Existing branches keep their colors first.
        var used = new HashSet<int>();
        var pending = new List<MindMapNode>();
        void Reserve(MindMapNode branch)
        {
            var slot = branch.Layout.BranchSlot;
            if (slot <= 0 || !used.Add(slot)) pending.Add(branch);
        }
        foreach (var branch in root.Children)
            if (branch != added) Reserve(branch);
        if (added != null) Reserve(added);

        var next = 1;
        foreach (var branch in pending)
        {
            while (used.Contains(next)) next++;
            branch.Layout = branch.Layout with { BranchSlot = next++ };
        }
    }

    private void RefreshSelectedNodeCommands()
    {
        OnPropertyChanged(nameof(CanToggleCollapse));
        OnPropertyChanged(nameof(CollapseCommandText));
        OnPropertyChanged(nameof(CanResetPosition));
        OnPropertyChanged(nameof(BoundaryCommandText));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasSingleSelection));
        OnPropertyChanged(nameof(CanPromoteSelectedNode));
        OnPropertyChanged(nameof(CanDemoteSelectedNode));
        OnPropertyChanged(nameof(CanMoveSelectedNodeUp));
        OnPropertyChanged(nameof(CanMoveSelectedNodeDown));
        OnPropertyChanged(nameof(CanDeleteSelectedNode));
        OnPropertyChanged(nameof(CanAddSiblingToSelectedNode));
    }

    private sealed record LoadedMindMapDocument(
        MindMapNode Root,
        string MarkdownSnapshot);
}
