using Heron.Perforce;

namespace HeronUAssetDiff;

public sealed partial class P4ChangelistSource
{
    // Query the signed-in user's clients directly. No project files or mapped engine paths are needed.
    public static async Task<(string Server, P4WorkspaceRecord[] Workspaces)> LocalWorkspacesAsync(P4CallContext context, string? name,
        CancellationToken token)
    {
        var transport = P4TransportEnvironment.Default;
        var facts = await transport.GetServerFacts(context, token).ConfigureAwait(false);
        if (!facts.Success) throw new IOException($"p4 info: {facts.Detail}");
        var info = facts.Value;
        var user = context.User ?? info.UserName;
        if (string.IsNullOrWhiteSpace(user)) throw new IOException("P4 未返回当前用户名。");
        var port = context.Port;
        if (string.IsNullOrWhiteSpace(port))
        {
            var setting = await transport.ReadSetting("P4PORT", token).ConfigureAwait(false);
            port = setting.Success ? setting.Value : "";
            if (string.IsNullOrWhiteSpace(port))
                port = string.IsNullOrWhiteSpace(info.ProxyAddress) ? info.ServerAddress : info.ProxyAddress;
        }

        var args = new List<string> { "-ztag", "-Mj", "clients", "-u", user };
        if (name != null) args.AddRange(["-e", name]);
        var result = await RunAsync(context.WorkingDirectory, args, WorkspaceTimeout, token,
            connection: new("", port, user)).ConfigureAwait(false);
        var records = ReadTagged(result.Output);
        ThrowIfFailed(result, records);
        var local = new List<P4WorkspaceRecord>();
        foreach (var row in records)
        {
            var client = Value(row, "client");
            var host = Value(row, "Host");
            var root = Value(row, "Root");
            if (client.Length == 0 || name != null && client != name) continue;
            if (host.Length > 0 && !host.Equals(info.ClientHost, StringComparison.OrdinalIgnoreCase)) continue;
            if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root)) continue;
            local.Add(new(client, Value(row, "Owner"), host, root, Value(row, "Stream"),
                P4Port: port, P4User: user, IsDefault: context.Port == null && client == info.ClientName));
        }
        // P4PORT can be a proxy. Keep the selected route for commands but use the
        // address returned by p4 info to identify clients behind several proxies.
        var server = string.IsNullOrWhiteSpace(info.ServerAddress) ? port : info.ServerAddress;
        return (server.Trim().ToLowerInvariant(),
            [.. local.OrderByDescending(w => w.IsDefault).ThenBy(w => w.Name, StringComparer.OrdinalIgnoreCase)]);
    }
}
