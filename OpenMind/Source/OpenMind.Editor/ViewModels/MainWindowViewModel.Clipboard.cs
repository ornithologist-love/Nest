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
                StatusText = $"已复制 {branches.Length} 个分支";
                return;
            }
            // 剪贴板写入期间可能换了文档、编辑了主题或重新选中节点。
            if (!ReferenceEquals(selection, SelectedNodes) || !ReferenceEquals(step, History[HistoryIndex]))
            {
                StatusText = "内容或选择已改变，已复制并保留原主题";
                return;
            }
            RemoveSelected("剪切");
        }
        catch (Exception ex)
        {
            StatusText = $"{(cut ? "剪切" : "复制")}失败，{ex.Message}";
        }
        finally
        {
            _usingClipboard = false;
        }
    }

    void IMindMapEditorController.PastePicture(MindMapNode node, PictureAsset picture)
    {
        if (IsPreview || IsDocumentBusy || !_observedNodes.Contains(node) || SelectedNode != node || SelectedNodes.Count != 1) return;
        StyleSelection(style => style.WithPicture(picture), "粘贴图片");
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
                StatusText = "选择已改变，已取消粘贴";
                return;
            }
            if (picture != null)
            {
                if (!HasSelection) SelectNodes([Root]);
                StyleSelection(style => style.WithPicture(picture), "粘贴图片");
            }
            else if (branches.Length > 0)
            {
                InsertBranches(target, branches);
            }
            else StatusText = "剪贴板里没有可粘贴的主题、文字或图片";
        }
        catch (Exception ex)
        {
            StatusText = $"粘贴失败，{ex.Message}";
        }
        finally
        {
            _usingClipboard = false;
        }
    }
}
