using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;

namespace HeronUAssetDiff;

public sealed partial class PendingHomeView
{
    private void ConnectFileDrops()
    {
        foreach (var surface in new Control[] { PendingTree, NewChangelistButton, PendingMode })
        {
            DragDrop.SetAllowDrop(surface, true);
            surface.AddHandler(DragDrop.DragOverEvent, OnFileDragOver);
            surface.AddHandler(DragDrop.DragLeaveEvent, (_, _) => DragHint.IsVisible = false);
            surface.AddHandler(DragDrop.DropEvent, OnFilesDropped);
        }
    }

    private bool TryFileDropTarget(DragEventArgs e, out int? target)
    {
        target = null;
        if (GetEditWorkspaceForCreate() is not { } ws) return false;
        var (row, tool) = HitDragTarget(e.GetPosition(this));
        if (tool == PendingMode) return true;
        if (tool == NewChangelistButton) { target = -1; return true; }
        if (page != Page.Pending || row == null || row.IsMore || row.InShelf) return false;
        var change = currentSnapshot?.Changelists.FirstOrDefault(c => c.Number == row.ChangeNumber);
        if (change == null || !(change.IsDefault || P4ChangelistSource.OwnsChange(ws, change))) return false;
        target = row.ChangeNumber;
        return true;
    }

    private static string FileDropHint(int? target) => target switch
    {
        null => "松开后选择待提交单，核对新增、修改和移单",
        -1 => "新建待提交单 · 松开后核对要加入的工作区文件",
        _ => $"加入 {(target == 0 ? "default" : $"CL {target}")} · 松开后核对新增、修改和移单",
    };

    private void OnFileDragOver(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File)) return;
        e.Handled = true;
        var valid = TryFileDropTarget(e, out var target);
        e.DragEffects = valid ? DragDropEffects.Copy : DragDropEffects.None;
        DragHint.Classes.Set("blocked", !valid);
        DragHint.Text = valid ? FileDropHint(target) : "请拖到自己的待提交单或「新建 CL」按钮。";
        DragHint.IsVisible = true;
    }

    private async void OnFilesDropped(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File)) return;
        // Consume invalid drops as well: they must not open a new comparison in the host.
        e.Handled = true;
        e.DragEffects = DragDropEffects.None;
        DragHint.IsVisible = false;
        if (!TryFileDropTarget(e, out var target) || SelectedWorkspace is not { } ws) return;
        try
        {
            var paths = (e.DataTransfer.TryGetFiles() ?? []).Select(item =>
                item.TryGetLocalPath() ?? throw new IOException("请先将文件保存到当前工作区。")).ToArray();
            if (paths.Length == 0) return;
            e.DragEffects = DragDropEffects.Copy;
            await ReviewFileDropAsync(ws, paths, target);
        }
        catch (Exception error)
        {
            if (!disposed && SelectedWorkspace == ws) SummaryText.Text = error.GetBaseException().Message;
        }
    }

    private async Task ReviewFileDropAsync(P4WorkspaceRecord ws, string[] paths, int? target)
    {
        var previous = SummaryText.Text;
        SummaryText.Text = "正在核对拖入的文件…";
        int? completed = null;
        string[] affected = [];
        var message = await LocalFiles.AcceptDropAsync(ws, paths, target, (number, depots) =>
            (completed, affected) = (number, depots));
        if (disposed || SelectedWorkspace != ws) return;
        if (completed is { } number)
        {
            Peek.Close(animate: false);
            if (page != Page.Pending)
            {
                Submitted.Reset();
                page = Page.Pending;
                UpdateMode();
            }
            await RevealPendingResultAsync(ws, number, affected, shelf: false);
        }
        if (!disposed && SelectedWorkspace == ws) SummaryText.Text = message ?? previous;
    }
}
