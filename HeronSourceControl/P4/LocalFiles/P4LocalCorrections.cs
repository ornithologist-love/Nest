namespace HeronUAssetDiff;

internal enum P4MergeChoice { SafeMerge, KeepLocal, TakeSource }
internal sealed record P4Conflict(P4LocalFile File, P4AssetRevision Source, bool CanMerge, long Length, DateTime Written);
internal sealed record P4UndoPreview(P4LocalFile File, int First, int Last, int Change, string Action);

public sealed partial class P4ChangelistSource
{
    internal static async Task<P4Conflict> InspectConflictAsync(P4WorkspaceRecord ws, P4LocalFile file, CancellationToken token)
    {
        if (!file.Open || !file.Unresolved || !file.Exists || file.Move || !IsDepotPath(file.Depot))
            throw new InvalidOperationException("请选择有待合并内容的本地文件。");
        var path = WritableSpec(ws, file.Path);
        var rows = await WorkspaceCommandAsync(ws, ["resolve", "-n", "-c", ChangeSpec(file.Change)], [path], token,
            allowEmpty: true).ConfigureAwait(false);
        var content = rows.Where(r => r.ContainsKey("resolveType")).ToArray();
        if (content.Length == 0) throw new IOException("文件没有待解决项，请刷新状态。");
        if (content.Length != 1 || Value(content[0], "resolveType") != "content" ||
            !LocalPaths.Equals(Value(content[0], "clientFile"), file.Path) || !IsDepotPath(Value(content[0], "fromFile")) ||
            !TryRevision(Value(content[0], "endFromRev"), out var rev))
            throw new IOException("包含移动、删除或多个来源，请在 P4V 中逐项解决。");
        var info = new FileInfo(file.Path);
        return new(file, new(Value(content[0], "fromFile"), rev),
            Value(content[0], "contentResolveType") == "3waytext", info.Length, info.LastWriteTimeUtc);
    }

    internal static async Task<bool> ResolveConflictAsync(P4WorkspaceRecord ws, P4Conflict conflict, P4MergeChoice choice,
        CancellationToken token)
    {
        var file = conflict.File;
        var flag = choice switch
        {
            P4MergeChoice.SafeMerge when conflict.CanMerge => "-am",
            P4MergeChoice.KeepLocal => "-ay",
            P4MergeChoice.TakeSource => "-at",
            _ => throw new InvalidOperationException("此文件不支持自动合并。")
        };
        await CheckOpenedAsync(ws, [file], token).ConfigureAwait(false);
        if (await InspectConflictAsync(ws, file, token).ConfigureAwait(false) != conflict)
            throw new IOException("本地稿或合并来源已变化，请重新核对。");
        await WorkspaceCommandAsync(ws, ["resolve", "-Ac", flag, "-c", ChangeSpec(file.Change)],
            [WritableSpec(ws, file.Path)], token).ConfigureAwait(false);
        // -am exits successfully when a conflict is skipped. Check the server.
        var result = await FileStatusAsync(ws, [file.Depot], token).ConfigureAwait(false);
        if (result is not [{ Open: true } after] || after.Change != file.Change || !after.Exists)
            throw new IOException("签出状态有变化，请刷新。");
        return !after.Unresolved;
    }

    internal static async Task<P4UndoPreview> PreviewUndoAsync(P4WorkspaceRecord ws, P4LocalFile file, int first,
        int last, int change, CancellationToken token)
    {
        if (first <= 0 || last < first || last > file.Head) throw new ArgumentException("请选择有效的修订范围。");
        if (file.IsFolder || file.Open || !file.Exists || file.Have != file.Head || file.Deleted || file.Locked ||
            file.LocalEdit || file.ReadOnlyMapping || !IsDepotPath(file.Depot))
            throw new InvalidOperationException("请先保留本地改动并拉到最新版，再撤销已提交的修改。");
        var spec = WritableSpec(ws, file.Path);
        var status = await FileStatusAsync(ws, [spec], token).ConfigureAwait(false);
        if (status.Length != 1 || status[0] != file with { ContentUnchecked = false })
            throw new IOException("文件状态已变化，请刷新后重试。");
        var differences = await WorkspaceCommandAsync(ws, ["diff", "-se"], [spec], token, allowEmpty: true,
            timeout: TimeSpan.FromMinutes(5)).ConfigureAwait(false);
        if (differences.Any(r => r.ContainsKey("depotFile")))
            throw new IOException("本地文件已修改，请先处理未签出的改动。");
        var rows = await WorkspaceCommandAsync(ws, ["undo", "-n", "-c", ChangeSpec(change)],
            [UndoSpec(spec, first, last)], token).ConfigureAwait(false);
        var opened = rows.Where(r => r.ContainsKey("action")).ToArray();
        if (opened.Length != 1 || Value(opened[0], "depotFile") != file.Depot ||
            Value(opened[0], "action") is not ("integrate" or "edit" or "delete"))
            throw new IOException("撤销涉及其他文件或移动，请在 P4V 中核对范围。");
        return new(file, first, last, change, Value(opened[0], "action"));
    }

    private static string UndoSpec(string spec, int first, int last) => first == last
        ? FormattableString.Invariant($"{spec}#{first}") : FormattableString.Invariant($"{spec}#{first},#{last}");

    internal static async Task<P4LocalFile> ApplyUndoAsync(P4WorkspaceRecord ws, P4UndoPreview plan, CancellationToken token)
    {
        if (await PreviewUndoAsync(ws, plan.File, plan.First, plan.Last, plan.Change, token).ConfigureAwait(false) != plan)
            throw new IOException("撤销范围已变，请重新预览。");
        var spec = WritableSpec(ws, plan.File.Path);
        await WorkspaceCommandAsync(ws, ["undo", "-c", ChangeSpec(plan.Change)],
            [UndoSpec(spec, plan.First, plan.Last)], token, timeout: TimeSpan.FromMinutes(10)).ConfigureAwait(false);
        var files = await FileStatusAsync(ws, [spec], token).ConfigureAwait(false);
        if (files is not [{ Open: true } result] || result.Change != plan.Change || result.Action != plan.Action)
            throw new IOException("请检查撤销后的待提交列表。");
        return result;
    }
}
