using System.Collections.Immutable;
using OpenMind.MindView;

namespace OpenMind.ViewModels;

public partial class MainWindowViewModel
{
    private bool _pastingReference;

    bool IMindMapEditorController.TryPasteTopicReference(MindMapNode node, string text)
    {
        if (IsPreview || !_observedNodes.Contains(node) || !string.IsNullOrWhiteSpace(node.Title)
            || !node.References.IsDefaultOrEmpty) return false;
        var path = text.Trim();
        if (path.Length >= 2 && path[0] == '"' && path[^1] == '"') path = path[1..^1];
        if (path.Contains('"') || TopicReference.Create(path) is not { Kind: TopicReferenceKind.MindMap } reference) return false;

        // Record the title and its new reference as a single undoable paste.
        _pastingReference = true;
        try
        {
            node.Layout = node.Layout with { References = [reference] };
            node.Title = Path.GetFileNameWithoutExtension(reference.Target);
        }
        finally { _pastingReference = false; }
        if (IsMarkdownMode) SyncMarkdownFromTree();
        RecordLayout(Tr("history.pasteRef"));
        return true;
    }

    internal void ChangeTopicReference(MindMapNode node, TopicReference? previous, TopicReference? next)
    {
        if (IsPreview || !_observedNodes.Contains(node) || next is { IsValid: false }) return;
        var items = node.Layout.References.IsDefault ? ImmutableArray<TopicReference>.Empty : node.Layout.References;
        var index = previous == null ? -1 : items.IndexOf(previous);
        if (previous != null && (index < 0 || previous == next)) return;
        if (next != null && items.Where((_, i) => i != index).Any(item => item.Kind == next.Kind
            && string.Equals(item.Target, next.Target, next.Kind == TopicReferenceKind.Web ? StringComparison.Ordinal : FilePathComparison)))
        {
            ShowMessage(Tr("refs.already"));
            return;
        }
        if (index < 0 && (next == null || items.Length >= 32))
        {
            ShowMessage(Tr("refs.limit"));
            return;
        }
        var revised = index < 0 ? items.Add(next!) : next == null ? items.RemoveAt(index) : items.SetItem(index, next);
        node.Layout = node.Layout with { References = revised.IsEmpty ? default : revised };
        RecordLayout(next == null ? Tr("history.removeRef") : previous == null ? Tr("refs.add") : Tr("history.editRef"));
    }

    internal Task OpenTopicReferenceFileAsync(string path) => RunFileOperationAsync(() => LoadFilePathAsync(path));
}
