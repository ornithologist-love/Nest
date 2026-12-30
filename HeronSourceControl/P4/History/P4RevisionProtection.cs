namespace HeronUAssetDiff;

public sealed partial class P4ChangelistSource
{
    // Resolve the same single-file selector as the blocked sync. No walking
    // through history pages and no fallback to a different revision or path.
    internal static async Task<P4AssetRevision?> ProtectedRevisionTargetAsync(P4WorkspaceRecord ws, string depot,
        int? change, bool onlyChange, DateTime? at, bool beforeChange, CancellationToken token)
    {
        if (!IsDepotPath(depot) || change == null && at == null) return null;
        string spec;
        if (change is { } cl)
        {
            var id = ChangeSpec(cl);
            spec = onlyChange ? $"{depot}@{id},@{id}" : $"{depot}@{id}";
            if (beforeChange)
            {
                var revisions = await ChangeRevisionsAsync(ws, [spec], cl, token).ConfigureAwait(false);
                if (!revisions.TryGetValue(depot, out var rev) || rev <= 1) return null;
                spec = FormattableString.Invariant($"{depot}#{rev - 1}");
            }
        }
        else spec = FormattableString.Invariant($"{depot}@{at:yyyy/MM/dd:HH:mm:ss}");
        var rows = await WorkspaceCommandAsync(ws, ["files", "-e"], [spec], token, allowEmpty: true).ConfigureAwait(false);
        var record = rows.SingleOrDefault(r => Value(r, "depotFile") == depot);
        if (record == null || Value(record, "action") is "delete" or "move/delete" or "purge" or "archive" ||
            !TryRevision(Value(record, "rev"), out var revision)) return null;
        return new(depot, revision);
    }

    internal static async Task<bool> RequiresRevisionProtectionAsync(P4WorkspaceRecord ws, P4LocalFile file,
        P4AssetRevision version, bool hasUnsavedDraft, CancellationToken token)
    {
        if (file.IsFolder || file.Depot != version.DepotPath || version.ShelvedChange != 0 ||
            version.Revision <= 0 || version.Revision > file.Head) return false;
        if (hasUnsavedDraft) return true;
        // Keep the separate path-conflict review for an explicit deleted revision.
        if (file.Open) return !IsStructuralConflict(file) || version.Revision != file.Head;
        if (!file.Exists) return false;

        // A no-op sync preview (or a restored read-only attribute) doesn't prove the disk is clean.
        if (file.LocalEdit || file.Have == 0) return true;
        var spec = WritableSpec(ws, file.Path);
        var rows = await WorkspaceCommandAsync(ws, ["diff", "-se"], [spec], token, allowEmpty: true).ConfigureAwait(false);
        return rows.Any(row => row.ContainsKey("depotFile") || row.ContainsKey("clientFile") ||
            Value(row, "data").Contains("differs", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task ProtectRevisionTargetsAsync(P4WorkspaceRecord ws,
        IEnumerable<P4SyncFile> candidates, Dictionary<string, P4SyncFile> files,
        Dictionary<string, P4SyncEntry> skipped, CancellationToken token)
    {
        var targets = candidates.Where(f => f.Action is "updated" or "deleted" or "refreshed").ToArray();
        foreach (var batch in targets.Chunk(4096))
        {
            token.ThrowIfCancellationRequested();
            var (states, modified) = await ReadRevisionTargetsAsync(ws, batch, token).ConfigureAwait(false);
            foreach (var item in batch)
            {
                var state = states[item.Depot];
                if (modified.Contains(item.Depot))
                {
                    files.Remove(item.Path);
                    skipped[item.Path] = new(item.Path, P4SyncOutcome.Protected, "modified");
                }
                else files[item.Path] = item with { Have = state.Have, ExistedAtPreview = state.Exists };
            }
        }
    }

    private static async Task RecheckRevisionTargetsAsync(P4WorkspaceRecord ws, P4SyncFile[] batch, CancellationToken token)
    {
        var (_, modified) = await ReadRevisionTargetsAsync(ws, batch, token).ConfigureAwait(false);
        if (modified.Count > 0)
            throw new IOException(Tr("history.uncheckedLocalChanges", DisplayPath(modified.First())));
    }

    private static async Task<(Dictionary<string, P4LocalFile> States, HashSet<string> Modified)> ReadRevisionTargetsAsync(
        P4WorkspaceRecord ws, P4SyncFile[] batch, CancellationToken token)
    {
        var states = (await FileStatusAsync(ws, batch.Select(f => f.Depot).ToArray(), token).ConfigureAwait(false))
            .ToDictionary(f => f.Depot, StringComparer.Ordinal);
        var compare = new Dictionary<string, string>(LocalPaths);
        var parents = new HashSet<string>(LocalPaths);
        foreach (var item in batch)
        {
            token.ThrowIfCancellationRequested();
            if (!states.TryGetValue(item.Depot, out var state) || !LocalPaths.Equals(state.Path, item.Path) ||
                state.Open || state.Have <= 0 || item.Action == "deleted" && state.Have != item.Revision ||
                item.ExistedAtPreview.HasValue && (item.Have != state.Have || item.ExistedAtPreview != state.Exists))
                throw new IOException(Tr("history.localStateChanged", item.Path));
            if (!state.Exists) continue;
            _ = WritableSpec(ws, item.Path, parents: parents);
            compare.Add(item.Path, item.Depot);
        }
        var modified = new HashSet<string>(StringComparer.Ordinal);
        if (compare.Count == 0) return (states, modified);
        var rows = await WorkspaceCommandAsync(ws, ["diff", "-se"], compare.Values.ToArray(), token,
            allowEmpty: true, timeout: TimeSpan.FromMinutes(5)).ConfigureAwait(false);
        foreach (var row in rows)
        {
            var depot = Value(row, "depotFile");
            var local = Value(row, "clientFile");
            if (depot.Length == 0 && local.Length == 0 && Value(row, "generic") == "17") continue;
            if (local.Length != 0 && compare.TryGetValue(local, out var mapped) && (depot.Length == 0 || depot == mapped))
                modified.Add(mapped);
            else if (local.Length == 0 && states.TryGetValue(depot, out var state) && state.Exists)
                modified.Add(depot);
            else throw new IOException(Tr("history.cannotMatchUnchecked"));
        }
        return (states, modified);
    }
}
