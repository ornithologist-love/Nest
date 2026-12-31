namespace HeronUAssetDiff;

public sealed partial class P4ChangelistSource
{
    // Shelving files from default needs a numbered changelist. Native submit
    // does not use this helper or move files before opening P4V.
    private static async Task<int> CreateShelfChangeAsync(P4WorkspaceRecord ws,
        P4PendingService pending, IReadOnlyList<P4LocalFile> files, string description, CancellationToken token)
    {
        await CheckOpenedAsync(ws, files, token, checkDisk: true).ConfigureAwait(false);
        var paths = files.Select(f => f.Depot).ToHashSet(StringComparer.Ordinal);
        if (paths.Count != files.Count) throw new IOException(Tr("submit.duplicatePaths"));
        if (string.IsNullOrWhiteSpace(description)) throw new ArgumentException(Tr("submit.needNewDescription"));
        var created = await P4ChangelistCommands.CreateAsync(ws, description.Trim(), token).ConfigureAwait(false);
        if (!created.Success) throw new IOException(created.Message);
        var moved = await P4ChangelistCommands.MoveFilesAsync(ws, created.ChangeNumber, paths.ToArray(), token)
            .ConfigureAwait(false);
        if (!moved.Success) throw new IOException(Tr("submit.createdCheckMove", created.ChangeNumber, moved.Message));
        var snapshot = await pending.LoadPendingAsync(ws, token).ConfigureAwait(false);
        var change = snapshot.Changelists.SingleOrDefault(c => c.Number == created.ChangeNumber);
        if (change == null || !paths.SetEquals(change.Files.Select(f => f.DepotPath)))
            throw new IOException(Tr("submit.shelfFilesMismatch", ChangeSpec(created.ChangeNumber)));
        return created.ChangeNumber;
    }
}
