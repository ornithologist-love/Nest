namespace HeronUAssetDiff;

public sealed partial class P4ChangelistSource
{
    internal static bool OwnsChange(P4WorkspaceRecord ws, PendingChangelistItem change) =>
        !change.IsDefault && change.User.Length > 0 &&
        change.User == (string.IsNullOrWhiteSpace(ws.P4User) ? ws.Owner : ws.P4User);

    private static async Task<Dictionary<string, string>> ReadOwnPendingFormAsync(P4WorkspaceRecord ws,
        int number, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(number);
        var id = ChangeSpec(number);
        var result = await RunAsync(ws.Root, ["-ztag", "-Mj", "change", "-o", id], QueryTimeout, token,
            connection: ws.ToConnection()).ConfigureAwait(false);
        var rows = ReadTagged(result.Output);
        ThrowIfFailed(result, rows);
        var form = rows.SingleOrDefault(row => Value(row, "Change") == id);
        var user = string.IsNullOrWhiteSpace(ws.P4User) ? ws.Owner : ws.P4User;
        if (form == null || Value(form, "Status") != "pending" || Value(form, "Client") != ws.Name ||
            string.IsNullOrWhiteSpace(user) || Value(form, "User") != user)
            throw new IOException(Tr("pending.clChangedOrNotOwned", id));
        return form;
    }

    internal static async Task CheckPendingTargetAsync(P4WorkspaceRecord ws, int change, CancellationToken token)
    {
        if (change != 0) await ReadOwnPendingFormAsync(ws, change, token).ConfigureAwait(false);
    }

    internal static async Task DeleteEmptyChangeAsync(P4WorkspaceRecord ws, PendingChangelistItem expected,
        CancellationToken token)
    {
        if (!OwnsChange(ws, expected) || expected.Files.Count != 0 || expected.HasShelf)
            throw new InvalidOperationException(Tr("pending.deleteEmptyOwnClOnly"));
        var form = await ReadOwnPendingFormAsync(ws, expected.Number, token).ConfigureAwait(false);
        if (form.Keys.Any(k => k.StartsWith("Files", StringComparison.Ordinal) || k.StartsWith("Jobs", StringComparison.Ordinal)
            || k.StartsWith("Stream", StringComparison.Ordinal)) ||
            Value(form, "Description").ReplaceLineEndings("\n").Trim() != expected.Description.ReplaceLineEndings("\n").Trim())
            throw new IOException(Tr("pending.pendingClChanged"));

        // The server also enforces emptiness (including shelves) at the instant of deletion.
        var result = await RunAsync(ws.Root, ["-ztag", "-Mj", "change", "-d", ChangeSpec(expected.Number)],
            QueryTimeout, token, connection: ws.ToConnection()).ConfigureAwait(false);
        ThrowIfFailed(result, ReadTagged(result.Output));
    }
}
