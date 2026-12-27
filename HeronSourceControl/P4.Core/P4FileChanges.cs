namespace HeronUAssetDiff;

public sealed partial class P4ChangelistSource
{
    // Reject selectors, alternate data streams and names Windows silently
    // normalizes before asking Perforce to move a file on disk.
    internal static string MoveTarget(P4WorkspaceRecord ws, P4LocalFile source, string destination)
    {
        if (string.IsNullOrWhiteSpace(destination) || destination.Any(char.IsControl))
            throw new ArgumentException("请输入新文件名或工作区内的完整文件路径。");
        var path = WorkspacePath(ws, Path.GetFullPath(destination, Path.GetDirectoryName(source.Path)!));
        if (LocalPaths.Equals(source.Path, path)) throw new ArgumentException("请指定不同的文件名或目录。");
        var parts = Path.GetRelativePath(ws.Root, path).Split(Path.DirectorySeparatorChar);
        if (parts.Any(p => p.Length == 0 || p.EndsWith('.') || p.EndsWith(' ') || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new ArgumentException("路径中包含无效的文件名。");
        if (OperatingSystem.IsWindows() && parts.Any(p =>
            p.Split('.')[0].Trim().ToUpperInvariant() is "CON" or "NUL" or "AUX" or "PRN" or "CONIN$" or "CONOUT$" ||
            System.Text.RegularExpressions.Regex.IsMatch(p, @"^(COM|LPT)[0-9¹²³] *(?:\.|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
            throw new ArgumentException("目标使用了 Windows 保留的设备名。");
        _ = WritableSpec(ws, path);
        if (Path.Exists(path)) throw new IOException("目标已存在，请换一个名字。");
        return path;
    }

    static async Task CheckFileChangeAsync(P4WorkspaceRecord ws, P4LocalFile[] files, int change, CancellationToken token)
    {
        if (change > 0) await ReadOwnPendingFormAsync(ws, change, token).ConfigureAwait(false);
        var paths = LocalScope(ws, files);
        var fresh = (await FileStatusAsync(ws, paths, token).ConfigureAwait(false)).ToDictionary(f => f.Path, LocalPaths);
        if (fresh.Count != files.Length || files.Any(f => !fresh.TryGetValue(f.Path, out var now) ||
            now.Pending != f.Pending || now.Head != f.Head || !now.CanRename || now.Others != f.Others ||
            now.OurLock != f.OurLock || now.OpenedVersion != f.OpenedVersion))
            throw new IOException("文件状态或所属 CL 已变化，请刷新后核对。");
        if (files[0].Open) return;
        // Also verify read-only files. An offline editor can restore the
        // read-only attribute after changing the contents.
        var versions = files.Select(f => new FileInfo(f.Path)).Select(info => (info.FullName, info.Length, info.LastWriteTimeUtc)).ToArray();
        var changed = await WorkspaceCommandAsync(ws, ["diff", "-se"], paths, token, allowEmpty: true,
            timeout: TimeSpan.FromMinutes(5)).ConfigureAwait(false);
        if (changed.FirstOrDefault(r => r.ContainsKey("clientFile") || r.ContainsKey("depotFile")) is { } modified)
            throw new IOException($"存在未签出的本地修改，请先签出保留修改：{Value(modified, "clientFile")}");
        foreach (var (path, length, modifiedAt) in versions)
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != length || info.LastWriteTimeUtc != modifiedAt || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"核对期间文件已变化，请重新检查：{path}");
        }
    }

    static async Task<string> PreviewMoveAsync(P4WorkspaceRecord ws, P4LocalFile source, string target, string[] options,
        string[] paths, string action, CancellationToken token)
    {
        var preview = await WorkspaceCommandAsync(ws, ["move", "-n", .. options], paths, token).ConfigureAwait(false);
        var item = preview.SingleOrDefault(r => Value(r, "action") == action);
        if (item == null || Value(item, "fromFile") != source.Depot || !LocalPaths.Equals(Value(item, "path"), target) ||
            !IsDepotPath(Value(item, "depotFile")))
            throw new IOException("无法确认移动范围。请检查目标路径和工作区映射。");
        return Value(item, "depotFile");
    }

    internal static async Task RenameLocalAsync(P4WorkspaceRecord ws, P4LocalFile file, string destination, int change,
        CancellationToken token)
    {
        if (!file.CanRename || file.Open && change != file.Change)
            throw new ArgumentException("只能移动已同步的文件或当前 CL 中已签出的普通编辑。请先拉新并处理本地改动。");
        var target = MoveTarget(ws, file, destination);
        string[] paths = [WritableSpec(ws, file.Path), WritableSpec(ws, target)];
        string[] options = file.Open ? ["-c", ChangeSpec(change)] : ["-r", "-c", ChangeSpec(change)];
        var destinationDepot = await PreviewMoveAsync(ws, file, target, options, paths, "move/add", token).ConfigureAwait(false);
        await CheckFileChangeAsync(ws, [file], change, token).ConfigureAwait(false);
        _ = MoveTarget(ws, file, target);
        await WorkspaceCommandAsync(ws, ["move", .. options], paths, token, timeout: TimeSpan.FromMinutes(5)).ConfigureAwait(false);
        var moved = await FileStatusAsync(ws, paths, token).ConfigureAwait(false);
        if (moved.Length != 2 || moved.Any(f => f.Change != change) ||
            !moved.Any(f => f.Action == "move/delete" && f.Depot == file.Depot && !f.Exists) ||
            !moved.Any(f => f.Action == "move/add" && f.Depot == destinationDepot && f.Exists))
            throw new IOException("未能确认移动结果，请检查原名和新名的待提交状态。");
        ValidateMovePairs(moved);
    }

    internal static bool CanUndoMove(IReadOnlyList<P4LocalFile> files) =>
        files.Count == 2 && files.All(f => !f.Unresolved && !f.ReadOnlyMapping && f.SubmitLock.Length == 0 &&
            !f.FileType.StartsWith("symlink", StringComparison.Ordinal)) &&
        files.FirstOrDefault(f => f.Action == "move/add" && f.Exists) is { } added &&
        files.FirstOrDefault(f => f.Action == "move/delete" && !f.Exists) is { } original &&
        added.Change == original.Change && added.MovedFile == original.Depot && original.MovedFile == added.Depot;

    // Moving back keeps the working bytes and the checkout. Revert would discard both.
    internal static async Task<string> UndoMoveAsync(P4WorkspaceRecord ws, P4LocalFile[] files, CancellationToken token)
    {
        if (!CanUndoMove(files)) throw new ArgumentException("请选择同一次移动的原名与新名，先处理冲突或占用。");
        var source = files.Single(f => f.Action == "move/add");
        var original = files.Single(f => f.Action == "move/delete");
        string[] options = ["-c", ChangeSpec(source.Change)];
        string[] paths = [WritableSpec(ws, source.Path), WritableSpec(ws, MoveTarget(ws, source, original.Path))];
        var target = await PreviewMoveAsync(ws, source, original.Path, options, paths, "edit", token).ConfigureAwait(false);
        if (target != original.Depot) throw new IOException("原路径映射已变化，请刷新核对。");
        await CheckOpenedAsync(ws, files, token, checkDisk: true).ConfigureAwait(false);
        _ = MoveTarget(ws, source, original.Path);
        await WorkspaceCommandAsync(ws, ["move", .. options], paths, token, timeout: TimeSpan.FromMinutes(5)).ConfigureAwait(false);
        var restored = await FileStatusAsync(ws, paths, token).ConfigureAwait(false);
        if (Path.Exists(source.Path) || restored.Any(f => f.Open && f.Depot != original.Depot) ||
            !restored.Any(f => f.Depot == original.Depot && f.Action == "edit" && f.Change == original.Change &&
                LocalPaths.Equals(f.Path, original.Path) && f.Exists))
            throw new IOException("未能确认原名及签出状态，请刷新核对。");
        return original.Path;
    }

    internal static async Task MarkDeleteAsync(P4WorkspaceRecord ws, P4LocalFile[] files, int change, CancellationToken token)
    {
        if (files.Length == 0 || files.Any(f => !f.CanMarkDelete))
            throw new ArgumentException("只可标记删除没有本地修改且已同步到最新的文件。");
        var paths = LocalScope(ws, files);
        var cl = ChangeSpec(change);
        var preview = await WorkspaceCommandAsync(ws, ["delete", "-n", "-c", cl], paths, token).ConfigureAwait(false);
        var planned = preview.Where(r => Value(r, "action") == "delete").Select(r => Value(r, "depotFile")).ToHashSet(StringComparer.Ordinal);
        if (planned.Count != files.Length || files.Any(f => !planned.Contains(f.Depot)))
            throw new IOException("预览与所选文件不一致，已停止删除。");
        await CheckFileChangeAsync(ws, files, change, token).ConfigureAwait(false);
        await WorkspaceCommandAsync(ws, ["delete", "-c", cl], paths, token, timeout: TimeSpan.FromMinutes(5)).ConfigureAwait(false);
        var deleted = await FileStatusAsync(ws, paths, token).ConfigureAwait(false);
        if (deleted.Length != files.Length || deleted.Any(f => !planned.Contains(f.Depot) || f.Action != "delete" || f.Change != change || f.Exists))
            throw new IOException("部分文件未能标记删除，请检查待提交状态。");
    }
}
