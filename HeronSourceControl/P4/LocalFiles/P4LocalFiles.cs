using System.Globalization;

namespace HeronUAssetDiff;

internal sealed record P4LocalFile(string Path, bool IsFolder, bool Exists, string Depot = "", int Have = 0,
    int Head = 0, string HeadAction = "", string FileType = "", string Action = "", int Change = 0,
    string Others = "", bool Locked = false, bool ReadOnlyMapping = false, bool LocalEdit = false,
    bool OurLock = false, string SubmitLock = "", bool Unresolved = false, string MovedFile = "",
    bool ContentUnchecked = false)
{
    internal (long Size, DateTime Modified)? OpenedVersion { get; init; }
    public bool Open => Action.Length != 0;
    public bool Exclusive => ExclusiveType(FileType);
    internal static bool ExclusiveType(string type)
    {
        var index = type.IndexOf('+');
        return index >= 0 && type.AsSpan(index + 1).Contains('l');
    }
    public bool Move => Action is "move/add" or "move/delete";
    public bool CanMergeLatest => Action is "edit" or "integrate" && Exists && !Deleted && Head > Have && Have > 0 && !Unresolved;
    public bool Deleted => HeadAction is "delete" or "move/delete";
    public bool Missing => !Exists && Have > 0 && !Open;
    public bool NeedsSync => CanMergeLatest || P4ChangelistSource.IsStructuralConflict(this) ||
        !IsFolder && !Open && (Missing || Head > Have && (!Deleted || Have > 0));
    public bool CanRequestCheckout => !IsFolder && Exists && !Open && !Deleted && Have > 0 && Head >= Have &&
        !ReadOnlyMapping && !FileType.StartsWith("symlink", StringComparison.Ordinal);
    public bool CanEdit => CanRequestCheckout && !Locked;
    public bool CanAdd => !IsFolder && Exists && !Open && Have == 0 && (Depot.Length == 0 || Deleted) && !ReadOnlyMapping;
    public bool CanRevert => Open && (!Move || MovedFile.Length > 0);
    public bool CanMarkDelete => CanEdit && Have == Head && !LocalEdit && !Unresolved && SubmitLock.Length == 0;
    public bool CanRename => CanMarkDelete || IsMovableEdit;
    private bool IsMovableEdit => Action == "edit" && Exists && Have > 0 && Have == Head && !Deleted && !Unresolved &&
        !ReadOnlyMapping && SubmitLock.Length == 0 && !FileType.StartsWith("symlink", StringComparison.Ordinal);
    public string SubmitIssue => !Exists && !Pending.IsRemoved ? Tr("common.localFileMissing") :
        Unresolved ? Tr("files.unresolved") : CanMergeLatest ? Tr("files.submit.needSync") :
        SubmitLock.Length > 0 ? Tr("files.submit.lockedBy", SubmitLock) : "";
    public bool CanSync => IsFolder || CanMergeLatest || P4ChangelistSource.IsStructuralConflict(this) ||
        !Open && Depot.Length != 0 && (Have > 0 || !Deleted);
    public bool CanCompare => !IsFolder && Depot.Length > 0 && (Exists || Pending.IsRemoved) &&
        (Have > 0 || Pending.IsAdded) && P4ChangelistSource.CanPreview(Pending);
    public PendingFileItem Pending => new(Change, Depot, Action, Have, FileType, "");
}

internal sealed record P4LocalListing(IReadOnlyList<P4LocalFile> Rows, bool Truncated, string? Warning = null);

public sealed partial class P4ChangelistSource
{
    internal static readonly StringComparer LocalPaths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private const int SearchLimit = 500;

    // Display only. The depot spelling remains the ID used for every operation.
    // Decode %25 last, so a literal "%23" never becomes '#'.
    internal static string DisplayPath(string depot) => !depot.Contains('%') ? depot :
        depot.Replace("%23", "#").Replace("%40", "@").Replace("%2A", "*", StringComparison.OrdinalIgnoreCase)
            .Replace("%25", "%");

    internal static bool MatchesPath(string depot, string query) =>
        depot.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        depot.Contains('%') && DisplayPath(depot).Contains(query, StringComparison.OrdinalIgnoreCase);

    // The workspace root, never the current process directory, bounds every local operation.
    internal static string WorkspacePath(P4WorkspaceRecord ws, string path)
    {
        if (!Path.IsPathFullyQualified(ws.Root) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException(Tr("files.path.needAbsolute"));
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var relative = Path.GetRelativePath(ws.Root, full);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            Path.IsPathRooted(relative))
            throw new ArgumentException(Tr("files.path.outside"));
        return full;
    }

    internal static string LocalSpec(P4WorkspaceRecord ws, string path, bool folder = false, bool literal = false)
    {
        var full = LocalLiteral(ws, path, folder, literal);
        return folder ? Path.Combine(full, "...") : full;
    }

    private static string LocalLiteral(P4WorkspaceRecord ws, string path, bool folder, bool literal = false)
    {
        var full = WorkspacePath(ws, path);
        if (full.Contains("...", StringComparison.Ordinal) || full.Any(char.IsControl) || full.IndexOfAny(['*', '?']) >= 0 ||
            !folder && LocalPaths.Equals(Path.TrimEndingDirectorySeparator(ws.Root), full))
            throw new ArgumentException(Tr("files.path.cannotLocate", full));
        // add -f and reconcile -f expect local spelling. All other commands
        // require the Perforce spelling so a name never becomes a selector.
        return literal ? full : EscapePathText(full);
    }

    private static string EscapePathText(string value) =>
        value.Replace("%", "%25").Replace("@", "%40").Replace("#", "%23");

    // Feed specs through -x. On Windows p4.exe otherwise expands local '*' against
    // the disk before the server sees it, hiding everything not yet downloaded.
    private static async Task<IReadOnlyList<Dictionary<string, string>>> WorkspaceCommandAsync(
        P4WorkspaceRecord ws, string[] args, IReadOnlyList<string> specs, CancellationToken token,
        bool allowEmpty = false, TimeSpan? timeout = null, Action<IReadOnlyDictionary<string, string>>? onRecord = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ws.Name);
        var result = await RunWithPathsAsync(ws.Root, ["-ztag", "-Mj", .. args], specs, timeout ?? QueryTimeout,
            token, ws.ToConnection(), onRecord).ConfigureAwait(false);
        var records = ReadTagged(result.Output);
        ThrowIfFailed(result, records);
        var warning = records.FirstOrDefault(r => Value(r, "severity") == "2" && !(allowEmpty && Value(r, "generic") == "17"));
        if (warning != null) throw new IOException(Value(warning, "data").Trim());
        return records;
    }

    private static P4LocalFile? LocalFile(P4WorkspaceRecord ws, IReadOnlyDictionary<string, string> row)
    {
        var depot = Value(row, "depotFile");
        if (!row.ContainsKey("isMapped") || !IsDepotPath(depot) || !Path.IsPathFullyQualified(Value(row, "clientFile"))) return null;
        var path = WorkspacePath(ws, Value(row, "clientFile"));
        TryRevision(Value(row, "haveRev"), out var have);
        TryRevision(Value(row, "headRev"), out var head);
        var type = Value(row, "type");
        if (type.Length == 0) type = Value(row, "headType");
        var others = row.Where(p => p.Key.StartsWith("otherOpen", StringComparison.Ordinal)
            && int.TryParse(p.Key.AsSpan("otherOpen".Length), out _)).Select(p => p.Value).ToArray();
        var locks = row.Where(p => p.Key.StartsWith("otherLock", StringComparison.Ordinal))
            .Select(p => p.Value).Where(v => v.Contains('@')).ToArray();
        var occupied = others.Concat(locks).Distinct().ToArray();
        // A manual lock prevents other users from submitting, not checking out.
        var locked = (row.ContainsKey("otherOpen") || others.Length > 0) &&
            P4LocalFile.ExclusiveType(type);
        var submitLock = locks.Length > 0 ? string.Join(", ", locks) : row.ContainsKey("otherLock") ? Tr("common.otherWorkspace") : "";
        var change = Value(row, "change");
        var action = Value(row, "action");
        if (action.Length > 0 && change != "default" && !TryRevision(change, out _))
            throw new IOException(Tr("files.pending.noNumber", depot));
        var disk = new FileInfo(path);
        return new P4LocalFile(path, false, disk.Exists, depot, have, head, Value(row, "headAction"), type, action,
            int.TryParse(change, NumberStyles.None, CultureInfo.InvariantCulture, out var cl) ? cl : 0,
            string.Join(", ", occupied), locked, Value(row, "pathPermissions") is "readonly" or "read-only",
            OurLock: row.ContainsKey("ourLock"), SubmitLock: submitLock, Unresolved: row.ContainsKey("unresolved"),
            MovedFile: Value(row, "movedFile"))
        {
            OpenedVersion = action.Length != 0 && disk.Exists ? (disk.Length, disk.LastWriteTimeUtc) : null,
        };
    }

    internal static async Task<P4LocalFile[]> FileStatusAsync(P4WorkspaceRecord ws, string[] specs, CancellationToken token)
    {
        if (specs.Length == 0) return [];
        var rows = await WorkspaceCommandAsync(ws, ["fstat", "-Rc", "-Or"], specs, token, allowEmpty: true).ConfigureAwait(false);
        return rows.Select(row => LocalFile(ws, row)).OfType<P4LocalFile>().ToArray();
    }

    private static async Task<string[]> ChildFoldersAsync(P4WorkspaceRecord ws, string spec, CancellationToken token)
    {
        var dirs = await WorkspaceCommandAsync(ws, ["dirs", "-C"], [spec], token, allowEmpty: true).ConfigureAwait(false);
        var patterns = dirs.Select(r => Value(r, "dir")).Where(IsDepotPath).Select(d => d + "/...").ToArray();
        if (patterns.Length == 0) return [];
        // The client view can remap or import a directory with a different name.
        var mappings = await WorkspaceCommandAsync(ws, ["where"], patterns, token, allowEmpty: true).ConfigureAwait(false);
        return mappings.Where(m => !m.ContainsKey("unmap")).Select(m => Value(m, "path"))
            .Where(p => Path.IsPathFullyQualified(p) && Path.GetFileName(p) == "...")
            .Select(p => WorkspacePath(ws, Path.GetDirectoryName(p)!)).Distinct(LocalPaths).ToArray();
    }

    // An expanded branch needs only its immediate children. In particular a
    // workspace with allwrite must never hash files just to expand a folder.
    internal static Task<string[]> ReadChildFoldersAsync(P4WorkspaceRecord ws, string directory, CancellationToken token) =>
        Task.Run(async () =>
        {
            var folder = WorkspacePath(ws, directory);
            EnsureNoReparsePoint(ws, folder);
            var paths = new HashSet<string>(LocalPaths);
            if (Directory.Exists(folder))
            {
                var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
                foreach (var path in Directory.EnumerateDirectories(folder, "*", options))
                {
                    token.ThrowIfCancellationRequested();
                    paths.Add(path);
                }
            }
            var spec = Path.Combine(LocalLiteral(ws, folder, true), "*");
            foreach (var path in await ChildFoldersAsync(ws, spec, token).ConfigureAwait(false))
                if (LocalPaths.Equals(Path.GetDirectoryName(path), folder)) paths.Add(path);
            return paths.Order(LocalPaths).ToArray();
        }, token);

    internal static Task<P4LocalListing> ReadLocalFilesAsync(P4WorkspaceRecord ws, string directory,
        string search, CancellationToken token, bool checkAllWritable = false) => Task.Run(async () =>
    {
        var folder = WorkspacePath(ws, directory);
        var spec = Path.Combine(LocalLiteral(ws, folder, true), "*");
        EnsureNoReparsePoint(ws, folder);
        var terms = search.Replace('\\', '/').Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var recursive = terms.Length > 0;
        var rows = new Dictionary<string, P4LocalFile>(LocalPaths);
        var truncated = false;
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint, RecurseSubdirectories = recursive, IgnoreInaccessible = true,
        };
        if (!Directory.Exists(ws.Root)) throw new DirectoryNotFoundException(Tr("files.workspace.missingRoot", ws.Root));
        if (Directory.Exists(folder))
        {
            foreach (var item in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options))
            {
                token.ThrowIfCancellationRequested();
                var path = item.FullName;
                if (recursive)
                {
                    if (item is DirectoryInfo) continue;
                    var name = Path.GetRelativePath(folder, path).Replace('\\', '/');
                    if (!terms.All(term => name.Contains(term, StringComparison.OrdinalIgnoreCase))) continue;
                    if (rows.Count == SearchLimit) { truncated = true; break; }
                }
                rows[path] = new(path, item is DirectoryInfo, true);
            }
        }
        var files = FileStatusAsync(ws, recursive ? rows.Keys.Select(path => LocalSpec(ws, path)).ToArray() : [spec], token);
        var dirs = recursive ? Task.FromResult(Array.Empty<string>()) : ChildFoldersAsync(ws, spec, token);
        try
        {
            await Task.WhenAll(files, dirs).ConfigureAwait(false);
            foreach (var path in await dirs)
                if (LocalPaths.Equals(Path.GetDirectoryName(path), folder))
                    rows.TryAdd(path, new(path, true, Directory.Exists(path)));
            foreach (var file in await files)
            {
                if (recursive ? !rows.ContainsKey(file.Path) : !LocalPaths.Equals(Path.GetDirectoryName(file.Path), folder)) continue;
                if (file.Deleted && !file.Exists && file.Have == 0 && !file.Open) continue;
                rows[file.Path] = file;
            }
            // Don't hash entire allwrite directories while browsing. The
            // "Modified without checkout" filter explicitly asks for the complete check.
            var writable = rows.Values.Where(f => f is { Have: > 0, Exists: true, Open: false } &&
                !File.GetAttributes(f.Path).HasFlag(FileAttributes.ReadOnly)).ToArray();
            if (!checkAllWritable && writable.Length > SearchLimit)
            {
                foreach (var file in writable) rows[file.Path] = file with { ContentUnchecked = true };
            }
            else if (writable.Length > 0)
            {
                var changed = await WorkspaceCommandAsync(ws, ["diff", "-se"], writable.Select(f => f.Depot).ToArray(),
                    token, allowEmpty: true, timeout: TimeSpan.FromMinutes(5)).ConfigureAwait(false);
                foreach (var record in changed)
                    if (rows.TryGetValue(Value(record, "clientFile"), out var file))
                        rows[file.Path] = file with { LocalEdit = true };
            }
        }
        catch (IOException error) when (!token.IsCancellationRequested)
        {
            return new P4LocalListing(Sorted(), truncated, error.Message);
        }
        return new P4LocalListing(Sorted(), truncated);

        P4LocalFile[] Sorted() => rows.Values.OrderByDescending(f => f.IsFolder).ThenBy(f => f.Path, LocalPaths).ToArray();
    }, token);
}
