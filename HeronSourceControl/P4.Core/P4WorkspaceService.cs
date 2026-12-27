using System.Globalization;
using Heron.Perforce;

namespace HeronUAssetDiff;

/// <summary>
///     通用 P4 工作区元数据（不依赖任何产品宿主模块），供桌面端与无头业务（如分目录拉取、变更查询）共用。
/// </summary>
public sealed record P4WorkspaceRecord(
    string Name,
    string Owner,
    string Host,
    string Root,
    string Stream,
    string P4Port = "",
    string P4User = "",
    bool IsDefault = false)
{
    public P4WorkspaceConnection ToConnection() =>
        new(Name,
            string.IsNullOrWhiteSpace(P4Port) ? null : P4Port,
            string.IsNullOrWhiteSpace(P4User) ? (string.IsNullOrWhiteSpace(Owner) ? null : Owner) : P4User);

    public P4CallContext ToCallContext(string? workingDirectory = null)
    {
        var dir = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
            ? workingDirectory
            : (Directory.Exists(Root) ? Root : Environment.CurrentDirectory);
        var user = string.IsNullOrWhiteSpace(P4User) ? Owner : P4User;
        return P4CallContext.ForConnection(Name, dir, user, P4Port);
    }
}

/// <summary>P4 client spec 中的单条 View 映射（含排除行 <c>-//...</c>）。</summary>
public sealed record P4ClientViewEntry(string DepotSpec, string ClientSpec, bool IsExclusion);

/// <summary>P4 Stream 结构化定义（等价 <c>p4 stream -o</c>），供分目录拉取/路径规划消费。</summary>
public sealed record P4StreamSpec(
    string Stream,
    string Name,
    string Parent,
    string Type,
    IReadOnlyList<string> Paths,
    IReadOnlyList<string> Remapped,
    IReadOnlyList<string> Ignored)
{
    public static P4StreamSpec FromFields(string stream, IReadOnlyDictionary<string, string> fields)
    {
        static string Field(IReadOnlyDictionary<string, string> map, string key) =>
            map.TryGetValue(key, out var value) ? value : "";

        return new P4StreamSpec(
            string.IsNullOrWhiteSpace(Field(fields, "Stream")) ? stream : Field(fields, "Stream"),
            Field(fields, "Name"),
            Field(fields, "Parent"),
            Field(fields, "Type"),
            ReadIndexedFields(fields, "Paths"),
            ReadIndexedFields(fields, "Remapped"),
            ReadIndexedFields(fields, "Ignored"));
    }

    internal static IReadOnlyList<string> ReadIndexedFields(IReadOnlyDictionary<string, string> fields, string prefix)
    {
        var entries = new List<(int Index, string Value)>();
        foreach (var pair in fields)
        {
            if (!pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var suffix = pair.Key[prefix.Length..];
            if (!int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var index)) continue;
            if (!string.IsNullOrWhiteSpace(pair.Value)) entries.Add((index, pair.Value.Trim()));
        }
        return entries.OrderBy(item => item.Index).Select(item => item.Value).ToArray();
    }
}

/// <summary>工作区目录提供者抽象：产品宿主可注入本地缓存（如 QuickLaunch），独立运行时默认直查 P4。</summary>
public interface IP4WorkspaceCatalog
{
    IReadOnlyList<P4WorkspaceRecord> LoadCached();
    Task<IReadOnlyList<P4WorkspaceRecord>> DiscoverAsync(CancellationToken token = default);
}

/// <summary>
///     无头 P4 工作区与 Stream 能力服务：发现本机工作区、读取 Stream/Client View 映射、
///     解析本地路径并按目录范围预览/执行 sync。
/// </summary>
public sealed class P4WorkspaceService
{
    private readonly IP4Transport _transport;

    public P4WorkspaceService(IP4Transport? transport = null)
    {
        _transport = transport ?? P4TransportEnvironment.Default;
    }

    /// <summary>按当前环境或显式连接发现本机存在根目录的 P4 工作区。</summary>
    public async Task<(string Server, IReadOnlyList<P4WorkspaceRecord> Workspaces)> DiscoverLocalWorkspacesAsync(
        P4CallContext? context = null,
        string? nameFilter = null,
        CancellationToken token = default)
    {
        var effective = context ?? P4CallContext.ForEnvironment();
        var (server, found) = await P4ChangelistSource.LocalWorkspacesAsync(effective, nameFilter, token).ConfigureAwait(false);
        return (server, found);
    }

    /// <summary>聚合当前环境与 P4V 已保存连接下的全部本机工作区（按 server/user/client 去重）。</summary>
    public async Task<IReadOnlyList<P4WorkspaceRecord>> DiscoverAllLocalWorkspacesAsync(CancellationToken token = default)
    {
        var byKey = new Dictionary<(string Server, string User, string Client), P4WorkspaceRecord>();
        var env = P4CallContext.ForEnvironment();

        async Task CollectAsync(P4CallContext ctx)
        {
            try
            {
                var (server, found) = await P4ChangelistSource.LocalWorkspacesAsync(ctx, null, token).ConfigureAwait(false);
                foreach (var ws in found)
                {
                    var user = string.IsNullOrWhiteSpace(ws.P4User) ? ws.Owner : ws.P4User;
                    byKey.TryAdd((server, user, ws.Name), ws);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { }
        }

        await CollectAsync(env).ConfigureAwait(false);
        var saved = P4Installation.ReadSavedConnections()
            .Where(c => !byKey.Values.Any(w =>
                string.Equals(w.P4Port, c.Port, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(string.IsNullOrWhiteSpace(w.P4User) ? w.Owner : w.P4User, c.User, StringComparison.Ordinal)))
            .ToArray();
        if (saved.Length > 0)
        {
            await Task.WhenAll(saved.Select(c =>
                CollectAsync(P4CallContext.ForConnection(null, env.WorkingDirectory, c.User, c.Port)))).ConfigureAwait(false);
        }

        return byKey.Values
            .OrderByDescending(w => w.IsDefault)
            .ThenBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>读取指定工作区的完整 client spec（含 Root、Stream、View0..N）。</summary>
    public Task<P4Query<P4ClientSpecRecord>> ReadClientSpecAsync(P4WorkspaceRecord workspace, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return _transport.ReadClientSpec(workspace.ToCallContext(), workspace.Name, token);
    }

    /// <summary>解析工作区 client spec 中的 View 映射条目。</summary>
    public async Task<P4Query<IReadOnlyList<P4ClientViewEntry>>> ReadClientViewAsync(
        P4WorkspaceRecord workspace,
        CancellationToken token = default)
    {
        var spec = await ReadClientSpecAsync(workspace, token).ConfigureAwait(false);
        if (!spec.Success) return P4Query<IReadOnlyList<P4ClientViewEntry>>.Fail(spec.Kind, spec.Detail);
        return P4Query<IReadOnlyList<P4ClientViewEntry>>.Ok(ParseViewEntries(spec.Value.Fields));
    }

    /// <summary>读取指定 Stream（默认取工作区绑定的 Stream）的结构化定义。</summary>
    public async Task<P4Query<P4StreamSpec>> ReadStreamSpecAsync(
        P4WorkspaceRecord workspace,
        string? stream = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var targetStream = string.IsNullOrWhiteSpace(stream) ? workspace.Stream : stream;
        if (string.IsNullOrWhiteSpace(targetStream))
            return P4Query<P4StreamSpec>.Fail(P4FailureKind.NotMapped, $"工作区 {workspace.Name} 未绑定 Stream。");

        var query = await _transport.ReadStreamSpec(workspace.ToCallContext(), targetStream, token).ConfigureAwait(false);
        if (!query.Success) return P4Query<P4StreamSpec>.Fail(query.Kind, query.Detail);
        return P4Query<P4StreamSpec>.Ok(P4StreamSpec.FromFields(targetStream, query.Value));
    }

    /// <summary>按 depot 路径前缀列出 Stream 列表。</summary>
    public Task<P4Query<IReadOnlyList<IReadOnlyDictionary<string, string>>>> ListStreamsAsync(
        P4WorkspaceRecord workspace,
        string depotPathPattern,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(depotPathPattern);
        return _transport.Streams(workspace.ToCallContext(), depotPathPattern, token);
    }

    /// <summary>批量解析 depot/client/local 路径映射（<c>p4 where</c>）。</summary>
    public Task<P4Query<IReadOnlyList<P4Mapping>>> ResolvePathsAsync(
        P4WorkspaceRecord workspace,
        IReadOnlyList<string> fileSpecs,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return _transport.Where(workspace.ToCallContext(), fileSpecs, token);
    }

    /// <summary>列出工作区 Client View 映射下的直接子目录（<c>p4 dirs -C</c>）。</summary>
    public Task<P4Query<IReadOnlyList<string>>> ListMappedDirectoriesAsync(
        P4WorkspaceRecord workspace,
        string parentClientRelativePath = "",
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var normalized = parentClientRelativePath.Replace('\\', '/').Trim('/');
        var dirSpec = normalized.Length == 0 ? $"//{workspace.Name}/*" : $"//{workspace.Name}/{normalized}/*";
        return _transport.Dirs(workspace.ToCallContext(), dirSpec, token, clientMappedOnly: true);
    }

    /// <summary>按目录/路径规则预估同步文件数与字节量（<c>p4 sync -n</c>）。</summary>
    public Task<P4Query<P4SyncEstimate>> PreviewSyncAsync(
        P4WorkspaceRecord workspace,
        string fileSpec,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return _transport.PreviewSync(workspace.ToCallContext(), fileSpec, token);
    }

    /// <summary>按多个目录/路径规则执行同步（适用于分目录拉取）。</summary>
    public Task<P4Outcome> SyncDirectoriesAsync(
        P4WorkspaceRecord workspace,
        IReadOnlyList<string> fileSpecs,
        P4SyncMode mode = P4SyncMode.Normal,
        int? parallelThreads = null,
        Action<string>? onInfoLine = null,
        Action<string>? onFileCompleted = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var request = new P4SyncRequest(workspace.ToCallContext(), fileSpecs, mode)
        {
            ParallelThreads = parallelThreads,
            OnInfoLine = onInfoLine,
            OnFileCompleted = onFileCompleted
        };
        return _transport.Sync(request, token);
    }

    public static IReadOnlyList<P4ClientViewEntry> ParseViewEntries(IReadOnlyDictionary<string, string> fields)
    {
        var rawLines = P4StreamSpec.ReadIndexedFields(fields, "View");
        var result = new List<P4ClientViewEntry>(rawLines.Count);
        foreach (var line in rawLines)
        {
            var (left, right) = SplitViewPair(line);
            if (left.Length == 0 || right.Length == 0) continue;
            var isExclusion = left.StartsWith('-');
            var depot = isExclusion ? left[1..] : left;
            result.Add(new P4ClientViewEntry(depot, right, isExclusion));
        }
        return result;
    }

    private static (string Left, string Right) SplitViewPair(string line)
    {
        var tokens = new List<string>(2);
        var i = 0;
        while (i < line.Length && tokens.Count < 2)
        {
            while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
            if (i >= line.Length) break;
            if (line[i] == '"')
            {
                i++;
                var start = i;
                while (i < line.Length && line[i] != '"') i++;
                tokens.Add(line[start..i]);
                if (i < line.Length) i++;
            }
            else
            {
                var start = i;
                while (i < line.Length && !char.IsWhiteSpace(line[i])) i++;
                tokens.Add(line[start..i]);
            }
        }
        return tokens.Count == 2 ? (tokens[0], tokens[1]) : ("", "");
    }
}
