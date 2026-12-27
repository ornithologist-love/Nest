using System.Globalization;

namespace HeronUAssetDiff;

internal sealed record P4Checkout(string User, string Client, string Change, string Action, string Revision,
    bool Exclusive, bool SubmitLock, bool Here);

public sealed partial class P4ChangelistSource
{
    internal static async Task<P4Checkout[]> ReadCheckoutsAsync(string root, P4WorkspaceConnection? connection,
        string depot, CancellationToken token)
    {
        if (!IsDepotPath(depot)) throw new ArgumentException("请选择一个有效的仓库文件。");
        // -a needs depot spelling. Never query every opened file on the server.
        var result = await RunWithPathsAsync(root, ["-ztag", "-Mj", "opened", "-a"], [depot], QueryTimeout,
            token, connection).ConfigureAwait(false);
        var rows = ReadTagged(result.Output);
        ThrowIfFailed(result, rows);
        var warning = rows.FirstOrDefault(row => Value(row, "severity") == "2" && Value(row, "generic") != "17");
        if (warning != null) throw new IOException(Value(warning, "data").Trim());
        return rows.Where(r => Value(r, "depotFile") == depot).Select(row =>
        {
            var type = Value(row, "type");
            var client = Value(row, "client");
            var user = Value(row, "user");
            return new P4Checkout(user, client, Value(row, "change"), Value(row, "action"), Value(row, "rev"),
                P4LocalFile.ExclusiveType(type),
                row.ContainsKey("ourLock") || row.ContainsKey("locked"),
                connection?.Client == client && (string.IsNullOrEmpty(connection.User) || connection.User == user));
        }).OrderByDescending(r => r.Here).ThenBy(r => r.User).ThenBy(r => r.Client).ToArray();
    }

    private static string ChangeSpec(int number)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(number);
        return number == 0 ? "default" : number.ToString(CultureInfo.InvariantCulture);
    }

    private static string[] LocalScope(P4WorkspaceRecord ws, IReadOnlyList<P4LocalFile> selection, bool literal = false)
    {
        if (selection.Count == 0) throw new ArgumentException("请选择文件或目录。");
        return selection.Select(f => WritableSpec(ws, f.Path, f.IsFolder, literal: literal)).Distinct(LocalPaths).ToArray();
    }

    // Query only have records for folder checkout, and only our opened files for
    // pending operations. A project root can include millions of depot files.
    private static async Task<P4LocalFile[]> ScopeFilesAsync(P4WorkspaceRecord ws, string[] specs,
        bool opened, CancellationToken token)
    {
        var files = new Dictionary<string, P4LocalFile>(LocalPaths);
        await WorkspaceCommandAsync(ws, ["fstat", "-Rc", opened ? "-Ro" : "-Rh", "-Or"], specs, token,
            allowEmpty: true, timeout: TimeSpan.FromMinutes(5), onRecord: row =>
            {
                token.ThrowIfCancellationRequested();
                if (LocalFile(ws, row) is { } file && (!opened || file.Open))
                    files[file.Path] = file;
            }).ConfigureAwait(false);
        return files.Values.OrderBy(f => f.Path, LocalPaths).ToArray();
    }

    internal static Task<P4LocalFile[]> CheckoutCandidatesAsync(P4WorkspaceRecord ws, P4LocalFile[] selection,
        CancellationToken token) => ScopeFilesAsync(ws, LocalScope(ws, selection), false, token);

    internal static Task<P4LocalFile[]> OpenedInScopeAsync(P4WorkspaceRecord ws, P4LocalFile[] selection,
        CancellationToken token) => ScopeFilesAsync(ws, LocalScope(ws, selection), true, token);

    // The opened transport omits locks. Read only opened file metadata, never scan the local tree.
    internal static async Task<PendingSnapshot> WithOpenStatusAsync(PendingSnapshot snapshot, CancellationToken token)
    {
        if (snapshot.TotalFiles == 0) return snapshot;
        var ws = snapshot.Workspace;
        var files = snapshot.Changelists.SelectMany(c => c.Files).ToDictionary(f => f.DepotPath, StringComparer.Ordinal);
        try
        {
            const string fields = "depotFile,change,action,haveRev,headRev,ourLock,otherLock,otherLock0,unresolved";
            await WorkspaceCommandAsync(ws, ["fstat", "-Ro", "-Or", "-T", fields], [LocalSpec(ws, ws.Root, true)],
                token, allowEmpty: true, onRecord: row =>
                {
                    if (!files.TryGetValue(Value(row, "depotFile"), out var file) ||
                        Value(row, "change") != ChangeSpec(file.ChangeNumber) || Value(row, "action") != file.Action) return;
                    var other = Value(row, "otherLock0");
                    files[file.DepotPath] = file with
                    {
                        OurLock = row.ContainsKey("ourLock"),
                        OtherLock = other.Length > 0 ? other : row.ContainsKey("otherLock") ? "其他工作区" : "",
                        Unresolved = row.ContainsKey("unresolved"),
                        Behind = !file.IsAdded && TryRevision(Value(row, "headRev"), out var head) &&
                            TryRevision(Value(row, "haveRev"), out var have) && head > have
                    };
                }).ConfigureAwait(false);
            return snapshot with
            {
                Changelists = snapshot.Changelists.Select(cl => cl with
                {
                    Files = cl.Files.Select(f => files[f.DepotPath]).ToArray()
                }).ToArray(),
                StatusWarning = files.Values.Any(f => f.OurLock == null) ? "部分文件状态已变化，按 F5 刷新。" : null
            };
        }
        catch (IOException error) { return snapshot with { StatusWarning = error.Message }; }
    }

    internal static async Task<P4LocalFile[]> PendingSelectionAsync(P4WorkspaceRecord ws,
        IReadOnlyList<PendingFileItem> selection, CancellationToken token)
    {
        if (selection.Any(f => f.IsShelved || !IsDepotPath(f.DepotPath)))
            throw new ArgumentException("请仅选择当前工作区中已打开的文件。");
        var expected = selection.ToDictionary(f => f.DepotPath, StringComparer.Ordinal);
        var files = await FileStatusAsync(ws, expected.Keys.ToArray(), token).ConfigureAwait(false);
        if (files.Length != expected.Count || files.Any(f => !f.Open || !expected.TryGetValue(f.Depot, out var prior) ||
            prior.ChangeNumber != f.Change || prior.Action != f.Action))
            throw new IOException("文件或所属 CL 已变化，请刷新。");
        return files;
    }

    internal static async Task VerifySummaryEditAsync(P4WorkspaceRecord ws, PendingFileItem selected,
        string path, CancellationToken token)
    {
        if (selected.IsShelved || selected.Action != "edit" || selected.HaveRevision <= 0)
            throw new InvalidOperationException("只能还原本地已签出文本中的差异。");
        var file = (await PendingSelectionAsync(ws, [selected], token).ConfigureAwait(false)).Single();
        if (!file.Exists || file.Unresolved || file.Have != selected.HaveRevision || file.FileType != selected.FileType ||
            !LocalPaths.Equals(file.Path, WorkspacePath(ws, path)))
            throw new IOException("文件基准、映射或待解决状态已变化。请刷新后重新核对。");
        EnsureNoReparsePoint(ws, path);
    }

    internal static async Task<P4LocalFile[]> IncludeMovedFilesAsync(P4WorkspaceRecord ws,
        IReadOnlyList<P4LocalFile> selection, CancellationToken token)
    {
        var seen = selection.Select(f => f.Depot).ToHashSet(StringComparer.Ordinal);
        var missing = selection.Where(f => f.Move && !seen.Contains(f.MovedFile)).Select(f => f.MovedFile).Distinct().ToArray();
        if (missing.Any(p => !IsDepotPath(p))) throw new IOException("无法确认改名的对应文件，请刷新。");
        var extra = await FileStatusAsync(ws, missing, token).ConfigureAwait(false);
        P4LocalFile[] all = [.. selection, .. extra];
        ValidateMovePairs(all);
        return all;
    }

    private static void ValidateMovePairs(IReadOnlyList<P4LocalFile> files)
    {
        var moves = files.Where(f => f.Move).ToDictionary(f => f.Depot, StringComparer.Ordinal);
        foreach (var file in moves.Values)
            if (!moves.TryGetValue(file.MovedFile, out var pair) || pair.MovedFile != file.Depot ||
                file.Change != pair.Change || pair.Action == file.Action)
                throw new IOException($"改名需要同时选择旧名和新名：{file.Depot}");
    }

    internal static async Task CheckOpenedAsync(P4WorkspaceRecord ws, IReadOnlyList<P4LocalFile> selection,
        CancellationToken token, bool checkDisk = false)
    {
        var fresh = (await FileStatusAsync(ws, LocalScope(ws, selection), token).ConfigureAwait(false))
            .ToDictionary(f => f.Path, LocalPaths);
        if (selection.Any(f => !f.Open || !fresh.TryGetValue(f.Path, out var now) || now.Pending != f.Pending ||
            now.MovedFile != f.MovedFile || now.Unresolved != f.Unresolved || now.OurLock != f.OurLock ||
            now.SubmitLock != f.SubmitLock || now.Head != f.Head || now.Exists != f.Exists))
            throw new IOException("文件的签出、合并状态或所属 CL 已变化，请刷新。");
        if (checkDisk && selection.FirstOrDefault(f => f.OpenedVersion != fresh[f.Path].OpenedVersion) is { } changed)
            throw new IOException($"核对期间文件已被重新保存，已停止操作。请重新核对：{changed.Path}");
    }

    internal static async Task ReopenAsync(P4WorkspaceRecord ws, int change, string[] paths, CancellationToken token)
    {
        if (paths.Length == 0 || paths.Any(path => !IsDepotPath(path)))
            throw new ArgumentException("请选择明确的已打开文件。");
        await WorkspaceCommandAsync(ws, ["reopen", "-c", ChangeSpec(change)], paths, token,
            timeout: TimeSpan.FromMinutes(5)).ConfigureAwait(false);
        var current = await FileStatusAsync(ws, paths, token).ConfigureAwait(false);
        if (!paths.ToHashSet(StringComparer.Ordinal).SetEquals(current.Select(f => f.Depot)) ||
            current.Any(f => !f.Open || f.Change != change))
            throw new IOException("部分文件未移入所选的待提交单，请刷新核对。");
    }

    internal static async Task SetSubmitLockAsync(P4WorkspaceRecord ws, IReadOnlyList<P4LocalFile> selection,
        bool take, CancellationToken token)
    {
        if (selection.Any(f => !f.Open || f.OurLock == take || take && f.SubmitLock.Length != 0))
            throw new InvalidOperationException("请先检查文件的签出人和锁。");
        await CheckOpenedAsync(ws, selection, token).ConfigureAwait(false);
        foreach (var group in selection.GroupBy(f => f.Change))
        {
            var results = await WorkspaceCommandAsync(ws, [take ? "lock" : "unlock", "-c", ChangeSpec(group.Key)],
                group.Select(f => f.Depot).ToArray(), token).ConfigureAwait(false);
            if (results.Count(r => r.ContainsKey("depotFile")) != group.Count())
                throw new IOException("部分文件的锁未变更，请刷新查看。");
        }
    }

    internal static async Task<P4LocalFile[]> UnchangedEditsAsync(P4WorkspaceRecord ws,
        IEnumerable<P4LocalFile> selection, CancellationToken token)
    {
        // Let Perforce compare content and file type. Preview first so cancelling
        // a review never releases a checkout, even on exclusive files.
        var found = new List<P4LocalFile>();
        foreach (var group in selection.Where(f => f.Action == "edit" && f.Exists && !f.Unresolved).GroupBy(f => f.Change))
        {
            var expected = group.ToDictionary(f => f.Depot, StringComparer.Ordinal);
            var rows = await WorkspaceCommandAsync(ws, ["revert", "-n", "-a", "-c", ChangeSpec(group.Key)],
                expected.Keys.ToArray(), token, allowEmpty: true, timeout: TimeSpan.FromMinutes(5)).ConfigureAwait(false);
            foreach (var row in rows)
                if (Value(row, "action") == "reverted" && expected.TryGetValue(Value(row, "depotFile"), out var file))
                    found.Add(file);
        }
        return found.ToArray();
    }
}
