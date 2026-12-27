using static HeronUAssetDiff.P4ChangelistSource;

namespace HeronUAssetDiff;

public sealed partial class LocalFilesView
{
    private sealed record IncomingFile(string Action, string Text, P4OfflineFile? Offline, P4LocalFile[] Opened);

    internal bool CanStartDrop => !disposed && !Busy && reading == null && listing is { Warning: null };

    internal Task<string?> AcceptDropAsync(P4WorkspaceRecord workspaceAtDrop, string[] paths, int? destination,
        Action<int, string[]> completed) => RunAsync("正在核对拖入的文件…", async (ws, token) =>
    {
        if (workspaceAtDrop != ws) throw new IOException("工作区已切换，请重新拖入文件。");
        var target = destination ?? -1;
        var (offline, opened) = await PreviewDroppedFilesAsync(ws, paths, target, token);
        if (offline.Length == 0 && opened.Length == 0)
            return "没有可加入的改动。已跳过未修改文件、忽略项和已在目标单内的文件。";
        var incoming = offline.Select(f => new IncomingFile(f.Action == "add" ? "新增" : "登记修改",
            Relative(ws, f.Path), f, [])).ToList();
        foreach (var group in opened.GroupBy(P4FileReview.Group, StringComparer.Ordinal))
        {
            var entries = group.OrderBy(f => f.Action == "move/add").ToArray();
            var names = string.Join(" → ", entries.Select(f => Relative(ws, f.Path)));
            incoming.Add(new("移单", $"{names}   ·   来自 {Label(entries[0].Change)}", null, entries));
        }
        var picker = destination switch
        {
            null => new TargetPicker(this),
            -1 => new TargetPicker([], -1),
            _ => null,
        };
        var title = destination == null ? "核对要加入的文件" : target == -1 ? "新建待提交单并加入文件" : $"加入 {Label(target)}";
        var review = await P4FileReview.ChooseAsync(Owner, "加入待提交单", title,
            "只登记新增和修改，已签出文件可移单。跳过忽略项和缺失文件，磁盘上的文件位置不变。" +
            (destination == null ? "已在目标单中的文件会跳过。" : ""),
            incoming, f => $"{f.Action}   {f.Text}", token, picker, applyLabel: "确认加入",
            category: incoming.Select(f => f.Action).Distinct().Skip(1).Any() ? f => f.Action : null,
            validate: picker == null ? null : picker.Validate);
        if (review == null) return null;
        var register = review.Files.Select(f => f.Offline).OfType<P4OfflineFile>().ToArray();
        var move = review.Files.SelectMany(f => f.Opened).ToArray();
        var creating = picker?.CreatesChange == true;
        if (picker != null && !creating) target = await picker.ResolveAsync(ws, token);
        move = move.Where(f => f.Change != target).ToArray();
        if (register.Length == 0 && move.Length == 0) return "勾选的文件都在目标单中。";
        var selected = register.Select(f => f.Path).Concat(move.Select(f => f.Path)).ToArray();
        EnsureSaved(selected);
        if (move.Length > 0) await CheckOpenedAsync(ws, move, token);
        if (creating) target = await picker!.ResolveAsync(ws, token);
        else await CheckPendingTargetAsync(ws, target, token);
        var registered = 0;
        try
        {
            EnsureSaved(selected);
            if (register.Length > 0)
            {
                await ApplyOfflineAsync(ws, register, target, token);
                registered = register.Length;
            }
            if (move.Length > 0)
            {
                await CheckOpenedAsync(ws, move, token);
                await ReopenAsync(ws, target, move.Select(f => f.Depot).ToArray(), token);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            var status = registered > 0 ? $"已登记 {registered} 项。" : "部分文件可能已加入。";
            throw new IOException($"{Label(target)} 未全部完成。{status}请核对待提交列表。{error.GetBaseException().Message}");
        }
        var result = register.Select(f => f.Depot).Concat(move.Select(f => f.Depot)).ToArray();
        completed(target, result);
        return $"已加入 {Label(target)} · 登记 {registered} 个文件，移入 {move.Length} 个文件。";
    });
}
