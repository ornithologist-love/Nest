using System.Security.Cryptography;

namespace HeronUAssetDiff;

internal sealed record P4ShelfTarget(PendingFileItem File, string Path, string Issue, string? ReviewedContentHash = null)
{
    internal bool RestoreAdd { get; init; }
}
internal sealed record P4UnshelveResult(int Unresolved, bool ShelfRemoved = false, string? CleanupWarning = null);
internal sealed record P4SharedShelf(int Number, string User, string Client, string Stream, PendingFileItem[] Files);

public sealed partial class P4ChangelistSource
{
    private Task<IReadOnlyList<PendingFileItem>> ReadWorkspaceShelfAsync(P4WorkspaceRecord ws, int number,
        CancellationToken token) => ReadShelfFilesAsync(number, ws.Root, ws.ToConnection(), token);

    internal async Task<P4SharedShelf> ReadSharedShelfAsync(P4WorkspaceRecord ws, int number, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(number);
        var id = ChangeSpec(number);
        var rows = await WorkspaceCommandAsync(ws, ["describe", "-S", "-s"], [id], token).ConfigureAwait(false);
        var row = rows.SingleOrDefault(r => Value(r, "change") == id && r.ContainsKey("shelved") && Value(r, "status") == "pending")
            ?? throw new IOException(Tr("pending.noVisibleShelf", id));
        var owner = Value(row, "user");
        var client = Value(row, "client");
        if (owner.Length == 0 || client.Length == 0 || client.Any(char.IsControl))
            throw new IOException(Tr("pending.shelfWorkspaceUnknown"));
        var sourceStream = await ReadClientStreamAsync(client).ConfigureAwait(false);
        var targetStream = client == ws.Name ? sourceStream : await ReadClientStreamAsync(ws.Name).ConfigureAwait(false);
        RequireSharedShelfStream(ws.Stream, sourceStream, targetStream);
        var files = new List<PendingFileItem>();
        for (var i = 0; row.TryGetValue($"depotFile{i}", out var depot); i++)
        {
            if (!IsDepotPath(depot)) throw new IOException(Tr("pending.shelfBadPath"));
            _ = TryRevision(Value(row, $"rev{i}"), out var rev);
            files.Add(new(number, depot, Value(row, $"action{i}"), rev, Value(row, $"type{i}"), owner, IsShelved: true)
                { ShelfDigest = Value(row, $"digest{i}") });
        }
        if (files.Count == 0) throw new IOException(Tr("pending.shelfNoFiles"));
        return new(number, owner, client, sourceStream, files.ToArray());

        async Task<string> ReadClientStreamAsync(string name)
        {
            var result = await RunAsync(ws.Root, ["-ztag", "-Mj", "client", "-o", name], QueryTimeout, token,
                connection: ws.ToConnection()).ConfigureAwait(false);
            var records = ReadTagged(result.Output);
            ThrowIfFailed(result, records);
            var spec = records.SingleOrDefault(r => Value(r, "Client") == name && Value(r, "Update").Length > 0)
                ?? throw new IOException(Tr("pending.workspaceStreamUnknown"));
            return Value(spec, "Stream");
        }
    }

    internal static void RequireSharedShelfStream(string reviewed, string source, string target)
    {
        if (string.IsNullOrWhiteSpace(reviewed) || source != reviewed || target != reviewed)
            throw new IOException(Tr("pending.unshelveSameStreamOnly"));
    }

    internal static bool IsSharedShelfStreamFile(string stream, string depot) =>
        stream.Length > 0 && depot.StartsWith(stream.TrimEnd('/') + "/", StringComparison.Ordinal);

    internal async Task<P4ShelfTarget[]> PreviewSharedUnshelveAsync(P4WorkspaceRecord ws, P4SharedShelf shelf, CancellationToken token)
    {
        var plan = await PreviewUnshelveCoreAsync(ws, shelf.Files, 0, token, shelf).ConfigureAwait(false);
        var eligible = plan.Where(f => f.Issue.Length == 0).Select(f => f.File).ToArray();
        if (eligible.Length == 0) return plan;
        var hashes = await CaptureSharedShelfBytesAsync(ws, eligible, token).ConfigureAwait(false);
        var current = await ReadSharedShelfAsync(ws, shelf.Number, token).ConfigureAwait(false);
        RequireSharedShelfIdentity(shelf, current);
        VerifySharedShelfSnapshot(eligible, current.Files);
        return plan.Select(f => f with { ReviewedContentHash = hashes.GetValueOrDefault(f.File.DepotPath) }).ToArray();
    }

    internal async Task<P4UnshelveResult> UnshelveSharedFilesAsync(P4WorkspaceRecord ws, P4SharedShelf shelf,
        P4ShelfTarget[] selected, int target, CancellationToken token)
    {
        if (selected.Length == 0 || selected.Select(f => f.File.DepotPath).Distinct(StringComparer.Ordinal).Count() != selected.Length ||
            selected.Any(f => f.Issue.Length != 0 || !shelf.Files.Contains(f.File) ||
                !f.File.IsRemoved && string.IsNullOrEmpty(f.ReviewedContentHash)))
            throw new ArgumentException(Tr("pending.selectPreviewedShelfFiles"));
        var count = 0;
        var unresolved = 0;
        foreach (var batch in selected.Chunk(128))
        {
            var started = false;
            try
            {
                var files = batch.Select(f => f.File).ToArray();
                await VerifyUnshelvePlanAsync(ws, batch, target, token, shelf).ConfigureAwait(false);
                var paths = files.Select(f => f.DepotPath).ToArray();
                // No conditional unshelve in P4. Verify what the command actually
                // used, not just the mutable @=CL read before/after the command.
                token.ThrowIfCancellationRequested();
                started = true;
                var rows = await UnshelveCommandAsync(ws, shelf.Number, target, paths, false, token).ConfigureAwait(false);
                VerifySharedUnshelveRecords(files, rows);
                var actual = await FileStatusAsync(ws, paths, token).ConfigureAwait(false);
                var status = VerifyUnshelveResult(batch, target, actual, removeShelf: false);
                var current = await ReadSharedShelfAsync(ws, shelf.Number, token).ConfigureAwait(false);
                RequireSharedShelfIdentity(shelf, current);
                VerifySharedShelfSnapshot(files, current.Files);
                await VerifySharedUnshelveCopiesAsync(ws, batch, actual, token).ConfigureAwait(false);
                unresolved += status.Unresolved;
                count += batch.Length;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException || started && error is OperationCanceledException)
            {
                var state = started ? Tr("pending.unshelvePartialWrite") : Tr("pending.unshelveNotStarted");
                throw new IOException(Tr("pending.unshelveStopped", count, state, error.GetBaseException().Message));
            }
        }
        return new(unresolved);
    }

    private static void RequireSharedShelfIdentity(P4SharedShelf expected, P4SharedShelf current)
    {
        if (current.Number != expected.Number || current.User != expected.User || current.Client != expected.Client || current.Stream != expected.Stream)
            throw new IOException(Tr("pending.shelfSourceChanged"));
    }

    internal static void VerifySharedShelfSnapshot(PendingFileItem[] expected, IReadOnlyList<PendingFileItem> current)
    {
        var byPath = current.ToLookup(f => f.DepotPath, StringComparer.Ordinal);
        foreach (var file in expected)
        {
            var matches = byPath[file.DepotPath].ToArray();
            if (matches is not [var actual]) throw new IOException(Tr("pending.shelfFileNotUnique", file.DepotPath));
            if (actual.Action != file.Action || actual.HaveRevision != file.HaveRevision || actual.FileType != file.FileType)
                throw new IOException(Tr("pending.shelfChanged", file.DepotPath, file.HaveRevision, file.Action, file.FileType,
                    actual.HaveRevision, actual.Action, actual.FileType));
            if (actual.ShelfDigest != file.ShelfDigest)
                throw new IOException(Tr("pending.shelfDigestChanged", file.DepotPath, file.HaveRevision));
        }
    }

    internal static void VerifySharedUnshelveRecords(PendingFileItem[] expected, IReadOnlyList<Dictionary<string, string>> rows)
    {
        var byPath = rows.Where(r => r.ContainsKey("action")).ToLookup(r => Value(r, "depotFile"), StringComparer.Ordinal);
        foreach (var file in expected)
        {
            var matches = byPath[file.DepotPath].ToArray();
            if (matches is not [var row]) throw new IOException(Tr("pending.unshelveRecordNotUnique", file.DepotPath));
            var action = Value(row, "action");
            var revision = Value(row, "rev");
            // New shelf additions are described as #1 but unshelve reports
            // the destination's previous revision, 'none' for a new file.
            var sameRevision = file.IsAdded ? revision == "none" : TryRevision(revision, out var number) && number == file.HaveRevision;
            if (action != file.Action || !sameRevision)
                throw new IOException(Tr("pending.unshelveMismatch", file.DepotPath, file.HaveRevision, file.Action, revision, action));
        }
    }

    private async Task<Dictionary<string, string>> CaptureSharedShelfBytesAsync(P4WorkspaceRecord ws, PendingFileItem[] files,
        CancellationToken token)
    {
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in files.Where(f => !f.IsRemoved))
        {
            var revision = new P4AssetRevision(file.DepotPath, file.HaveRevision, file.ChangeNumber);
            using var staged = await StageVersionsCoreAsync(
                pair => PrintAsync(revision, ws.Root, pair, "shelf", true, token, ws.ToConnection()),
                _ => Task.FromResult<string?>(null), token).ConfigureAwait(false);
            using var stream = File.OpenRead(staged.LeftPath!);
            hashes.Add(file.DepotPath, Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)));
        }
        return hashes;
    }

    private static async Task VerifySharedUnshelveCopiesAsync(P4WorkspaceRecord ws, P4ShelfTarget[] batch, P4LocalFile[] actual,
        CancellationToken token)
    {
        var byPath = actual.ToDictionary(f => f.Depot, StringComparer.Ordinal);
        foreach (var item in batch)
        {
            var file = byPath[item.File.DepotPath];
            if (file.Action != item.File.Action || file.Exists == item.File.IsRemoved)
                throw new IOException(Tr("pending.targetActionMismatch", file.Depot, item.File.Action, file.Action));
            if (file.Unresolved)
                throw new IOException(Tr("pending.enteredUnresolved", file.Depot));
            _ = WritableSpec(ws, item.Path);
            if (item.File.IsRemoved) continue;
            using var stream = File.OpenRead(item.Path);
            var hash = await SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
            if (Convert.ToHexString(hash) != item.ReviewedContentHash)
                throw new IOException(Tr("pending.unshelveContentDiffers", file.Depot, item.File.HaveRevision));
        }
    }

    internal async Task<int> ShelveFilesAsync(P4WorkspaceRecord ws, P4PendingService service, P4LocalFile[] files,
        string? newDescription, bool revert, CancellationToken token, PendingFileItem[]? replace = null)
    {
        if (files.Length == 0 || files.Any(f => f.Change != files[0].Change || !f.Open || !IsDepotPath(f.Depot) ||
            f.Unresolved || (!f.Exists && !f.Pending.IsRemoved)))
            throw new InvalidOperationException(Tr("pending.selectSameClResolved"));
        ValidateMovePairs(files);
        var number = files[0].Change;
        if (number == 0)
        {
            var created = await PrepareSubmitAsync(ws, service, files, null, newDescription ?? "", true, token)
                .ConfigureAwait(false);
            number = created.Number;
            files = files.Select(file => file with { Change = number }).ToArray();
        }
        try
        {
            await ReadOwnPendingFormAsync(ws, number, token).ConfigureAwait(false);
            var paths = files.Select(f => f.Depot).ToHashSet(StringComparer.Ordinal);
            var existing = await ReadWorkspaceShelfAsync(ws, number, token).ConfigureAwait(false);
            var overlap = existing.Where(f => paths.Contains(f.DepotPath)).ToArray();
            if (!overlap.ToHashSet().SetEquals(replace ?? []))
                throw new IOException(Tr("pending.shelfNameChanged"));
            ValidateShelfEdits(overlap);
            var overwrite = overlap.Select(f => f.DepotPath).ToHashSet(StringComparer.Ordinal);
            if (files.Any(f => f.Move && overwrite.Contains(f.Depot)))
                throw new IOException(Tr("pending.renameOverwriteShelf"));
            await CheckOpenedAsync(ws, files, token, checkDisk: true).ConfigureAwait(false);
            // -r replaces the entire shelf. Use -f only on specific files
            // whose prior shelf record was explicitly confirmed by the user.
            var additions = paths.Where(path => !overwrite.Contains(path)).ToArray();
            if (additions.Length > 0)
                await WorkspaceCommandAsync(ws, ["shelve", "-Af", "-c", ChangeSpec(number)], additions, token,
                    timeout: TimeSpan.FromMinutes(15)).ConfigureAwait(false);
            foreach (var batch in overlap.Chunk(128))
            {
                // A previous upload can take minutes. Recheck the exact records we are about to replace.
                await CheckShelfRecordsAsync(ws, batch, token).ConfigureAwait(false);
                await WorkspaceCommandAsync(ws, ["shelve", "-Af", "-f", "-c", ChangeSpec(number)],
                    batch.Select(f => f.DepotPath).ToArray(), token, timeout: TimeSpan.FromMinutes(15)).ConfigureAwait(false);
            }
            var stored = (await ReadWorkspaceShelfAsync(ws, number, token).ConfigureAwait(false))
                .ToDictionary(f => f.DepotPath, StringComparer.Ordinal);
            if (files.Any(f => !stored.TryGetValue(f.Depot, out var saved) || saved.Action != f.Action ||
                (!saved.IsRemoved && string.IsNullOrWhiteSpace(saved.ShelfDigest))))
                throw new IOException(Tr("pending.shelfResultMismatch"));
            if (revert)
            {
                var copies = files.Select(f => new P4ShelfTarget(stored[f.Depot], f.Path, "")).ToArray();
                using var recovery = new ShelfRevertRecovery();
                using (var verified = await VerifyShelfCopiesAsync(ws, copies, token).ConfigureAwait(false))
                {
                    await recovery.SaveAsync(ws, verified, token).ConfigureAwait(false);
                    await CheckShelfRecordsAsync(ws, copies.Select(f => f.File).ToArray(), token).ConfigureAwait(false);
                    verified.CheckAbsentPaths();
                }
                // Revert itself needs write access. Its own status/disk check runs again after releasing the read leases.
                // The server cannot atomically check a shelf and revert the workspace. Keep recovery copies
                // if the shelf changes during revert, or if the command cannot be confirmed.
                try
                {
                    await RevertLocalFilesAsync(ws, files, false, token).ConfigureAwait(false);
                    await CheckShelfRecordsAsync(ws, copies.Select(f => f.File).ToArray(), token).ConfigureAwait(false);
                }
                catch (Exception error) when (recovery.DirectoryPath != null)
                {
                    recovery.Preserve();
                    throw new IOException(Tr("pending.revertUnconfirmed", recovery.DirectoryPath, error.Message), error);
                }
            }
            return number;
        }
        catch (IOException error) { throw new IOException($"CL {number} · {error.Message}"); }
    }

    internal static bool CanChangeShelfFile(PendingFileItem file) =>
        file.IsShelved && IsDepotPath(file.DepotPath) && file.ChangeNumber > 0 &&
        file.Action is ("edit" or "add" or "delete") && (file.IsRemoved || !string.IsNullOrWhiteSpace(file.ShelfDigest));

    static void ValidateShelfEdits(IReadOnlyList<PendingFileItem> selection)
    {
        if (selection.Any(f => !CanChangeShelfFile(f)))
            throw new IOException(Tr("pending.shelfUpdateLimited"));
    }

    internal async Task VerifyShelfPreviewAsync(P4WorkspaceRecord ws, PendingFileItem file, P4SharedShelf? shared,
        CancellationToken token)
    {
        if (shared == null)
        {
            await CheckShelfRecordsAsync(ws, [file], token).ConfigureAwait(false);
            return;
        }
        var current = await ReadSharedShelfAsync(ws, shared.Number, token).ConfigureAwait(false);
        RequireSharedShelfIdentity(shared, current);
        VerifySharedShelfSnapshot([file], current.Files);
    }

    private async Task<IReadOnlyList<PendingFileItem>> CheckShelfRecordsAsync(P4WorkspaceRecord ws,
        PendingFileItem[] selection, CancellationToken token)
    {
        var current = await ReadWorkspaceShelfAsync(ws, selection[0].ChangeNumber, token).ConfigureAwait(false);
        RequireShelfRecords(current, selection);
        return current;
    }

    private static void RequireShelfRecords(IReadOnlyList<PendingFileItem> current, PendingFileItem[] selection)
    {
        var paths = selection.Select(f => f.DepotPath).ToHashSet(StringComparer.Ordinal);
        if (paths.Count != selection.Length ||
            !current.Where(f => paths.Contains(f.DepotPath)).ToHashSet().SetEquals(selection))
            throw new IOException(Tr("pending.shelfContentChangedStop"));
    }

    internal Task DeleteShelfFilesAsync(P4WorkspaceRecord ws, PendingFileItem[] selection, CancellationToken token) =>
        DeleteShelfFilesAsync(ws, selection, token, beforeDelete: null);

    private async Task DeleteShelfFilesAsync(P4WorkspaceRecord ws, PendingFileItem[] selection, CancellationToken token,
        Action? beforeDelete)
    {
        if (selection.Length == 0 || selection.Any(f => f.ChangeNumber != selection[0].ChangeNumber))
            throw new ArgumentException(Tr("pending.selectShelfFiles"));
        ValidateShelfEdits(selection);
        var number = selection[0].ChangeNumber;
        await ReadOwnPendingFormAsync(ws, number, token).ConfigureAwait(false);
        string[] args = ["shelve", "-Af", "-d", "-c", ChangeSpec(number)];
        await DeleteShelfBatchesAsync(selection, ct => ReadWorkspaceShelfAsync(ws, number, ct),
            async (paths, ct) =>
            {
                beforeDelete?.Invoke();
                await WorkspaceCommandAsync(ws, args, paths, ct, timeout: TimeSpan.FromMinutes(5)).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
    }

    internal static async Task DeleteShelfBatchesAsync(PendingFileItem[] selection,
        Func<CancellationToken, Task<IReadOnlyList<PendingFileItem>>> read,
        Func<string[], CancellationToken, Task> delete, CancellationToken token)
    {
        // p4 -x defaults to 128 arguments per request. Don't let it issue later delete requests
        // against a single old snapshot. Each read verifies the prior batch and gates the next.
        var batches = selection.Select(f => f.DepotPath).Chunk(128).ToArray();
        var current = await read(token).ConfigureAwait(false);
        RequireShelfRecords(current, selection);
        foreach (var paths in batches)
        {
            var removed = paths.ToHashSet(StringComparer.Ordinal);
            var expected = current.Where(f => !removed.Contains(f.DepotPath)).ToHashSet();
            token.ThrowIfCancellationRequested();
            // Perforce has no digest-conditional delete; a replacement between the read and this
            // request is still possible. Never retry a delete whose outcome is unknown.
            await delete(paths, token).ConfigureAwait(false);
            current = await read(token).ConfigureAwait(false);
            if (!expected.SetEquals(current))
                throw new IOException(Tr("pending.shelfListMismatch"));
        }
    }

    internal Task<P4ShelfTarget[]> PreviewUnshelveAsync(P4WorkspaceRecord ws, PendingFileItem[] files,
        int target, CancellationToken token) => PreviewUnshelveCoreAsync(ws, files, target, token, shared: null);

    private async Task<P4ShelfTarget[]> PreviewUnshelveCoreAsync(P4WorkspaceRecord ws, PendingFileItem[] files,
        int target, CancellationToken token, P4SharedShelf? shared)
    {
        if (files.Length == 0 || files.Any(f => !f.IsShelved || !IsDepotPath(f.DepotPath) ||
            f.ChangeNumber != files[0].ChangeNumber || f.ChangeNumber <= 0))
            throw new ArgumentException(Tr("pending.selectSameShelf"));
        var source = files[0].ChangeNumber;
        IReadOnlyList<PendingFileItem> currentShelf;
        if (shared == null)
        {
            await ReadOwnPendingFormAsync(ws, source, token).ConfigureAwait(false);
            currentShelf = await ReadWorkspaceShelfAsync(ws, source, token).ConfigureAwait(false);
        }
        else
        {
            if (target == source) throw new IOException(Tr("pending.targetNotSourceShelf"));
            var current = await ReadSharedShelfAsync(ws, source, token).ConfigureAwait(false);
            RequireSharedShelfIdentity(shared, current);
            VerifySharedShelfSnapshot(files, current.Files);
            currentShelf = current.Files;
        }
        if (target != 0 && target != source) await ReadOwnPendingFormAsync(ws, target, token).ConfigureAwait(false);
        var shelf = currentShelf.ToDictionary(f => f.DepotPath, StringComparer.Ordinal);
        var paths = files.Select(f => f.DepotPath).Distinct(StringComparer.Ordinal).ToArray();
        if (paths.Length != files.Length || files.Any(f => shelf.GetValueOrDefault(f.DepotPath) != f))
            throw new IOException(Tr("pending.shelfChangedReview"));

        var mapped = (await WorkspaceCommandAsync(ws, ["where"], paths, token, allowEmpty: true).ConfigureAwait(false))
            .Where(r => !r.ContainsKey("unmap") && Path.IsPathFullyQualified(Value(r, "path")))
            .ToDictionary(r => Value(r, "depotFile"), r => WorkspacePath(ws, Value(r, "path")), StringComparer.Ordinal);
        var status = (await FileStatusAsync(ws, paths, token).ConfigureAwait(false))
            .ToDictionary(f => f.Depot, StringComparer.Ordinal);
        string Issue(PendingFileItem item, string path)
        {
            // A client can switch streams after shelving or import files from
            // another stream. Do not treat those files as same-stream handoff.
            if (shared != null && !IsSharedShelfStreamFile(shared.Stream, item.DepotPath)) return Tr("pending.notFromSourceStream");
            if (path.Length == 0) return Tr("pending.notInWorkspaceMapping");
            if (item.Action is not ("edit" or "add" or "delete") || BaseFileType(item.FileType) == "symlink")
                return Tr("pending.reviewInP4V");
            if (shared != null && !item.IsRemoved && string.IsNullOrWhiteSpace(item.ShelfDigest)) return Tr("pending.shelfMissingDigest");
            _ = WritableSpec(ws, path);
            var current = status.GetValueOrDefault(item.DepotPath);
            if (current?.Open == true) return Tr("pending.alreadyOpenedIn", (current.Change == 0 ? "default" : $"CL {current.Change}"));
            if (current?.Locked == true || current?.ReadOnlyMapping == true) return Tr("pending.exclusiveOrReadOnly");
            if (current != null && !LocalPaths.Equals(current.Path, path)) return Tr("pending.localMappingChanged");
            if (Directory.Exists(path)) return Tr("pending.localDirectoryExists");
            if (File.Exists(path) && (item.IsAdded || current is not { Have: > 0 }))
            {
                if (shared != null || item.Action != "add" || !CanChangeShelfFile(item) || item.FileType.Length == 0 ||
                    current != null && !current.CanAdd)
                    return Tr("common.localFileExists");
            }
            if (!File.Exists(path) && current?.Have > 0) return Tr("common.localFileMissing");
            return "";
        }
        var plan = files.Select(f =>
        {
            var path = mapped.GetValueOrDefault(f.DepotPath, "");
            return new P4ShelfTarget(f, path, Issue(f, path));
        }).ToArray();
        // Reverting an add leaves the exported file on disk. Only restore our own
        // registration if the retained file still contains exactly the shelved bytes.
        for (var i = 0; i < plan.Length; i++)
        {
            var item = plan[i];
            if (shared != null || item.Issue != "" || item.File.Action != "add" || !File.Exists(item.Path)) continue;
            try
            {
                using var verified = await VerifyShelfCopiesAsync(ws, [item], token).ConfigureAwait(false);
                plan[i] = item with { RestoreAdd = true };
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                plan[i] = item with { Issue = Tr("pending.localFileDiffers") };
            }
        }
        var existing = plan.Where(f => f.Issue == "" && !f.RestoreAdd && File.Exists(f.Path))
            .Select(f => f.File.DepotPath).ToArray();
        if (existing.Length > 0)
        {
            var edited = await WorkspaceCommandAsync(ws, ["diff", "-se"], existing, token,
                allowEmpty: true, timeout: TimeSpan.FromMinutes(5)).ConfigureAwait(false);
            var modified = edited.Select(r => Value(r, "depotFile")).ToHashSet(StringComparer.Ordinal);
            plan = plan.Select(f => modified.Contains(f.File.DepotPath) ? f with { Issue = Tr("pending.unopenedLocalChanges") } : f).ToArray();
        }
        var eligible = plan.Where(f => f.Issue.Length == 0 && !f.RestoreAdd).Select(f => f.File.DepotPath).ToArray();
        if (eligible.Length > 0)
        {
            if (shared != null)
                foreach (var batch in plan.Where(f => f.Issue.Length == 0).Chunk(128))
                    await CheckSyncMappingsAsync(ws, batch.Select(f => new P4SyncFile(f.Path, f.File.HaveRevision,
                        "unshelve", 0, Depot: f.File.DepotPath)).ToArray(), token).ConfigureAwait(false);
            await UnshelveCommandAsync(ws, source, target, eligible, true, token).ConfigureAwait(false);
        }
        return plan;
    }

    private static async Task<IReadOnlyList<Dictionary<string, string>>> UnshelveCommandAsync(P4WorkspaceRecord ws, int source, int target, string[] paths,
        bool preview, CancellationToken token)
    {
        string[] args = ["unshelve", "-Af", "-s", ChangeSpec(source), "-c", ChangeSpec(target)];
        if (preview) args = [.. args, "-n"];
        var rows = await WorkspaceCommandAsync(ws, args, paths, token, timeout: TimeSpan.FromMinutes(15)).ConfigureAwait(false);
        var actual = rows.Where(r => r.ContainsKey("action")).Select(r => Value(r, "depotFile")).ToArray();
        if (actual.Length != paths.Length || !paths.ToHashSet(StringComparer.Ordinal).SetEquals(actual))
            throw new IOException(preview ? Tr("pending.previewScopeMismatch") : Tr("pending.filesNotUnshelved"));
        return rows;
    }

    internal async Task<P4UnshelveResult> UnshelveFilesAsync(P4WorkspaceRecord ws, P4ShelfTarget[] selected, int target,
        bool removeShelf, CancellationToken token)
    {
        if (selected.Length == 0 || selected.Any(f => f.Issue != "")) throw new ArgumentException(Tr("pending.selectUnshelvable"));
        var shelfFiles = selected.Select(f => f.File).ToArray();
        if (removeShelf) ValidateShelfEdits(shelfFiles);
        await VerifyUnshelvePlanAsync(ws, selected, target, token).ConfigureAwait(false);
        var paths = shelfFiles.Select(f => f.DepotPath).ToArray();
        var retained = selected.Where(f => f.RestoreAdd).ToArray();
        if (retained.Length == 0)
            await UnshelveCommandAsync(ws, selected[0].File.ChangeNumber, target, paths, false, token).ConfigureAwait(false);
        else
        {
            try
            {
                await RestoreShelfAddsAsync(ws, retained, target, token).ConfigureAwait(false);
                var remaining = selected.Where(f => !f.RestoreAdd).ToArray();
                if (remaining.Length > 0)
                {
                    await VerifyUnshelvePlanAsync(ws, remaining, target, token).ConfigureAwait(false);
                    await UnshelveCommandAsync(ws, shelfFiles[0].ChangeNumber, target,
                        remaining.Select(f => f.File.DepotPath).ToArray(), false, token).ConfigureAwait(false);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException or OperationCanceledException)
            {
                throw new IOException(Tr("pending.shelfNotRemoved", ChangeSpec(target), error.GetBaseException().Message));
            }
        }
        var actual = await FileStatusAsync(ws, paths, token).ConfigureAwait(false);
        var result = VerifyUnshelveResult(selected, target, actual, removeShelf);
        if (!removeShelf || result.CleanupWarning != null) return result;

        var startedCleanup = false;
        try
        {
            using var copies = await VerifyShelfCopiesAsync(ws, selected, token).ConfigureAwait(false);
            await CheckOpenedAsync(ws, actual, token, checkDisk: true).ConfigureAwait(false);
            // Keep local copies read-locked through the final shelf check and deletion on Windows.
            await DeleteShelfFilesAsync(ws, shelfFiles, token, beforeDelete: () =>
            {
                copies.CheckAbsentPaths();
                startedCleanup = true;
            }).ConfigureAwait(false);
            return result with { ShelfRemoved = true };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return result with { CleanupWarning = startedCleanup ? Tr("pending.shelfCleanupCancelledUnknown") : Tr("pending.shelfCleanupCancelled") };
        }
        catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException)
        {
            // Unshelve has already succeeded. Do not suggest retrying it, or assume deletion did not run.
            return result with { CleanupWarning = (startedCleanup ? Tr("pending.shelfRemoveUnconfirmed") : Tr("pending.shelfNotRemovedShort")) + error.Message };
        }
    }

    private async Task RestoreShelfAddsAsync(P4WorkspaceRecord ws, P4ShelfTarget[] retained, int target,
        CancellationToken token)
    {
        foreach (var group in retained.GroupBy(f => f.File.FileType))
        foreach (var batch in group.Chunk(128))
        {
            using var verified = await VerifyShelfCopiesAsync(ws, batch, token).ConfigureAwait(false);
            var files = batch.Select(f => f.File).ToArray();
            await CheckSyncMappingsAsync(ws, batch.Select(f => new P4SyncFile(f.Path, f.File.HaveRevision,
                "add", 0, Depot: f.File.DepotPath)).ToArray(), token).ConfigureAwait(false);
            var existing = await FileStatusAsync(ws, files.Select(f => f.DepotPath).ToArray(), token).ConfigureAwait(false);
            if (existing.Any(f => !f.CanAdd || f.Locked)) throw new IOException(Tr("pending.localRegisterChanged"));
            await CheckPendingTargetAsync(ws, target, token).ConfigureAwait(false);
            await ReadOwnPendingFormAsync(ws, files[0].ChangeNumber, token).ConfigureAwait(false);
            await CheckShelfRecordsAsync(ws, files, token).ConfigureAwait(false);
            // add -f treats reserved characters as literal names. It does not write the
            // workspace file. Keep the verified read leases for the entire command.
            var rows = await WorkspaceCommandAsync(ws, ["add", "-f", "-t", group.Key, "-c", ChangeSpec(target)],
                batch.Select(f => LocalSpec(ws, f.Path, literal: true)).ToArray(), token).ConfigureAwait(false);
            var registered = rows.Where(r => Value(r, "action") == "add").Select(r => Value(r, "depotFile")).ToArray();
            if (registered.Length != files.Length || !registered.ToHashSet(StringComparer.Ordinal).SetEquals(files.Select(f => f.DepotPath)))
                throw new IOException(Tr("pending.addRegisterMismatch"));
        }
    }

    // New destinations are created only after the reviewed files still pass this same preflight.
    internal async Task VerifyUnshelvePlanAsync(P4WorkspaceRecord ws, P4ShelfTarget[] selected, int target,
        CancellationToken token, P4SharedShelf? shared = null)
    {
        if (selected.Length == 0 || selected.Any(f => f.Issue.Length != 0))
            throw new IOException(Tr("pending.selectFilesToUnshelve"));
        var files = selected.Select(f => f.File).ToArray();
        var fresh = await PreviewUnshelveCoreAsync(ws, files, target, token, shared).ConfigureAwait(false);
        if (!fresh.SequenceEqual(selected.Select(f => f.ReviewedContentHash == null ? f : f with { ReviewedContentHash = null })))
            throw new IOException(Tr("pending.localOrMappingChanged"));
    }

    internal async Task<ShelfCopyLease> VerifyShelfCopiesAsync(P4WorkspaceRecord ws, IReadOnlyList<P4ShelfTarget> copies,
        CancellationToken token)
    {
        var lease = new ShelfCopyLease();
        try
        {
            // FileShare.Read prevents normal concurrent writes/replacements on Windows, not on all platforms.
            if (!OperatingSystem.IsWindows()) throw new IOException(Tr("pending.cannotProtectCopy"));
            foreach (var copy in copies)
            {
                token.ThrowIfCancellationRequested();
                var file = copy.File;
                if (!file.IsShelved || file.ChangeNumber <= 0 || !IsDepotPath(file.DepotPath) || BaseFileType(file.FileType) == "symlink")
                    throw new IOException(Tr("pending.cannotSafelyReviewShelf", file.DepotPath));
                _ = WritableSpec(ws, copy.Path);
                if (file.IsRemoved)
                {
                    lease.Absent.Add(copy.Path);
                    continue;
                }
                if (string.IsNullOrWhiteSpace(file.ShelfDigest)) throw new IOException(Tr("pending.shelfMissingDigestPath", file.DepotPath));
                var local = lease.Open(copy.Path);
                var revision = new P4AssetRevision(file.DepotPath, file.HaveRevision, file.ChangeNumber);
                // Print in client format: the server digest uses archive bytes (e.g. LF instead of CRLF).
                // Allow zero-byte output, even for binary; it is still compared exactly.
                using var staged = await StageVersionsCoreAsync(
                    pair => PrintAsync(revision, ws.Root, pair, "shelf", true, token, ws.ToConnection()),
                    _ => Task.FromResult<string?>(null), token).ConfigureAwait(false);
                using var shelf = File.OpenRead(staged.LeftPath!);
                if (!await ShelfContentsMatchAsync(local, shelf, token).ConfigureAwait(false))
                    throw new IOException(Tr("pending.localShelfMismatch", file.DepotPath));
            }
            lease.CheckAbsentPaths();
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal static async Task<bool> ShelfContentsMatchAsync(Stream local, Stream shelf, CancellationToken token) =>
        local.Length == shelf.Length && (await SHA256.HashDataAsync(local, token).ConfigureAwait(false))
            .SequenceEqual(await SHA256.HashDataAsync(shelf, token).ConfigureAwait(false));

    internal sealed class ShelfCopyLease : IDisposable
    {
        private readonly List<FileStream> held = [];
        internal IReadOnlyList<FileStream> Held => held;
        internal List<string> Absent { get; } = [];

        internal FileStream Open(string path)
        {
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
            held.Add(file);
            return file;
        }

        internal void CheckAbsentPaths()
        {
            foreach (var path in Absent)
            {
                try { _ = File.GetAttributes(path); }
                catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { continue; }
                throw new IOException(Tr("pending.deletePathHasLocal", path));
            }
        }

        public void Dispose()
        {
            foreach (var file in held) file.Dispose();
        }
    }

    private sealed class ShelfRevertRecovery : IDisposable
    {
        private DirectoryInfo? directory;
        private bool preserve;
        internal string? DirectoryPath => directory?.FullName;

        internal async Task SaveAsync(P4WorkspaceRecord ws, ShelfCopyLease lease, CancellationToken token)
        {
            if (lease.Held.Count == 0) return;
            directory = Directory.CreateTempSubdirectory("HeronShelfRecovery-");
            foreach (var file in lease.Held)
            {
                var path = Path.Combine(directory.FullName, Path.GetRelativePath(ws.Root, file.Name));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await using var copy = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, true);
                file.Position = 0;
                await file.CopyToAsync(copy, token).ConfigureAwait(false);
            }
        }

        internal void Preserve() => preserve = true;

        public void Dispose()
        {
            if (preserve || directory == null) return;
            try { directory.Delete(recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static P4UnshelveResult VerifyUnshelveResult(P4ShelfTarget[] selected, int target,
        P4LocalFile[] actual, bool removeShelf)
    {
        var expected = selected.ToDictionary(f => f.File.DepotPath, StringComparer.Ordinal);
        if (actual.Length != expected.Count || actual.Select(f => f.Depot).Distinct(StringComparer.Ordinal).Count() != expected.Count ||
            actual.Any(f => !f.Open || f.Change != target || !expected.TryGetValue(f.Depot, out var item) ||
                !LocalPaths.Equals(f.Path, item.Path)))
            throw new IOException(Tr("pending.filesNotAllOnTarget"));
        var unresolved = actual.Count(f => f.Unresolved);
        if (actual.Any(f => expected[f.Depot].RestoreAdd &&
            (f.Action != "add" || !f.Exists || f.FileType != expected[f.Depot].File.FileType)))
            throw new IOException(Tr("pending.restoreAddMismatch"));
        if (!removeShelf) return new(unresolved);
        if (unresolved != 0)
            return new(unresolved, CleanupWarning: Tr("pending.unresolvedKeepShelf"));
        if (actual.Any(f => f.Action != expected[f.Depot].File.Action || f.Exists == expected[f.Depot].File.IsRemoved))
            return new(0, CleanupWarning: Tr("pending.unshelveStateMismatch"));
        return new(0);
    }
}
