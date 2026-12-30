namespace HeronUAssetDiff;

internal sealed record P4OfflineFile(string Path, string Depot, string Action, string FromPath = "", string FromDepot = "")
{
    public IEnumerable<string> Paths => FromPath.Length > 0 ? [FromPath, Path] : [Path];
    internal bool SelectedByDefault => Action != "delete";
}

public sealed partial class P4ChangelistSource
{
    internal static Task<P4OfflineFile[]> PreviewOfflineAsync(P4WorkspaceRecord ws,
        IReadOnlyList<P4LocalFile> selection, CancellationToken token, bool useIgnoreRules = true)
        => ReconcileAsync(ws, LocalScope(ws, selection, literal: true), null, "ead", token, useIgnoreRules);

    // A drop represents files present on disk. It must never infer deletions or
    // pair an unrelated missing file with a new export as a move.
    internal static async Task<(P4OfflineFile[] Offline, P4LocalFile[] Opened)> PreviewDroppedFilesAsync(
        P4WorkspaceRecord ws, string[] paths, int target, CancellationToken token)
    {
        var selection = paths.Select(path => WorkspacePath(ws, path)).Distinct(LocalPaths).Select(path =>
        {
            var folder = Directory.Exists(path);
            if (!folder && !File.Exists(path)) throw new IOException(Tr("files.drop.gone", path));
            return new P4LocalFile(path, folder, true);
        }).ToArray();
        var offline = await ReconcileAsync(ws, LocalScope(ws, selection, literal: true), null, "ae", token)
            .ConfigureAwait(false);
        var files = selection.Where(f => !f.IsFolder).Select(f => f.Path).ToHashSet(LocalPaths);
        var folders = selection.Where(f => f.IsFolder).Select(f => Path.EndsInDirectorySeparator(f.Path)
            ? f.Path : f.Path + Path.DirectorySeparatorChar).ToArray();
        bool InScope(string path) => files.Contains(path) || folders.Any(dir => path.StartsWith(dir,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        if (offline.Any(f => f.Action is not ("add" or "edit") || !InScope(f.Path)))
            throw new IOException(Tr("files.drop.outside"));
        var opened = await OpenedInScopeAsync(ws, selection, token).ConfigureAwait(false);
        var movable = opened.Where(f => f.Change != target && f.Exists && !f.Pending.IsRemoved && InScope(f.Path)).ToArray();
        var all = await IncludeMovedFilesAsync(ws, movable, token).ConfigureAwait(false);
        if (offline.Select(f => f.Depot).Intersect(all.Select(f => f.Depot), StringComparer.Ordinal).Any())
            throw new IOException(Tr("files.drop.stateChanged"));
        return (offline, all);
    }

    // A candidate detected only without P4IGNORE is informational. Compare the
    // entire action so a move inferred from an ignored destination stays linked.
    internal static (P4OfflineFile[] Registrable, P4OfflineFile[] PreviewOnly, P4OfflineFile[] LinkedDeletes) CompareOfflinePreviews(
        IReadOnlyList<P4OfflineFile> withRules, IReadOnlyList<P4OfflineFile> withoutRules)
    {
        var allowed = withRules.ToHashSet();
        var previewOnly = withoutRules.Where(f => !allowed.Contains(f)).ToArray();
        var moveSources = previewOnly.Where(f => f.Action == "move/add").ToLookup(f => f.FromDepot, StringComparer.Ordinal);
        // Keep the original deletion visible as an explanation, never as a separate action.
        var linkedDeletes = withRules.Where(f => f.Action == "delete" &&
            moveSources[f.Depot].Any(move => LocalPaths.Equals(move.FromPath, f.Path))).ToArray();
        return (withoutRules.Where(allowed.Contains).ToArray(), previewOnly, linkedDeletes);
    }

    internal static string[] ReconcileCommand(int? change, string actions, bool useIgnoreRules = true)
    {
        string[] args = change.HasValue ? ["reconcile", "-f", "-c", ChangeSpec(change.Value)] : ["reconcile", "-f", "-n"];
        if (!change.HasValue && !useIgnoreRules) args = [.. args, "-I"];
        return actions == "ead" ? [.. args, "-ead", "-M"] : [.. args, "-" + actions];
    }

    private static async Task<P4OfflineFile[]> ReconcileAsync(P4WorkspaceRecord ws, string[] specs,
        int? change, string actions, CancellationToken token, bool useIgnoreRules = true)
    {
        var args = ReconcileCommand(change, actions, useIgnoreRules);
        var records = new Dictionary<string, P4OfflineFile>(StringComparer.Ordinal);
        var moved = new Dictionary<string, string>(StringComparer.Ordinal);
        await WorkspaceCommandAsync(ws, args, specs, token, allowEmpty: true, timeout: TimeSpan.FromMinutes(10),
            onRecord: row =>
            {
                token.ThrowIfCancellationRequested();
                var action = Value(row, "action");
                var depot = Value(row, "depotFile");
                if (action.Length == 0) return;
                if (!IsDepotPath(depot) || action is not ("add" or "edit" or "delete" or "move/add" or "move/delete"))
                    throw new IOException(Tr("files.reconcile.unexpected"));
                var path = WorkspacePath(ws, Value(row, "clientFile"));
                // With -M the initial add/delete rows are superseded by move rows.
                records[depot] = new(path, depot, action);
                if (action == "move/add") moved[depot] = Value(row, "fromFile0");
            }).ConfigureAwait(false);
        foreach (var (to, from) in moved)
        {
            if (!records.Remove(from, out var old) || old.Action != "move/delete")
                throw new IOException(Tr("files.reconcile.renameUnknown"));
            records[to] = records[to] with { FromPath = old.Path, FromDepot = from };
        }
        if (records.Values.Any(f => f.Action == "move/delete")) throw new IOException(Tr("files.reconcile.renameNoTarget"));
        return records.Values.OrderBy(f => f.Action, StringComparer.Ordinal).ThenBy(f => f.Path, LocalPaths).ToArray();
    }

    internal static async Task ApplyOfflineAsync(P4WorkspaceRecord ws, IReadOnlyList<P4OfflineFile> files,
        int change, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(change);
        if (files.Count == 0) throw new ArgumentException(Tr("files.reconcile.needOne"));
        async Task<string[]> VerifyAsync(P4OfflineFile[] items, string flags)
        {
            var paths = items.SelectMany(f => f.Paths).Select(path => WritableSpec(ws, path, literal: true)).ToArray();
            var before = await ReconcileAsync(ws, paths, null, flags, token).ConfigureAwait(false);
            if (!before.ToHashSet().SetEquals(items)) throw new IOException(Tr("files.reconcile.changed"));
            return paths;
        }

        // Avoid pairing unrelated paths on a second pass. Each rename travels
        // together, and each independent command is restricted to one action.
        var batches = new List<(P4OfflineFile[] Items, string[] Paths, string Flags)>();
        foreach (var group in files.GroupBy(f => f.Action))
        {
            var flags = group.Key switch
            {
                "edit" => "e", "add" => "a", "delete" => "d", "move/add" => "ead",
                _ => throw new ArgumentException(Tr("files.reconcile.unsupported"))
            };
            foreach (var items in group.Chunk(flags == "ead" ? 1 : 4096))
            {
                var paths = await VerifyAsync(items, flags).ConfigureAwait(false);
                batches.Add((items, paths, flags));
            }
        }
        foreach (var (items, previewed, flags) in batches)
        {
            // Other batches may take minutes. Recheck the path and action immediately before each write.
            var paths = batches.Count == 1 ? previewed : await VerifyAsync(items, flags).ConfigureAwait(false);
            var result = await ReconcileAsync(ws, paths, change, flags, token).ConfigureAwait(false);
            if (!result.ToHashSet().SetEquals(items)) throw new IOException(Tr("files.reconcile.partial"));
        }
    }
}
