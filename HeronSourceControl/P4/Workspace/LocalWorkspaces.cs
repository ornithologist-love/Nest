using HeronSourceControl.Perforce;

namespace HeronUAssetDiff;

public sealed partial class P4ChangelistSource
{
    // Query the signed-in user's clients directly. No project files or mapped engine paths are needed.
    public static Task<(string Server, P4WorkspaceRecord[] Workspaces)> LocalWorkspacesAsync(P4CallContext context, string? name,
        CancellationToken token) => LocalWorkspacesAsync(new(P4TransportEnvironment.Default), context, name, token);

    internal static async Task<(string Server, P4WorkspaceRecord[] Workspaces)> LocalWorkspacesAsync(
        P4WorkspaceQueries queries, P4CallContext context, string? name, CancellationToken token)
    {
        var identity = await queries.ReadConnectionAsync(context, token).ConfigureAwait(false);
        if (!identity.Success) throw new IOException($"p4 info: {identity.Detail}");
        var connection = identity.Value;
        var info = connection.Server;
        var user = connection.Context.User;
        if (string.IsNullOrWhiteSpace(user)) throw new IOException(Tr("workspace.noUser"));
        var port = connection.Context.Port ?? "";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(WorkspaceTimeout);
        P4Query<IReadOnlyList<P4ClientRecord>> result;
        try
        {
            result = await queries.ListClientsAsync(connection, name, user, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new P4ConnectionException(Tr("common.timeout", WorkspaceTimeout.TotalSeconds));
        }
        if (!result.Success) throw new IOException($"p4 clients: {result.Detail}");
        var local = new List<P4WorkspaceRecord>();
        foreach (var row in result.Value)
        {
            var client = row.Name;
            var host = row.Host;
            var root = row.Root;
            if (client.Length == 0 || name != null && client != name) continue;
            if (host.Length > 0 && !host.Equals(info.ClientHost, StringComparison.OrdinalIgnoreCase)) continue;
            if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root)) continue;
            local.Add(new(client, row.Owner, host, root, row.Stream,
                P4Port: port, P4User: user, IsDefault: context.Port == null && client == info.ClientName));
        }
        // P4PORT can be a proxy. Keep the selected route for commands but use the
        // address returned by p4 info to identify clients behind several proxies.
        return (connection.ServerIdentity.Trim().ToLowerInvariant(),
            [.. local.OrderByDescending(w => w.IsDefault).ThenBy(w => w.Name, StringComparer.OrdinalIgnoreCase)]);
    }
}
