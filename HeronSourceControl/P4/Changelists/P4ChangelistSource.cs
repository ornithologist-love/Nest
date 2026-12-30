using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace HeronUAssetDiff;

public sealed record P4AssetRevision(string DepotPath, int Revision, int ShelvedChange = 0)
{
    public string Spec => ShelvedChange > 0
        ? FormattableString.Invariant($"{DepotPath}@={ShelvedChange}")
        : FormattableString.Invariant($"{DepotPath}#{Revision}");
}

public sealed record P4WorkspaceConnection(string Client, string? Port, string? User)
{
    public string? Charset { get; init; }
}

public sealed record P4DefaultWorkspace(string Root, P4WorkspaceConnection Connection);

public sealed class P4ConnectionException(string message) : IOException(message)
{
    internal P4LoginProblem LoginProblem { get; init; }
}

public sealed record P4ChangelistAsset(int Change, string DepotPath, string Action,
    P4AssetRevision? Left, P4AssetRevision? Right, string WorkspaceDirectory)
{
    public P4WorkspaceConnection? Connection { get; init; }
    public bool UsesLocalRight { get; init; }
    // A submitted delete has its own depot revision even though it has no right-hand content.
    internal P4AssetRevision? SubmittedVersion { get; init; }
    internal bool IsText { get; init; }
    internal bool IsImage => !IsText && P4ChangelistSource.IsImagePath(DepotPath);
}

public sealed record P4SubmittedChangelist(int Number, string Description, IReadOnlyList<P4ChangelistAsset> Assets)
{
    public string? SubmittedBy { get; init; }
    public string? Warning { get; init; }
    public P4WorkspaceConnection? Connection { get; init; }
    public bool IsPending { get; init; }
}

public sealed record P4ResolvedFileChangelist(int ChangeNumber, string DepotPath, string WorkspaceRoot, P4WorkspaceConnection Connection);

public sealed class P4StagedAssetPair(string? leftPath, string? rightPath, Action release) : IDisposable
{
    private Action? releaseFiles = release;
    public string? LeftPath { get; } = leftPath;
    public string? RightPath { get; } = rightPath;

    public void Dispose() => Interlocked.Exchange(ref releaseFiles, null)?.Invoke();
}

public sealed partial class P4ChangelistSource : IDisposable
{
    private static readonly TimeSpan WorkspaceTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan PrintTimeout = TimeSpan.FromMinutes(3);
    private static readonly Encoding Utf8 = new UTF8Encoding(false);
    private readonly object gate = new();
    private readonly CancellationTokenSource lifetime = new();
    private DirectoryInfo? tempRoot;
    private bool disposed;
    private int activeStages;

    public async Task<P4DefaultWorkspace?> ReadDefaultWorkspaceAsync(CancellationToken cancellationToken) =>
        await ReadWorkspaceInDirectoryAsync(Directory.GetCurrentDirectory(), cancellationToken).ConfigureAwait(false);

    // P4V's native Diff against Have does not launch an external process for add/delete.
    // %D remains available even when the workspace file has already been deleted.
    internal async Task<IReadOnlyList<P4ResolvedFileChangelist>> ResolveSelectionAsync(string workspace,
        P4WorkspaceConnection connection, string[] files, CancellationToken cancellationToken)
    {
        using var operation = BeginOperation(cancellationToken);
        var specs = files.Distinct(StringComparer.Ordinal).ToArray();
        if (specs.Length == 0 || specs.Any(spec => !IsFileSpec(spec)))
            throw new ArgumentException(Tr("changelists.selectFilesInP4V"));
        var result = await RunWithPathsAsync(workspace, ["-ztag", "-Mj", "fstat", "-T",
            "depotFile,action,change,headChange,headType,type"], specs,
            QueryTimeout, operation.Token, connection).ConfigureAwait(false);
        var records = ReadTagged(result.Output);
        ThrowIfFailed(result, records);
        var selected = new List<P4ResolvedFileChangelist>();
        foreach (var record in records)
        {
            var path = Value(record, "depotFile");
            if (!IsDepotPath(path)) continue;
            var pending = Value(record, "action").Length > 0;
            var type = BaseFileType(Value(record, pending ? "type" : "headType"));
            if (type == "symlink" || !IsUnrealPath(path) && !IsTextFileType(type) && !IsImagePath(path)) continue;
            var number = Value(record, pending ? "change" : "headChange");
            if (!TryRevision(number, out var change) && !(pending && number is "default" or "0")) continue;
            selected.Add(new(change, path, workspace, connection));
        }
        if (selected.Count == 0) throw new IOException(Tr("changelists.noComparableSelected"));
        return selected;

        static bool IsFileSpec(string spec)
        {
            var hash = spec.LastIndexOf('#');
            if (hash >= 0)
            {
                if (!TryRevision(spec[(hash + 1)..], out _)) return false;
                spec = spec[..hash];
            }
            return IsDepotPath(spec) || (Path.IsPathFullyQualified(spec) && !spec.StartsWith("//", StringComparison.Ordinal)
                && !spec.Any(char.IsControl) && spec.IndexOfAny(['*', '?', '#', '@']) < 0
                && !spec.Contains("...", StringComparison.Ordinal) && !Directory.Exists(spec));
        }
    }

    public async Task<P4DefaultWorkspace?> ReadWorkspaceInDirectoryAsync(string directory, CancellationToken cancellationToken)
    {
        using var operation = BeginOperation(cancellationToken);
        var token = operation.Token;
        var cwd = Directory.Exists(directory) ? directory : Directory.GetCurrentDirectory();
        var result = await RunAsync(cwd, ["-ztag", "-Mj", "info"], WorkspaceTimeout, token).ConfigureAwait(false);
        var records = ReadTagged(result.Output);
        ThrowIfFailed(result, records);
        var info = records.FirstOrDefault(record => record.ContainsKey("clientName"));
        if (info == null) return null;

        var client = Value(info, "clientName");
        var root = Value(info, "clientRoot");
        if (string.IsNullOrWhiteSpace(client) || !Path.IsPathFullyQualified(root) || !Directory.Exists(root))
            return null;

        // Preserve the endpoint selected by P4CONFIG before commands change to the workspace root.
        var configured = await RunAsync(cwd, ["set", "-q", "P4PORT"], WorkspaceTimeout, token).ConfigureAwait(false);
        const string prefix = "P4PORT=";
        var setting = configured.Output.Trim();
        var port = configured.ExitCode == 0 && setting.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? setting[prefix.Length..].Trim() : "";
        if (port.Length == 0) port = Value(info, "proxyAddress");
        if (port.Length == 0) port = Value(info, "serverAddress");
        return new(root, new(client, port, Value(info, "userName")));
    }

    public async Task<P4SubmittedChangelist> ReadAsync(int change, string? workspaceDirectory,
        CancellationToken cancellationToken, P4WorkspaceConnection? connection = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(change);
        var workspace = Path.GetFullPath(string.IsNullOrWhiteSpace(workspaceDirectory)
            ? Directory.GetCurrentDirectory() : workspaceDirectory);
        if (!Directory.Exists(workspace)) throw new DirectoryNotFoundException(Tr("changelists.workspaceMissing", workspace));

        using var operation = BeginOperation(cancellationToken);
        var token = operation.Token;
        if (change == 0)
            return await ReadDefaultPendingAsync(workspace, token, connection).ConfigureAwait(false);

        var requested = change;
        var description = await ReadDescriptionAsync(workspace, connection, requested, token).ConfigureAwait(false);
        var number = Value(description, "change");
        change = int.Parse(number, CultureInfo.InvariantCulture);

        var status = Value(description, "status");
        var files = ReadFiles(description);
        var submittedBy = Value(description, "user").Trim();

        if (status == "pending")
        {
            var pendingAssets = new List<P4ChangelistAsset>();
            var ownerClient = Value(description, "client");
            var sameClient = connection == null || string.Equals(connection.Client, ownerClient, StringComparison.Ordinal);
            var hasShelf = description.ContainsKey("shelved");
            if (!sameClient && !hasShelf)
                throw new InvalidOperationException(Tr("changelists.otherWorkspaceNoShelf", change));
            if (connection != null && hasShelf && (files.Count == 0 || !sameClient))
            {
                var shelf = await ReadShelfFilesAsync(change, workspace, connection, token).ConfigureAwait(false);
                pendingAssets.AddRange(shelf.Where(CanPreview).Where(file => file.IsAdded || file.HaveRevision > 0)
                    .Select(file => CreatePreviewAsset(file, workspace, connection)));
                files = [];
            }
            foreach (var file in files)
            {
                var depotPath = file.Revision.DepotPath;
                var before = file.Action is "add" or "branch" or "move/add"
                    ? null
                    : file.Revision.Revision > 0 ? file.Revision : null;
                var usesLocalRight = file.Action is not ("delete" or "move/delete");
                if (before != null || usesLocalRight)
                {
                    pendingAssets.Add(new(change, depotPath, file.Action, before, Right: null, workspace)
                    {
                        Connection = connection,
                        UsesLocalRight = usesLocalRight,
                        IsText = file.IsText,
                    });
                }
            }

            return new(change, Value(description, "desc").TrimEnd(), pendingAssets)
            {
                SubmittedBy = submittedBy.Length == 0 ? null : submittedBy,
                Connection = connection,
                IsPending = true,
            };
        }

        if (status != "submitted")
            throw new InvalidOperationException(Tr("changelists.badStatus", change, status));

        var moves = await FindMovesAsync(workspace, number, files, token, connection).ConfigureAwait(false);
        var matchedSources = moves.Values.Select(file => file.Revision.DepotPath).ToHashSet(StringComparer.Ordinal);
        var assets = new List<P4ChangelistAsset>();
        foreach (var file in files)
        {
            var revision = file.Revision;
            if (matchedSources.Contains(revision.DepotPath)) continue;
            var source = moves.GetValueOrDefault(revision.DepotPath);
            var before = Previous(file, source);
            var after = file.Action is "delete" or "move/delete" ? null : revision;
            if (before != null || after != null)
                assets.Add(new(change, revision.DepotPath, file.Action, before, after, workspace)
                { Connection = connection, IsText = file.IsText, SubmittedVersion = revision });
        }

        string? warning = requested != change ? Tr("common.submittedAs", requested, change) : null;
        if (files.Count(file => file.Action is "move/add" or "move/delete") > moves.Count * 2)
            warning += Tr("changelists.unpairedMoves");
        return new(change, Value(description, "desc").TrimEnd(), assets)
        {
            SubmittedBy = submittedBy.Length == 0 ? null : submittedBy,
            Connection = connection,
            Warning = warning,
        };
    }

    private async Task<P4SubmittedChangelist> ReadDefaultPendingAsync(string workspace, CancellationToken token,
        P4WorkspaceConnection? connection)
    {
        var result = await RunAsync(workspace, ["-ztag", "-Mj", "opened", "-c", "default"], QueryTimeout, token, connection: connection)
            .ConfigureAwait(false);
        var records = ReadTagged(result.Output);
        ThrowIfFailed(result, records);
        var opened = new List<(string DepotPath, string Action, int HaveRev, bool IsText)>();
        string? owner = null;
        foreach (var rec in records)
        {
            var depotPath = Value(rec, "depotFile");
            if (!IsDepotPath(depotPath)) continue;
            owner ??= Value(rec, "user").Trim();
            var fileType = BaseFileType(Value(rec, "type"));
            var isUnreal = IsUnrealPath(depotPath);
            var isText = !isUnreal && IsTextFileType(fileType);
            if (fileType == "symlink" || (!isText && !isUnreal && !IsImagePath(depotPath))) continue;
            var action = Value(rec, "action");
            _ = TryRevision(Value(rec, "haveRev"), out var haveRev);
            opened.Add((depotPath, action, haveRev, isText));
        }

        var assets = new List<P4ChangelistAsset>();
        foreach (var item in opened)
        {
            var before = item.Action is "add" or "branch" or "move/add" || item.HaveRev <= 0
                ? null
                : new P4AssetRevision(item.DepotPath, item.HaveRev);
            var usesLocalRight = item.Action is not ("delete" or "move/delete");
            if (before != null || usesLocalRight)
            {
                assets.Add(new(0, item.DepotPath, item.Action, before, Right: null, workspace)
                {
                    Connection = connection,
                    UsesLocalRight = usesLocalRight,
                    IsText = item.IsText,
                });
            }
        }
        return new(0, Tr("changelists.defaultPendingList"), assets)
        {
            SubmittedBy = string.IsNullOrEmpty(owner) ? connection?.User : owner,
            Connection = connection,
            IsPending = true,
        };
    }

    internal async Task<IReadOnlyList<PendingFileItem>> ReadShelfFilesAsync(
        int change, string workspace, P4WorkspaceConnection connection, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(change);
        using var operation = BeginOperation(cancellationToken);
        var number = change.ToString(CultureInfo.InvariantCulture);
        var result = await RunAsync(workspace, ["-ztag", "-Mj", "describe", "-S", "-s", number],
            QueryTimeout, operation.Token, connection: connection).ConfigureAwait(false);
        var records = ReadTagged(result.Output);
        ThrowIfFailed(result, records);
        var description = records.SingleOrDefault(record => Value(record, "change") == number)
            ?? throw new IOException(Tr("changelists.shelfMissing", change));
        var files = new List<PendingFileItem>();
        for (var i = 0; description.TryGetValue($"depotFile{i}", out var path); i++)
        {
            if (!IsDepotPath(path)) continue;
            _ = TryRevision(Value(description, $"rev{i}"), out var rev);
            files.Add(new(change, path, Value(description, $"action{i}"), rev,
                Value(description, $"type{i}"), Value(description, "user"), IsShelved: true)
                { ShelfDigest = Value(description, $"digest{i}") });
        }
        return files.OrderBy(f => f.DepotPath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.DepotPath, StringComparer.Ordinal).ToArray();
    }

    internal static bool CanPreview(PendingFileItem file)
    {
        var type = BaseFileType(file.FileType);
        return IsDepotPath(file.DepotPath) && type != "symlink" &&
            (IsUnrealPath(file.DepotPath) || IsImagePath(file.DepotPath) || IsTextFileType(type));
    }

    internal static P4ChangelistAsset CreatePreviewAsset(PendingFileItem file, string workspace, P4WorkspaceConnection connection)
    {
        if (!CanPreview(file))
            throw new NotSupportedException(Tr("changelists.supportedTypes"));
        if (!file.IsAdded && file.HaveRevision <= 0)
            throw new IOException(Tr("changelists.noBaseRevision"));
        if (file.IsShelved && file.ChangeNumber <= 0)
            throw new IOException(Tr("changelists.shelfNeedsNumber"));

        // describe -S reports the shelved file's base revision, not a submitted successor.
        var before = file.IsAdded ? null : new P4AssetRevision(file.DepotPath, file.HaveRevision);
        var right = file.IsShelved && !file.IsRemoved
            ? new P4AssetRevision(file.DepotPath, file.HaveRevision, file.ChangeNumber) : null;
        return new(file.ChangeNumber, file.DepotPath, file.Action, before, right, workspace)
        {
            Connection = connection,
            UsesLocalRight = !file.IsShelved && !file.IsRemoved,
            IsText = !IsUnrealPath(file.DepotPath) && IsTextFileType(BaseFileType(file.FileType)),
        };
    }

    private static async Task<string?> ResolvePendingRightAsync(string depotPath, string workspace,
        P4WorkspaceConnection? connection, CancellationToken token)
    {
        if (!IsDepotPath(depotPath)) throw new ArgumentException(Tr("changelists.invalidDepotPath"));
        var result = await RunWithPathsAsync(workspace, ["-ztag", "-Mj", "where"], [depotPath],
            QueryTimeout, token, connection).ConfigureAwait(false);
        var records = ReadTagged(result.Output);
        ThrowIfFailed(result, records);
        string? local = null;
        foreach (var record in records)
        {
            if (record.ContainsKey("unmap") ||
                !StringComparer.Ordinal.Equals(Value(record, "depotFile"), depotPath))
                continue;
            var path = Value(record, "path");
            if (Path.IsPathFullyQualified(path)) local = path;
        }
        return ResolveExistingLocalPath(local) ?? throw new IOException(Tr("changelists.workspaceFileMissing", depotPath));
    }

    public async Task<P4StagedAssetPair> StageAsync(P4ChangelistAsset asset, CancellationToken cancellationToken)
    {
        ValidateRevision(asset.Left, asset.IsText, asset.IsImage);
        ValidateRevision(asset.Right, asset.IsText, asset.IsImage);
        if (asset.Left == null && asset.Right == null && !asset.UsesLocalRight)
            throw new ArgumentException(Tr("changelists.noComparableRevision"), nameof(asset));

        using var operation = BeginOperation(cancellationToken);
        var token = operation.Token;
        token.ThrowIfCancellationRequested();
        if (asset.IsText && asset.Left is { ShelvedChange: 0 } before)
            await ValidateTextPredecessorAsync(before, asset.WorkspaceDirectory, asset.Connection, token).ConfigureAwait(false);
        return await StageVersionsCoreAsync(
            pair => PrintAsync(asset.Left, asset.WorkspaceDirectory, pair, "left", asset.IsText, token, asset.Connection),
            pair => asset.Right != null
                ? PrintAsync(asset.Right, asset.WorkspaceDirectory, pair, "right", asset.IsText, token, asset.Connection)
                : asset.UsesLocalRight ? ResolvePendingRightAsync(asset.DepotPath, asset.WorkspaceDirectory, asset.Connection, token)
                    : Task.FromResult<string?>(null), token).ConfigureAwait(false);
    }

    private async Task<P4StagedAssetPair> StageVersionsCoreAsync(Func<DirectoryInfo, Task<string?>> loadLeft,
        Func<DirectoryInfo, Task<string?>> loadRight, CancellationToken token)
    {
        DirectoryInfo pair;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            tempRoot ??= CreateStagingRoot();
            pair = tempRoot.CreateSubdirectory(Guid.NewGuid().ToString("N"));
            activeStages++;
        }

        try
        {
            var left = loadLeft(pair);
            var right = loadRight(pair);
            await Task.WhenAll(left, right).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return new(await left.ConfigureAwait(false), await right.ConfigureAwait(false), () => DeletePair(pair));
        }
        catch
        {
            DeletePair(pair);
            throw;
        }
        finally
        {
            DirectoryInfo? remove = null;
            lock (gate)
            {
                if (--activeStages == 0 && disposed)
                {
                    remove = tempRoot;
                    tempRoot = null;
                }
            }
            DeleteRoot(remove);
        }
    }

    /// <summary>
    /// 临时根目录偶尔会被安全软件或权限拦一次，先重试再放弃；真失败时给一句能照着查的话，
    /// 而不是把英文 IO 原文甩给用户。
    /// </summary>
    private static DirectoryInfo CreateStagingRoot()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return Directory.CreateTempSubdirectory("HeronUAssetDiff-");
            }
            catch (Exception error) when (error is (IOException or UnauthorizedAccessException) && attempt < 3)
            {
                Thread.Sleep(attempt * 200);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new IOException(
                    Tr("changelists.tempCacheFailed", Path.GetTempPath()), error);
            }
        }
    }

    /// <summary>
    /// 进程被强杀或崩溃会留下 staging 根目录。超过一天的一定是残留，启动后顺手清掉，
    /// 免得临时目录越堆越多。正在用的目录不会碰：删除失败就跳过。
    /// </summary>
    internal static void SweepStaleStagingRoots()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-1);
            foreach (var root in new DirectoryInfo(Path.GetTempPath()).EnumerateDirectories("HeronUAssetDiff-*"))
            {
                if (root.LastWriteTimeUtc >= cutoff) continue;
                try { root.Delete(recursive: true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private CancellationTokenSource BeginOperation(CancellationToken token)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        }
    }

    private static IReadOnlyList<ChangeFile> ReadFiles(IReadOnlyDictionary<string, string> description)
    {
        var files = new List<ChangeFile>();
        for (var i = 0; description.TryGetValue($"depotFile{i}", out var path); i++)
        {
            if (!IsDepotPath(path)) continue;
            var fileType = BaseFileType(Value(description, $"type{i}"));
            var isUnreal = IsUnrealPath(path);
            var isText = !isUnreal && IsTextFileType(fileType);
            if (fileType == "symlink" || (!isText && !isUnreal && !IsImagePath(path))) continue;
            var action = Value(description, $"action{i}");
            if (!TryRevision(Value(description, $"rev{i}"), out var revision) || action.Length == 0)
                throw new IOException(Tr("changelists.incompleteRevision", path));
            files.Add(new(new(path, revision), action, isText));
        }
        return files;
    }

    private static P4AssetRevision? Previous(ChangeFile file, ChangeFile? source)
    {
        if (file.Action is "add" or "branch" || (file.Action == "move/add" && source == null)) return null;
        var previous = (source ?? file).Revision;
        return previous.Revision > 1 ? previous with { Revision = previous.Revision - 1 } : null;
    }

    private static async Task<Dictionary<string, ChangeFile>> FindMovesAsync(string workspace, string change,
        IReadOnlyList<ChangeFile> files, CancellationToken token, P4WorkspaceConnection? connection)
    {
        var sources = files.Where(file => file.Action == "move/delete" && file.Revision.Revision > 1)
            .ToDictionary(file => file.Revision.DepotPath, StringComparer.Ordinal);
        var destinations = files.Where(file => file.Action == "move/add")
            .ToDictionary(file => file.Revision.DepotPath, StringComparer.Ordinal);
        var pairs = new Dictionary<string, ChangeFile>(StringComparer.Ordinal);
        if (sources.Count == 0 || destinations.Count == 0) return pairs;

        // A submitted rename can only be paired from its recorded integration, never from similar file names.
        var input = string.Join('\n', destinations.Values.Select(destination => destination.Revision.Spec)) + '\n';
        var result = await RunAsync(workspace, ["-ztag", "-Mj", "-x", "-", "filelog", "-m", "1"], QueryTimeout, token, input, connection)
            .ConfigureAwait(false);
        var candidates = new List<(string Destination, ChangeFile Source)>();
        foreach (var record in ReadTagged(result.Output))
        {
            var path = Value(record, "depotFile");
            if (!destinations.TryGetValue(path, out var destination) || Value(record, "change0") != change ||
                !TryRevision(Value(record, "rev0"), out var revision) || revision != destination.Revision.Revision) continue;
            foreach (var integration in record)
            {
                if (!integration.Key.StartsWith("how0,", StringComparison.Ordinal) || integration.Value != "moved from") continue;
                var index = integration.Key[3..];
                if (sources.TryGetValue(Value(record, $"file{index}"), out var source) && source.IsText == destination.IsText &&
                    IsImagePath(source.Revision.DepotPath) == IsImagePath(destination.Revision.DepotPath) &&
                    TryRevision(Value(record, $"erev{index}"), out var endRevision) && endRevision == source.Revision.Revision - 1)
                    candidates.Add((path, source));
            }
        }

        var destinationCounts = candidates.ToLookup(candidate => candidate.Destination, StringComparer.Ordinal);
        foreach (var source in candidates.ToLookup(candidate => candidate.Source.Revision.DepotPath, StringComparer.Ordinal))
        {
            if (source.Count() != 1) continue;
            var candidate = source.First();
            if (destinationCounts[candidate.Destination].Count() == 1) pairs.Add(candidate.Destination, candidate.Source);
        }
        return pairs;
    }

    private static async Task ValidateTextPredecessorAsync(P4AssetRevision revision, string workspace,
        P4WorkspaceConnection? connection, CancellationToken token)
    {
        // The CL reports the submitted file type, which can differ from the type at the preceding revision.
        var result = await RunWithPathsAsync(workspace, ["-ztag", "-Mj", "files"], [revision.Spec], QueryTimeout, token, connection)
            .ConfigureAwait(false);
        var records = ReadTagged(result.Output);
        ThrowIfFailed(result, records);
        var record = records.SingleOrDefault(row => Value(row, "depotFile") == revision.DepotPath
            && TryRevision(Value(row, "rev"), out var number) && number == revision.Revision);
        if (record == null) throw new IOException(Tr("changelists.noFileType", revision.Spec));
        if (!IsTextFileType(BaseFileType(Value(record, "type"))))
            throw new IOException(Tr("changelists.notTextType", revision.Spec));
    }

    private static async Task<string?> PrintAsync(P4AssetRevision? revision, string workspace, DirectoryInfo pair,
        string side, bool isText, CancellationToken token, P4WorkspaceConnection? connection)
    {
        if (revision == null) return null;
        var depotName = revision.DepotPath[(revision.DepotPath.LastIndexOf('/') + 1)..];
        var visibleName = SafeStagedName(Path.GetFileNameWithoutExtension(depotName), 72);
        var extension = SafeStagedName(Path.GetExtension(depotName), 32).TrimEnd('.', ' ');
        var folder = pair.CreateSubdirectory(side);
        var output = Path.Combine(folder.FullName, FormattableString.Invariant($"{visibleName}#{revision.Revision}{extension}"));
        var result = await RunWithPathsAsync(workspace, ["print", "-q", "-o"], [output, revision.Spec], PrintTimeout, token, connection)
            .ConfigureAwait(false);
        ThrowIfFailed(result);
        var file = new FileInfo(output);
        if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0 || (!isText && file.Length == 0))
            throw new IOException(Tr("changelists.printUnusable", revision.Spec));
        file.IsReadOnly = false;
        return output;
    }

    private static string? ResolveExistingLocalPath(string? localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath)) return null;
        if (!File.Exists(localPath)) throw new FileNotFoundException(Tr("changelists.localFileMissing", localPath), localPath);
        return localPath;
    }

    private static string SafeStagedName(string part, int maxLength)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new(part.Take(maxLength).Select(character => invalid.Contains(character) ? '_' : character).ToArray());
    }

    // Windows p4.exe may read argv using the system ANSI code page even on
    // a UTF-8 connection. Send both local paths and depot specs via -x stdin.
    private static Task<CommandResult> RunWithPathsAsync(string workspace, string[] args,
        IReadOnlyList<string> paths, TimeSpan timeout, CancellationToken token, P4WorkspaceConnection? connection,
        Action<IReadOnlyDictionary<string, string>>? onRecord = null)
    {
        if (paths.Count == 0 || paths.Any(s => string.IsNullOrWhiteSpace(s) || s.Any(char.IsControl)))
            throw new ArgumentException(Tr("changelists.needFileOrFolder"));
        return RunAsync(workspace, ["-x", "-", .. args], timeout, token,
            string.Join('\n', paths) + "\n", connection, onRecord);
    }

    private static async Task<CommandResult> RunAsync(string workspace, IReadOnlyList<string> arguments,
        TimeSpan timeout, CancellationToken token, string? input = null, P4WorkspaceConnection? connection = null,
        Action<IReadOnlyDictionary<string, string>>? onRecord = null, bool reportAuthentication = true)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        var cancellation = deadline.Token;
        cancellation.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(FindExecutable("p4.exe")
            ?? throw new FileNotFoundException(Tr("changelists.p4MissingPath")))
        {
            WorkingDirectory = workspace,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
        };
        AddOption("-p", connection?.Port);
        AddOption("-u", connection?.User);
        AddOption("-c", connection?.Client);
        if (connection?.Charset is { } charset)
            start.Environment["P4CHARSET"] = charset.Length == 0 ? null : charset;
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException(Tr("changelists.p4StartFailed"));
        using var stop = cancellation.Register(() => StopProcess(process));
        var output = onRecord == null ? process.StandardOutput.ReadToEndAsync(cancellation) :
            ReadRecordsAsync(process, onRecord, cancellation);
        var error = process.StandardError.ReadToEndAsync(cancellation);
        try
        {
            try
            {
                if (input != null) await process.StandardInput.WriteAsync(input.AsMemory(), cancellation).ConfigureAwait(false);
                await process.StandardInput.DisposeAsync().ConfigureAwait(false);
            }
            catch (IOException)
            {
                // P4 can close stdin early on a connection error; stderr has the actual cause.
            }
            await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
            var result = new CommandResult(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
            var problem = reportAuthentication ? ReadLoginProblem(result.ExitCode, result.Output, result.Error, arguments.Contains("-Mj")) : P4LoginProblem.None;
            if (problem != P4LoginProblem.None)
            {
                if (connection != null) LoginRequired?.Invoke(workspace, connection, problem);
                throw new P4ConnectionException(Tr("changelists.ticketExpired")) { LoginProblem = problem };
            }
            return result;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            if (token.IsCancellationRequested) throw new OperationCanceledException(token);
            throw new P4ConnectionException(Tr("common.timeout", timeout.TotalSeconds));
        }

        void AddOption(string option, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            start.ArgumentList.Add(option);
            start.ArgumentList.Add(value);
        }
    }

    // A folder preview can contain hundreds of thousands of files. Keep only
    // diagnostics in the process output, passing file records on one at a time.
    private static async Task<string> ReadRecordsAsync(Process process,
        Action<IReadOnlyDictionary<string, string>> consume, CancellationToken token)
    {
        var diagnostics = new StringBuilder();
        try
        {
            while (await process.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var row = ReadRecord(line);
                if (row.ContainsKey("severity")) diagnostics.AppendLine(line);
                else consume(row);
            }
            return diagnostics.ToString();
        }
        catch
        {
            StopProcess(process);
            throw;
        }
    }

    private static void StopProcess(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (Win32Exception) when (process.HasExited) { }
    }

    internal static void OpenP4V(string workspace, P4WorkspaceConnection? connection)
    {
        using var process = Process.Start(P4VCommand(workspace, connection));
    }

    internal static ProcessStartInfo P4VCommand(string workspace, P4WorkspaceConnection? connection, bool component = false)
    {
        var name = OperatingSystem.IsWindows() ? "p4v.exe" : component ? "p4vc" : "p4v";
        var start = new ProcessStartInfo(FindExecutable(name) ?? name)
        {
            UseShellExecute = false,
            WorkingDirectory = Directory.Exists(workspace) ? workspace : Directory.GetCurrentDirectory(),
        };
        // The Windows p4vc.bat wrapper runs p4v.exe -p4vc. Avoid cmd.exe and its quoting.
        if (component && OperatingSystem.IsWindows()) start.ArgumentList.Add("-p4vc");
        if (connection is not null)
        {
            foreach (var (option, value) in new[] { ("-p", connection.Port), ("-u", connection.User), ("-c", connection.Client) })
            {
                if (string.IsNullOrWhiteSpace(value)) continue;
                start.ArgumentList.Add(option);
                start.ArgumentList.Add(value);
            }
            if (!string.IsNullOrWhiteSpace(connection.Charset))
            {
                start.ArgumentList.Add("-C");
                start.ArgumentList.Add(connection.Charset);
            }
        }
        return start;
    }

    private static string? FindExecutable(string name)
    {
        var paths = new[] { Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine) };
        var configured = paths.OfType<string>().SelectMany(path => path.Split(Path.PathSeparator))
            .Select(path => Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')));
        var installed = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(Environment.GetFolderPath).Where(path => path.Length > 0).Select(path => Path.Combine(path, "Perforce"));
        return configured.Concat(installed).Where(Path.IsPathFullyQualified).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => Path.Combine(path, name)).FirstOrDefault(File.Exists);
    }

    private static IReadOnlyList<Dictionary<string, string>> ReadTagged(string output)
    {
        var records = new List<Dictionary<string, string>>();
        using var lines = new StringReader(output);
        while (lines.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            records.Add(ReadRecord(line));
        }
        return records;
    }

    private static Dictionary<string, string> ReadRecord(string line)
    {
        using var json = JsonDocument.Parse(line);
        if (json.RootElement.ValueKind != JsonValueKind.Object) throw new IOException(Tr("changelists.badStructuredRecord"));
        return json.RootElement.EnumerateObject().ToDictionary(property => property.Name,
            property => property.Value.ToString(), StringComparer.Ordinal);
    }

    private static void ThrowIfFailed(CommandResult result, IReadOnlyList<Dictionary<string, string>>? records = null)
    {
        var taggedError = records?.FirstOrDefault(record => int.TryParse(Value(record, "severity"), out var severity) && severity >= 3);
        if (result.ExitCode == 0 && taggedError == null) return;
        var detail = taggedError == null ? result.Error : Value(taggedError, "data");
        detail = (string.IsNullOrWhiteSpace(detail) ? result.Output : detail).Trim();
        if (detail.Length > 1000) detail = detail[..1000];
        var login = ClassifyLoginProblem(detail);
        if (login != P4LoginProblem.None)
            throw new P4ConnectionException(Tr("changelists.ticketExpired")) { LoginProblem = login };
        if (detail.Contains("Connect to server failed", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("TCP connect", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("TCP receive", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("TCP send", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("SSL connect", StringComparison.OrdinalIgnoreCase))
            throw new P4ConnectionException(Tr("changelists.cannotConnect"));
        throw new IOException(detail.Length == 0 ? Tr("changelists.operationFailed", result.ExitCode) : detail);
    }

    private static string Value(IReadOnlyDictionary<string, string> record, string key) => record.GetValueOrDefault(key, "");

    private static bool TryRevision(string value, out int revision) =>
        int.TryParse(value.TrimStart('#'), NumberStyles.None, CultureInfo.InvariantCulture, out revision) && revision > 0;

    private static bool IsDepotPath(string path) => path.StartsWith("//", StringComparison.Ordinal) &&
        path.IndexOf('/', 2) > 2 && !path.Contains("...", StringComparison.Ordinal) &&
        path.IndexOfAny(['#', '@', '*', '\\']) < 0 && !path.Any(char.IsControl) && !path.EndsWith('/');

    internal static bool HasPictureHistory(string path) => IsImagePath(path) || IsUnrealPath(path);

    internal static bool IsUnrealPath(string path) => path.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".umap", StringComparison.OrdinalIgnoreCase);

    private static string BaseFileType(string type)
    {
        var modifiers = type.IndexOf('+');
        return (modifiers < 0 ? type : type[..modifiers]).ToLowerInvariant();
    }

    private static bool IsTextFileType(string baseType) => baseType is "text" or "unicode" or "utf8" or "utf16"
        or "xtext" or "ktext" or "kxtext" or "ctext" or "cxtext" or "ltext" or "xltext" or "xunicode" or "xutf16";

    private static void ValidateRevision(P4AssetRevision? revision, bool isText, bool image = false)
    {
        if (revision == null) return;
        var matchesRoute = image ? IsImagePath(revision.DepotPath) :
            isText ? !IsUnrealPath(revision.DepotPath) : IsUnrealPath(revision.DepotPath);
        if ((revision.ShelvedChange <= 0 && revision.Revision <= 0) || !IsDepotPath(revision.DepotPath) || !matchesRoute)
            throw new ArgumentException(Tr("changelists.explicitRevisionOnly"), nameof(revision));
    }

    public void Dispose()
    {
        DirectoryInfo? remove = null;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            if (activeStages == 0)
            {
                remove = tempRoot;
                tempRoot = null;
            }
        }
        lifetime.Cancel();
        lifetime.Dispose();
        DeleteRoot(remove);
    }

    private static void DeleteRoot(DirectoryInfo? root)
    {
        if (root == null) return;
        try
        {
            if (!root.Attributes.HasFlag(FileAttributes.ReparsePoint))
                foreach (var pair in root.EnumerateDirectories()) DeletePair(pair);
            root.Delete();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void DeletePair(DirectoryInfo pair)
    {
        try
        {
            if (pair.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                pair.Delete();
                return;
            }
            foreach (var side in pair.EnumerateDirectories())
            {
                if (!side.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    foreach (var file in side.EnumerateFiles())
                    {
                        if (!file.Attributes.HasFlag(FileAttributes.ReparsePoint)) file.IsReadOnly = false;
                        file.Delete();
                    }
                side.Delete();
            }
            pair.Delete();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed record ChangeFile(P4AssetRevision Revision, string Action, bool IsText);
    private sealed record CommandResult(int ExitCode, string Output, string Error);
}
