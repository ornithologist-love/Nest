namespace HeronUAssetDiff;

public sealed partial class P4ChangelistSource
{
    // P4VC can check every file in a CL even when given individual path
    // arguments. Give it a changelist whose entire membership was reviewed.
    internal static async Task<PendingChangelistItem> PrepareSubmitAsync(P4WorkspaceRecord ws,
        P4PendingService pending, IReadOnlyList<P4LocalFile> files, PendingChangelistItem? whole,
        string description, bool saveOnly, CancellationToken token)
    {
        if (files.Count == 0 || files.Any(f => f.IsFolder || !f.Open || !IsDepotPath(f.Depot)))
            throw new ArgumentException("请选择已打开的具体文件。");
        if (!saveOnly && files.FirstOrDefault(f => f.SubmitIssue.Length > 0) is { } blocked)
            throw new IOException($"{blocked.Depot} · {blocked.SubmitIssue}。可先仅保存，或取消勾选后再打开提交页。");
        ValidateMovePairs(files);
        await CheckOpenedAsync(ws, files, token, checkDisk: true).ConfigureAwait(false);
        var paths = files.Select(f => f.Depot).ToHashSet(StringComparer.Ordinal);
        if (paths.Count != files.Count) throw new IOException("已选文件存在重复路径。");
        description = description.Trim();
        var create = whole == null || whole.IsDefault && (description.Length > 0 || saveOnly);
        if (whole != null && (files.Any(f => f.Change != whole.Number) ||
            !paths.SetEquals(whole.Files.Select(f => f.DepotPath))))
            throw new IOException("所选文件并非该 CL 的全部内容，请重新选择。");
        if (create)
        {
            if (description.Length == 0) throw new ArgumentException("请先填写新待提交单的说明。");
            var created = await P4ChangelistCommands.CreateAsync(ws, description, token).ConfigureAwait(false);
            if (!created.Success) throw new IOException(created.Message);
            var moved = await P4ChangelistCommands.MoveFilesAsync(ws, created.ChangeNumber, paths.ToArray(), token)
                .ConfigureAwait(false);
            if (!moved.Success) throw new IOException($"已新建 CL {created.ChangeNumber}，请核对文件移动结果。{moved.Message}");
            return await CheckedChangeAsync(created.ChangeNumber).ConfigureAwait(false);
        }

        var current = await CheckedChangeAsync(whole!.Number).ConfigureAwait(false);
        if (current.IsDefault || description == current.Description.Trim()) return current;
        if (current.Description.Trim() != whole.Description.Trim())
            throw new IOException("CL 描述已在其他窗口中修改，请刷新后重试。");
        if (description.Length == 0) throw new ArgumentException("请填写待提交单的说明。");
        var edited = await P4ChangelistCommands.UpdateDescriptionAsync(ws, current.Number, description, token)
            .ConfigureAwait(false);
        if (!edited.Success) throw new IOException(edited.Message);
        return await CheckedChangeAsync(current.Number).ConfigureAwait(false);

        async Task<PendingChangelistItem> CheckedChangeAsync(int number)
        {
            var snapshot = await pending.LoadPendingAsync(ws, token).ConfigureAwait(false);
            var change = snapshot.Changelists.SingleOrDefault(c => c.Number == number);
            if (change == null || !paths.SetEquals(change.Files.Select(f => f.DepotPath)))
                throw new IOException($"{ChangeSpec(number)} 的文件和勾选范围不一致，已停止打开提交页。请刷新核对。");
            return change;
        }
    }
}
