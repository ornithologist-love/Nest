using System.Security.Cryptography;

namespace HeronUAssetDiff;

internal enum P4StructuralChoice { KeepDraft, AcceptDeletion }
internal sealed record P4StructuralConflict(P4LocalFile File, P4LocalFile? Destination, string DraftHash, string? DestinationHash = null)
{
    internal string[] Paths => Destination == null ? [File.Path] : [File.Path, Destination.Path];
    internal string[] Depots => Destination == null ? [File.Depot] : [File.Depot, Destination.Depot];
}

public sealed partial class P4ChangelistSource
{
    internal static bool IsStructuralConflict(P4LocalFile file) => file is { Action: "edit", Exists: true, Head: > 0 } &&
        file.HeadAction is "delete" or "move/delete" && (file.Have < file.Head || file.Unresolved);

    internal static async Task<P4LocalFile[]> FindStructuralConflictsAsync(P4WorkspaceRecord ws,
        P4LocalFile[] scope, int? revision, int? change, bool onlyChange, DateTime? at, bool beforeChange, CancellationToken token)
    {
        // A historical read must not silently apply a later rename or deletion.
        if (beforeChange) return [];
        var opened = (await OpenedInScopeAsync(ws, scope, token).ConfigureAwait(false)).Where(IsStructuralConflict).ToArray();
        var destinations = scope.Where(f => !f.IsFolder && f.HeadAction == "move/add" && IsDepotPath(f.Depot)).ToArray();
        var candidates = opened.Concat(destinations).DistinctBy(f => f.Depot).ToArray();
        if (revision is int rev) candidates = candidates.Where(f => f.Head == rev).ToArray();
        else if ((change != null || at != null) && candidates.Length != 0)
        {
            var suffix = change is int cl ? (onlyChange ? $"@{ChangeSpec(cl)},@{ChangeSpec(cl)}" : $"@{ChangeSpec(cl)}") :
                FormattableString.Invariant($"@{at:yyyy/MM/dd:HH:mm:ss}");
            var rows = await WorkspaceCommandAsync(ws, ["files"], candidates.Select(f => f.Depot + suffix).ToArray(), token,
                allowEmpty: true).ConfigureAwait(false);
            var targets = rows.Select(r => (Value(r, "depotFile"), Value(r, "action"), Value(r, "rev"))).ToHashSet();
            candidates = candidates.Where(f => targets.Contains((f.Depot, f.HeadAction,
                f.Head.ToString(System.Globalization.CultureInfo.InvariantCulture)))).ToArray();
        }
        var result = candidates.Where(IsStructuralConflict).ToList();
        foreach (var target in candidates.Where(f => f.HeadAction == "move/add"))
        {
            var rows = await WorkspaceCommandAsync(ws, ["integrated"], [target.Depot], token, allowEmpty: true).ConfigureAwait(false);
            var old = rows.Where(r => Value(r, "how") == "moved from" && Value(r, "toFile") == target.Depot &&
                TryRevision(Value(r, "endToRev"), out var end) && end == target.Head)
                .Select(r => Value(r, "fromFile")).Where(path => IsDepotPath(path) && SameStreamMove(ws.Stream, path, target.Depot))
                .Distinct(StringComparer.Ordinal).ToArray();
            if (old is [var depot] && !result.Any(f => f.Depot == depot) &&
                await FileStatusAsync(ws, old, token).ConfigureAwait(false) is [var file] &&
                file.Depot == depot && file.HeadAction == "move/delete" && IsStructuralConflict(file))
            {
                var reciprocal = await WorkspaceCommandAsync(ws, ["integrated"], [depot], token, allowEmpty: true).ConfigureAwait(false);
                if (MatchStructuralMove(file, reciprocal) == new P4AssetRevision(target.Depot, target.Head)) result.Add(file);
            }
        }
        return result.ToArray();
    }

    internal static async Task<P4StructuralConflict> InspectStructuralConflictAsync(P4WorkspaceRecord ws, P4LocalFile file,
        CancellationToken token)
    {
        if (!IsStructuralConflict(file) || !IsDepotPath(file.Depot) || file.ReadOnlyMapping ||
            file.OurLock || file.SubmitLock.Length != 0 || BaseFileType(file.FileType) == "symlink")
            throw new IOException(Tr("files.conflict.ordinaryOnly"));
        await CheckOpenedAsync(ws, [file], token, checkDisk: true).ConfigureAwait(false);
        P4LocalFile? destination = null;
        string? destinationHash = null;
        if (file.HeadAction == "move/delete")
        {
            var rows = await WorkspaceCommandAsync(ws, ["integrated"], [file.Depot], token).ConfigureAwait(false);
            var source = MatchStructuralMove(file, rows);
            if (source == null)
                throw new IOException(Tr("files.conflict.renameAmbiguous"));
            var (target, revision, _) = source;
            if (SameStreamMove(ws.Stream, file.Depot, target) == false ||
                await FileStatusAsync(ws, [target], token).ConfigureAwait(false) is not [var next] ||
                next.Depot != target || next.Head != revision || next.HeadAction != "move/add" || next.Open || next.Unresolved ||
                next.ReadOnlyMapping || next.Locked || next.SubmitLock.Length != 0 || BaseFileType(next.FileType) == "symlink" ||
                LocalPaths.Equals(next.Path, file.Path))
                throw new IOException(Tr("files.conflict.renameBlocked"));
            var spec = WritableSpec(ws, next.Path);
            if (Path.Exists(next.Path))
            {
                if (!next.Exists || next.Have != revision || Directory.Exists(next.Path))
                    throw new IOException(Tr("files.conflict.renameExists"));
                var diffs = await WorkspaceCommandAsync(ws, ["diff", "-se"], [spec], token, allowEmpty: true).ConfigureAwait(false);
                if (diffs.Any(r => r.ContainsKey("depotFile") || r.ContainsKey("clientFile")))
                    throw new IOException(Tr("files.conflict.renameLocalEdit"));
                destinationHash = await DraftHashAsync(next.Path, token).ConfigureAwait(false);
            }
            else if (next.Have != 0) throw new IOException(Tr("files.conflict.renameMissing"));
            destination = next;
            await CheckSyncMappingsAsync(ws, [new(file.Path, file.Head, "", 0, Depot: file.Depot),
                new(next.Path, next.Head, "", 0, Depot: next.Depot)], token).ConfigureAwait(false);
            if (file.Unresolved) await CheckMoveResolvesAsync(ws, file, next, token).ConfigureAwait(false);
        }
        else
        {
            if (file.Unresolved) throw new IOException(Tr("files.conflict.deleteSources"));
            await CheckSyncMappingsAsync(ws, [new(file.Path, file.Head, "", 0, Depot: file.Depot)], token).ConfigureAwait(false);
        }
        return new(file, destination, await DraftHashAsync(file.Path, token).ConfigureAwait(false), destinationHash);
    }

    internal static P4AssetRevision? MatchStructuralMove(P4LocalFile file, IReadOnlyList<Dictionary<string, string>> rows)
    {
        var moves = rows.Where(r => Value(r, "toFile") == file.Depot && Value(r, "how") == "moved into" &&
            TryRevision(Value(r, "endToRev"), out var end) && end == file.Head - 1).ToArray();
        return moves is [var move] && IsDepotPath(Value(move, "fromFile")) &&
            TryRevision(Value(move, "endFromRev"), out var revision) ? new(Value(move, "fromFile"), revision) : null;
    }

    internal static bool SameStreamMove(string stream, string oldDepot, string newDepot) =>
        stream.Length != 0 && oldDepot.StartsWith(stream.TrimEnd('/') + "/", StringComparison.Ordinal) &&
        newDepot.StartsWith(stream.TrimEnd('/') + "/", StringComparison.Ordinal);

    private static async Task CheckMoveResolvesAsync(P4WorkspaceRecord ws, P4LocalFile file, P4LocalFile destination,
        CancellationToken token)
    {
        var rows = await WorkspaceCommandAsync(ws, ["resolve", "-n", "-c", ChangeSpec(file.Change)], [file.Depot], token).ConfigureAwait(false);
        var resolves = rows.Where(r => r.ContainsKey("resolveType")).ToArray();
        if (resolves.Count(r => Value(r, "resolveType") == "move") != 1 ||
            resolves.Count(r => Value(r, "resolveType") == "content") > 1 || resolves.Any(r =>
                Value(r, "resolveType") is not ("move" or "content") || Value(r, "fromFile") != destination.Depot ||
                !LocalPaths.Equals(Value(r, "clientFile"), file.Path) ||
                !TryRevision(Value(r, "endFromRev"), out var revision) || revision != destination.Head))
            throw new IOException(Tr("files.conflict.sourcesChanged"));
    }

    private static async Task<string> DraftHashAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
    }

    internal static async Task ApplyStructuralSelectionAsync(P4WorkspaceRecord ws,
        IReadOnlyList<(P4StructuralConflict Plan, P4StructuralChoice Choice)> selected, CancellationToken token)
    {
        var paths = selected.SelectMany(row => row.Plan.Paths).ToArray();
        if (paths.Distinct(LocalPaths).Count() != paths.Length)
            throw new IOException(Tr("files.conflict.overlap"));
        var completed = 0;
        foreach (var (plan, choice) in selected)
        {
            try { await ApplyStructuralConflictAsync(ws, plan, choice, token).ConfigureAwait(false); completed++; }
            catch (IOException error) when (completed > 0)
            { throw new IOException(Tr("files.conflict.partial", completed, error.Message), error); }
        }
    }

    internal static async Task ApplyStructuralConflictAsync(P4WorkspaceRecord ws, P4StructuralConflict plan,
        P4StructuralChoice choice, CancellationToken token)
    {
        var file = plan.File;
        var dest = plan.Destination;
        if (choice is not (P4StructuralChoice.KeepDraft or P4StructuralChoice.AcceptDeletion) ||
            dest != null && choice != P4StructuralChoice.KeepDraft)
            throw new ArgumentException(Tr("files.conflict.renameCarryOnly"));
        if (await InspectStructuralConflictAsync(ws, file, token).ConfigureAwait(false) != plan)
            throw new IOException(Tr("files.conflict.renameChanged"));
        var recovery = Directory.CreateTempSubdirectory("HeronP4PathConflict-");
        var backup = Path.Combine(recovery.FullName, Path.GetFileName(file.Path));
        var started = false;
        try
        {
            File.Copy(file.Path, backup);
            if (await DraftHashAsync(backup, token).ConfigureAwait(false) != plan.DraftHash)
                throw new IOException(Tr("files.conflict.localChanged"));
            token.ThrowIfCancellationRequested();
            started = true;
            if (dest != null)
            {
                if (!file.Unresolved) await SyncStructuralRevisionAsync(ws, file, token).ConfigureAwait(false);
                var old = (await FileStatusAsync(ws, [file.Depot], token).ConfigureAwait(false)).Single();
                var fresh = await InspectStructuralConflictAsync(ws, old, token).ConfigureAwait(false);
                if (fresh.Destination != dest || fresh.DestinationHash != plan.DestinationHash || fresh.DraftHash != plan.DraftHash ||
                    !old.Unresolved || old.Change != file.Change ||
                    !LocalPaths.Equals(old.Path, file.Path)) throw new IOException(Tr("files.conflict.renameScope"));
                // Syncing just the old revision schedules the move but doesn't populate the new path.
                // No directory-wide sync: the pinned destination is the only extra file in the preview.
                if (!dest.Exists)
                {
                    if (Path.Exists(dest.Path)) throw new IOException(Tr("files.conflict.destExists"));
                    await SyncStructuralRevisionAsync(ws, dest, token).ConfigureAwait(false);
                    var synced = await FileStatusAsync(ws, [dest.Depot], token).ConfigureAwait(false);
                    if (synced is not [var landed] || !landed.Exists || landed.Open || landed.Have != dest.Head ||
                        landed.Head != dest.Head || !LocalPaths.Equals(landed.Path, dest.Path))
                        throw new IOException(Tr("files.conflict.destUnconfirmed"));
                    fresh = await InspectStructuralConflictAsync(ws, old, token).ConfigureAwait(false);
                    if (fresh.Destination != landed || fresh.DraftHash != plan.DraftHash)
                        throw new IOException(Tr("files.conflict.destChanged"));
                }
                await WorkspaceCommandAsync(ws, ["resolve", "-Am", "-at", "-c", ChangeSpec(file.Change)], [file.Depot], token).ConfigureAwait(false);
                var moved = (await FileStatusAsync(ws, [dest.Depot], token).ConfigureAwait(false)).Single();
                if (!moved.Open || moved.Change != file.Change || !LocalPaths.Equals(moved.Path, dest.Path) || Path.Exists(file.Path) ||
                    await DraftHashAsync(dest.Path, token).ConfigureAwait(false) != plan.DraftHash)
                    throw new IOException(Tr("files.conflict.moveUnconfirmed"));
                if (moved.Unresolved)
                {
                    var content = await InspectConflictAsync(ws, moved, token).ConfigureAwait(false);
                    if (content.Source.DepotPath != dest.Depot || content.Source.Revision != dest.Head ||
                        !await ResolveConflictAsync(ws, content, P4MergeChoice.KeepLocal, token).ConfigureAwait(false))
                        throw new IOException(Tr("files.conflict.destUnresolved"));
                }
                if (await DraftHashAsync(dest.Path, token).ConfigureAwait(false) != plan.DraftHash)
                    throw new IOException(Tr("files.conflict.destLocalChanged"));
            }
            else
            {
                if (file.Have != 0) await SyncStructuralRevisionAsync(ws, file, token).ConfigureAwait(false);
                var deleted = (await FileStatusAsync(ws, [file.Depot], token).ConfigureAwait(false)).Single();
                if (!deleted.Open || deleted.Change != file.Change || deleted.Have != 0 || deleted.Head != file.Head ||
                    deleted.HeadAction != "delete" || deleted.Unresolved || !LocalPaths.Equals(deleted.Path, file.Path) ||
                    await DraftHashAsync(file.Path, token).ConfigureAwait(false) != plan.DraftHash)
                    throw new IOException(Tr("files.conflict.deleteChanged"));
                var cl = ChangeSpec(file.Change);
                string[] revert = choice == P4StructuralChoice.KeepDraft ? ["revert", "-k", "-c", cl] : ["revert", "-c", cl];
                await WorkspaceCommandAsync(ws, revert, [file.Depot], token).ConfigureAwait(false);
                if (choice == P4StructuralChoice.KeepDraft)
                    await WorkspaceCommandAsync(ws, ["add", "-f", "-t", file.FileType, "-c", cl],
                        [WritableSpec(ws, file.Path, literal: true)], token).ConfigureAwait(false);
                var after = (await FileStatusAsync(ws, [file.Depot], token).ConfigureAwait(false)).Single();
                if (!LocalPaths.Equals(after.Path, file.Path) || (choice == P4StructuralChoice.KeepDraft
                    ? after.Action != "add" || after.Change != file.Change || await DraftHashAsync(file.Path, token).ConfigureAwait(false) != plan.DraftHash
                    : after.Open || Path.Exists(file.Path)))
                    throw new IOException(Tr("files.conflict.deleteUnconfirmed"));
            }
            started = false;
        }
        catch (Exception error) when (started)
        {
            throw new IOException(Tr("files.conflict.incomplete", backup, error.Message), error);
        }
        finally
        {
            if (!started) try { recovery.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task SyncStructuralRevisionAsync(P4WorkspaceRecord ws, P4LocalFile file, CancellationToken token) =>
        _ = await WorkspaceCommandAsync(ws, ["sync", "-s"], [new P4AssetRevision(file.Depot, file.Head).Spec], token,
            allowEmpty: true).ConfigureAwait(false);
}
