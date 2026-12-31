using OpenMind.MindView;
using OpenMind.Services;

namespace OpenMind.ViewModels;

public partial class MainWindowViewModel
{
    private bool _usingClipboard;

    public Task CopySelectedAsync() => CopyBranchesAsync(cut: false);
    public Task CutSelectedAsync() => CopyBranchesAsync(cut: true);

    private async Task CopyBranchesAsync(bool cut)
    {
        if (_usingClipboard || !HasSelection || (cut && !CanDeleteSelectedNode)) return;
        _usingClipboard = true;
        try
        {
            if (cut) EndTyping();
            var selection = SelectedNodes;
            var step = History[HistoryIndex];
            var branches = SelectedBranches().Select(b => b.Node).ToArray();
            if (branches.Length == 0)
            {
                if (!selection.Contains(Root)) return;
                branches = [Root];
            }
            await TopicClipboard.WriteAsync(_applicationActionService.Clipboard, branches);
            if (!cut)
            {
                StatusText = Tr("status.copiedBranches", branches.Length);
                return;
            }
            // The user may have switched documents, edited a topic, or reselected a node during the clipboard write.
            if (!ReferenceEquals(selection, SelectedNodes) || !ReferenceEquals(step, History[HistoryIndex]))
            {
                StatusText = Tr("status.copiedKeep");
                return;
            }
            RemoveSelected(Tr("edit.cut"));
        }
        catch (Exception ex)
        {
            StatusText = Tr("status.editFailed", (cut ? Tr("edit.cut") : Tr("edit.copy")), ex.Message);
        }
        finally
        {
            _usingClipboard = false;
        }
    }

    void IMindMapEditorController.PastePicture(MindMapNode node, PictureAsset picture)
    {
        if (IsPreview || IsDocumentBusy || !_observedNodes.Contains(node) || SelectedNode != node || SelectedNodes.Count != 1) return;
        StyleSelection(style => style.WithPicture(picture), Tr("history.pasteImage"));
    }

    public async Task PasteTopicsAsync()
    {
        if (_usingClipboard || IsPreview) return;
        _usingClipboard = true;
        try
        {
            var selection = SelectedNodes;
            var target = HasSingleSelection ? SelectedNode! : Root;
            var (branches, picture) = await TopicClipboard.ReadAsync(_applicationActionService.Clipboard);
            if (!ReferenceEquals(selection, SelectedNodes) || !_observedNodes.Contains(target))
            {
                StatusText = Tr("status.pasteCanceled");
                return;
            }
            if (picture != null)
            {
                if (!HasSelection) SelectNodes([Root]);
                StyleSelection(style => style.WithPicture(picture), Tr("history.pasteImage"));
            }
            else if (branches.Length > 0)
            {
                InsertBranches(target, branches);
            }
            else StatusText = Tr("status.clipboardEmpty");
        }
        catch (Exception ex)
        {
            StatusText = Tr("edit.pasteFailed", ex.Message);
        }
        finally
        {
            _usingClipboard = false;
        }
    }
}
