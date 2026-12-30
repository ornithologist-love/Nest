using System.Globalization;
using HeronSourceControl.Perforce;

namespace HeronUAssetDiff;

public sealed record PendingFileItem(
    int ChangeNumber,
    string DepotPath,
    string Action,
    int HaveRevision,
    string FileType,
    string User,
    bool IsShelved = false)
{
    internal string ShelfDigest { get; init; } = "";
    internal bool? OurLock { get; init; }
    internal string OtherLock { get; init; } = "";
    internal bool Unresolved { get; init; }
    internal bool Behind { get; init; }

    internal string ActionLabel => Action + (Unresolved ? Tr("pending.unresolvedSuffix") : Behind ? Tr("pending.needsSyncSuffix") : "") +
        (OurLock == true ? Tr("pending.lockedByMeSuffix") : OtherLock.Length > 0 ? Tr("pending.lockedByOtherSuffix") : "");

    public string FileName
    {
        get
        {
            var slash = DepotPath.LastIndexOf('/');
            return P4ChangelistSource.DisplayPath(slash >= 0 && slash + 1 < DepotPath.Length ? DepotPath[(slash + 1)..] : DepotPath);
        }
    }

    public string DepotDirectory
    {
        get
        {
            var slash = DepotPath.LastIndexOf('/');
            return slash > 0 ? DepotPath[..slash] : "";
        }
    }

    public bool IsAdded => Action is "add" or "branch" or "move/add";
    public bool IsRemoved => Action is "delete" or "move/delete";

    public string RevisionText => IsAdded || HaveRevision <= 0 ? "" : FormattableString.Invariant($"#{HaveRevision}");
    public string TypeBadge => string.IsNullOrWhiteSpace(FileType) ? "" : $"<{FileType}>";
}

public sealed record PendingChangelistItem(
    int Number,
    string User,
    string Description,
    IReadOnlyList<PendingFileItem> Files,
    bool HasShelf = false,
    IReadOnlyList<PendingFileItem>? ShelfFiles = null)
{
    public bool IsDefault => Number == 0;
    public string DisplayNumber => IsDefault ? "default" : Number.ToString(CultureInfo.InvariantCulture);
    public string SingleLineDescription => FirstLine(Description);

    private static string FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            return line;
        return "";
    }
}

public sealed record PendingSnapshot(
    P4WorkspaceRecord Workspace,
    IReadOnlyList<PendingChangelistItem> Changelists,
    DateTimeOffset LoadedAt)
{
    public int TotalFiles => Changelists.Sum(cl => cl.Files.Count);
    public int LoadedShelfFiles => Changelists.Sum(cl => cl.ShelfFiles?.Count ?? 0);
    public string? ShelfWarning { get; init; }
    internal string? StatusWarning { get; init; }
}

public sealed class P4PendingService
{
    private readonly IP4Transport transport;
    private readonly IP4WorkspaceCatalog? catalog;

    public P4PendingService(IP4Transport? transport = null, IP4WorkspaceCatalog? catalog = null)
    {
        this.transport = transport ?? P4TransportEnvironment.Default;
        this.catalog = catalog;
    }

    /// <summary>Discovers local P4 workspaces live via <see cref="P4WorkspaceService"/> or an injected catalog.</summary>
    public async Task<IReadOnlyList<P4WorkspaceRecord>> DiscoverWorkspacesAsync(CancellationToken token)
    {
        if (catalog is not null) return await catalog.DiscoverAsync(token).ConfigureAwait(false);
        return await new P4WorkspaceService(transport).DiscoverAllLocalWorkspacesAsync(token).ConfigureAwait(false);
    }

    /// <summary>Loads default + numbered pending CLs and all opened files for a workspace.</summary>
    public async Task<PendingSnapshot> LoadPendingAsync(P4WorkspaceRecord workspace, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var workingDir = Directory.Exists(workspace.Root) ? workspace.Root : Directory.GetCurrentDirectory();
        var context = P4CallContext.ForConnection(workspace.Name, workingDir, workspace.P4User, workspace.P4Port);

        var changesTask = transport.Changes(context, "pending", [], null, token,
            clientFilter: workspace.Name, longDescription: true);
        var openedTask = transport.OpenedEntries(context, null, token);
        await Task.WhenAll(changesTask, openedTask).ConfigureAwait(false);

        var changesResult = await changesTask.ConfigureAwait(false);
        var openedResult = await openedTask.ConfigureAwait(false);

        if (!changesResult.Success || !openedResult.Success)
        {
            var failures = new List<string>(2);
            if (!changesResult.Success) failures.Add($"p4 changes: {changesResult.Kind} {changesResult.Detail}".TrimEnd());
            if (!openedResult.Success) failures.Add($"p4 opened: {openedResult.Kind} {openedResult.Detail}".TrimEnd());
            throw new IOException(string.Join(Environment.NewLine, failures));
        }

        var openedByChange = new Dictionary<int, List<PendingFileItem>>();
        if (openedResult.Success)
        {
            foreach (var entry in openedResult.Value)
            {
                var changeNumber = string.Equals(entry.Change, "default", StringComparison.OrdinalIgnoreCase)
                    ? 0
                    : int.TryParse(entry.Change, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                        ? parsed
                        : 0;
                if (!openedByChange.TryGetValue(changeNumber, out var bucket))
                {
                    bucket = [];
                    openedByChange[changeNumber] = bucket;
                }
                bucket.Add(new PendingFileItem(
                    changeNumber,
                    entry.DepotFile,
                    entry.Action,
                    entry.HaveRevision,
                    entry.FileType,
                    entry.User));
            }
        }

        var changelists = new List<PendingChangelistItem>();

        // Always put 'default' at the top, just like P4V.
        var defaultFiles = openedByChange.TryGetValue(0, out var defList)
            ? defList.OrderBy(f => f.DepotPath, StringComparer.OrdinalIgnoreCase).ToArray()
            : [];
        var defaultOwner = defaultFiles.FirstOrDefault()?.User
            ?? (string.IsNullOrWhiteSpace(workspace.P4User) ? workspace.Owner : workspace.P4User);
        changelists.Add(new PendingChangelistItem(0, defaultOwner ?? "", "<default>", defaultFiles));
        openedByChange.Remove(0);

        var seenNumbers = new HashSet<int>();
        if (changesResult.Success)
        {
            foreach (var summary in changesResult.Value.OrderByDescending(c => c.Change))
            {
                var num = (int)summary.Change;
                if (num <= 0 || !seenNumbers.Add(num)) continue;
                var files = openedByChange.TryGetValue(num, out var list)
                    ? list.OrderBy(f => f.DepotPath, StringComparer.OrdinalIgnoreCase).ToArray()
                    : [];
                openedByChange.Remove(num);
                changelists.Add(new PendingChangelistItem(num, summary.User, summary.Description, files));
            }
        }

        // Any remaining opened CLs not returned by `changes` (rare edge case).
        foreach (var (num, list) in openedByChange.OrderByDescending(kv => kv.Key))
        {
            if (num <= 0 || !seenNumbers.Add(num)) continue;
            var owner = list.FirstOrDefault()?.User ?? workspace.P4User;
            changelists.Add(new PendingChangelistItem(
                num,
                owner ?? "",
                "",
                list.OrderBy(f => f.DepotPath, StringComparer.OrdinalIgnoreCase).ToArray()));
        }

        return new PendingSnapshot(workspace, changelists, DateTimeOffset.Now);
    }

    public async Task<PendingSnapshot> LoadPendingWithShelvesAsync(P4WorkspaceRecord workspace, CancellationToken token,
        Action<PendingSnapshot>? opened = null)
    {
        var pending = await LoadPendingAsync(workspace, token).ConfigureAwait(false);
        opened?.Invoke(pending);
        try
        {
            var shelves = await LoadShelvedAsync(workspace, token).ConfigureAwait(false);
            var existing = pending.Changelists.Select(cl => cl.Number).ToHashSet();
            var withShelves = shelves.Changelists.Select(cl => cl.Number).ToHashSet();
            var merged = pending.Changelists.Select(cl => withShelves.Contains(cl.Number) ? cl with { HasShelf = true } : cl)
                .Concat(shelves.Changelists.Where(cl => !existing.Contains(cl.Number)))
                .OrderBy(cl => cl.IsDefault ? 0 : 1).ThenByDescending(cl => cl.Number).ToArray();
            return pending with { Changelists = merged };
        }
        catch (IOException error)
        {
            return pending with { ShelfWarning = error.Message };
        }
    }

    private async Task<PendingSnapshot> LoadShelvedAsync(P4WorkspaceRecord workspace, CancellationToken token)
    {
        var workingDir = Directory.Exists(workspace.Root) ? workspace.Root : Directory.GetCurrentDirectory();
        var context = P4CallContext.ForConnection(workspace.Name, workingDir, workspace.P4User, workspace.P4Port);
        var result = await transport.Changes(context, "shelved", [], null, token,
            clientFilter: workspace.Name, longDescription: true).ConfigureAwait(false);
        if (!result.Success)
            throw new IOException($"p4 changes -s shelved: {result.Kind} {result.Detail}".TrimEnd());

        var shelves = result.Value.Where(c => c.Change is > 0 and <= int.MaxValue)
            .DistinctBy(c => c.Change).OrderByDescending(c => c.Change)
            .Select(c => new PendingChangelistItem((int)c.Change, c.User, c.Description, [],
                HasShelf: true)).ToArray();
        return new PendingSnapshot(workspace, shelves, DateTimeOffset.Now);
    }

    public async Task<string?> ResolveLocalPathAsync(P4WorkspaceRecord workspace, string depotPath, CancellationToken token)
    {
        var workingDir = Directory.Exists(workspace.Root) ? workspace.Root : Directory.GetCurrentDirectory();
        var context = P4CallContext.ForConnection(workspace.Name, workingDir, workspace.P4User, workspace.P4Port);
        var result = await transport.Where(context, [depotPath], token).ConfigureAwait(false);
        if (!result.Success) return null;
        return result.Value.FirstOrDefault(m => !m.Unmapped && !string.IsNullOrWhiteSpace(m.LocalPath))?.LocalPath;
    }

    public static P4WorkspaceConnection ToConnection(P4WorkspaceRecord workspace) => workspace.ToConnection();
}
