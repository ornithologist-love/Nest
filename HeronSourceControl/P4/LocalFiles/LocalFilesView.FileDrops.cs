using static HeronUAssetDiff.P4ChangelistSource;

namespace HeronUAssetDiff;

public sealed partial class LocalFilesView
{
    private sealed record IncomingFile(string Action, string Text, P4OfflineFile? Offline, P4LocalFile[] Opened);

    internal bool CanStartDrop => !disposed && !Busy && reading == null && listing is { Warning: null };

    internal Task<string?> AcceptDropAsync(P4WorkspaceRecord workspaceAtDrop, string[] paths, int? destination,
        Action<int, string[]> completed) => RunAsync(Tr("common.checkingDropped"), async (ws, token) =>
    {
        if (workspaceAtDrop != ws) throw new IOException(Tr("files.drop.workspaceChanged"));
        var target = destination ?? -1;
        var (offline, opened) = await PreviewDroppedFilesAsync(ws, paths, target, token);
        if (offline.Length == 0 && opened.Length == 0)
            return Tr("files.drop.nothing");
        var incoming = offline.Select(f => new IncomingFile(f.Action == "add" ? Tr("common.added") : Tr("files.drop.registerEdit"),
            Relative(ws, f.Path), f, [])).ToList();
        foreach (var group in opened.GroupBy(P4FileReview.Group, StringComparer.Ordinal))
        {
            var entries = group.OrderBy(f => f.Action == "move/add").ToArray();
            var names = string.Join(" → ", entries.Select(f => Relative(ws, f.Path)));
            incoming.Add(new(Tr("files.drop.moveChange"), Tr("files.drop.fromChange", names, Label(entries[0].Change)), null, entries));
        }
        var picker = destination switch
        {
            null => new TargetPicker(this),
            -1 => new TargetPicker([], -1),
            _ => null,
        };
        var title = destination == null ? Tr("files.drop.review") : target == -1 ? Tr("files.drop.newAndAdd") : Tr("files.drop.addTo", Label(target));
        var review = await P4FileReview.ChooseAsync(Owner, Tr("files.drop.addPending"), title,
            destination == null ? Tr("files.drop.detailSkip") : Tr("files.drop.detail"),
            incoming, f => $"{f.Action}   {f.Text}", token, picker, applyLabel: Tr("files.drop.confirm"),
            category: incoming.Select(f => f.Action).Distinct().Skip(1).Any() ? f => f.Action : null,
            validate: picker == null ? null : picker.Validate);
        if (review == null) return null;
        var register = review.Files.Select(f => f.Offline).OfType<P4OfflineFile>().ToArray();
        var move = review.Files.SelectMany(f => f.Opened).ToArray();
        var creating = picker?.CreatesChange == true;
        if (picker != null && !creating) target = await picker.ResolveAsync(ws, token);
        move = move.Where(f => f.Change != target).ToArray();
        if (register.Length == 0 && move.Length == 0) return Tr("files.drop.allInTarget");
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
            var status = registered > 0 ? Tr("files.drop.registered", registered) : Tr("files.drop.partial");
            throw new IOException(Tr("files.drop.incomplete", Label(target), status, error.GetBaseException().Message));
        }
        var result = register.Select(f => f.Depot).Concat(move.Select(f => f.Depot)).ToArray();
        completed(target, result);
        return Tr("files.drop.done", Label(target), registered, move.Length);
    });
}
