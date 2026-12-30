using System.Diagnostics;
using System.Globalization;

namespace HeronUAssetDiff;

internal sealed record P4HistoryRevision(P4AssetRevision Version, int Change, string User, DateTimeOffset? Time,
    string Action, string Description, string FileType, P4AssetRevision? MovedFrom)
{
    internal P4SubmissionStamp? WorkspaceStamp { get; init; }
    public string? WorkspaceVersion => WorkspaceStamp?.Label;
    internal P4AssetRevision? MovedInto { get; init; }
    internal bool CanFollowNewName => MovedInto != null || Action == "move/delete" && Version.Revision > 1;
    // On the old path, 'moved into' belongs to the last live revision, immediately before move/delete.
    internal P4AssetRevision RenameSource => Action == "move/delete" ? Version with { Revision = Version.Revision - 1 } : Version;
    public string ActionLabel => Action switch
    {
        "add" => Tr("common.added"), "edit" => Tr("common.modified"), "delete" => Tr("common.deleted"),
        "move/delete" => Tr("changelists.beforeRename"), "move/add" => Tr("changelists.afterRename"),
        "branch" => Tr("changelists.branched"), "integrate" => Tr("changelists.merged"), "purge" => Tr("changelists.purged"), "archive" => Tr("changelists.archived"),
        _ => Action,
    };
    public bool IsHave { get; init; }
    public bool IsHead { get; init; }
    public IReadOnlyList<P4UndoRange> Undid { get; init; } = [];
    public IReadOnlyList<P4AssetRevision> UndoneBy { get; init; } = [];
    public bool IsAbsent => Action is "delete" or "move/delete";
    public bool IsPurged => Action is "purge" or "archive";
    public string Caption => $"#{Version.Revision} · CL {Change} · {User}";
    public string DisplaySpec => P4ChangelistSource.DisplayPath(Version.Spec);
    public string Label => $"{Caption} · {UndoLabel}{Time?.ToLocalTime().ToString("yyyy-MM-dd HH:mm", P4L10n.Catalog.FormatCulture)} · {ActionLabel} · {Description.Split('\n', 2)[0].Trim()}";
    private string UndoLabel =>
        (Undid.Count == 0 ? "" : Tr("changelists.undid", string.Join(Tr("common.listSeparator"), Undid.Select(r => r.Label(Version.DepotPath))))) +
        (UndoneBy.Count == 0 ? "" : Tr("changelists.undoneBy", string.Join(Tr("common.listSeparator"), UndoneBy.Select(r => new P4UndoRange(r.DepotPath, r.Revision, r.Revision).Label(Version.DepotPath)))));
}

internal sealed record P4UndoRange(string DepotPath, int First, int Last)
{
    internal bool Contains(P4AssetRevision version) => version.DepotPath == DepotPath && version.Revision >= First && version.Revision <= Last;
    internal string Label(string currentPath) => (DepotPath == currentPath ? "" : P4ChangelistSource.DisplayPath(DepotPath)) +
        (First == Last ? $"#{First}" : $"#{First}–#{Last}");
}

internal sealed record P4HistoryPage(IReadOnlyList<P4HistoryRevision> Revisions, int? NextRevision);
internal enum P4SubmittedLocalState { Unmapped, Missing, NotSynced, Behind, Synced }
internal sealed record P4SubmittedLocal(string? Path, bool Exists, int? Have, int? Head)
{
    internal P4SubmittedLocalState State => Path == null ? P4SubmittedLocalState.Unmapped : (Exists, Have) switch
    {
        (_, null) => P4SubmittedLocalState.NotSynced,
        (false, _) => P4SubmittedLocalState.Missing,
        (true, int have) when have < Head => P4SubmittedLocalState.Behind,
        _ => P4SubmittedLocalState.Synced,
    };

    internal string Status => State switch
    {
        P4SubmittedLocalState.Unmapped => Tr("changelists.unmapped"),
        P4SubmittedLocalState.Missing => Tr("changelists.localMissingHave", Have),
        P4SubmittedLocalState.NotSynced => Exists ? Tr("changelists.notSyncedWithFile") : Tr("changelists.notSyncedNoFile"),
        P4SubmittedLocalState.Behind => Tr("changelists.behind", Have, Head),
        _ => Tr("changelists.syncedHave", Have),
    };
}
internal sealed record P4VersionInput(string Label, string? LocalDepotPath = null, P4AssetRevision? Revision = null)
{
    public bool IsAbsent => LocalDepotPath == null && Revision == null;
    public bool IsImage => P4ChangelistSource.IsImagePath(Revision?.DepotPath ?? LocalDepotPath);
}

public sealed partial class P4ChangelistSource
{
    internal const int HistoryPageSize = 50;
    internal static bool IsHistoryPath(string path) => IsDepotPath(path);
    internal static bool IsImagePath(string? path) =>
        Path.GetExtension(path)?.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp";
    internal static bool IsHistoryText(P4HistoryRevision revision) =>
        !IsUnrealPath(revision.Version.DepotPath) && IsTextFileType(BaseFileType(revision.FileType));

    internal static bool HistoryIsText(P4HistoryRevision revision)
    {
        var type = BaseFileType(revision.FileType);
        if (type != "symlink" && IsUnrealPath(revision.Version.DepotPath)) return false;
        if (IsTextFileType(type)) return true;
        throw new NotSupportedException(Tr("changelists.unsupportedType", revision.Version.Spec, revision.FileType));
    }

    internal async Task<P4HistoryPage> ReadHistoryAsync(string workspace, P4WorkspaceConnection? connection,
        string depotPath, int? throughRevision, CancellationToken cancellationToken, int count = HistoryPageSize)
    {
        var rows = await ReadHistoryRangeAsync(workspace, connection, depotPath, 1, throughRevision,
            count + 1, cancellationToken).ConfigureAwait(false);
        if (rows.Count <= count) return new(rows, null);
        return new(rows.Take(count).ToArray(), rows[count - 1].Version.Revision - 1);
    }

    internal async Task<P4AssetRevision?> ReadPreviousNameAsync(string workspace, P4WorkspaceConnection? connection,
        string depotPath, CancellationToken token)
    {
        if (!IsHistoryPath(depotPath)) throw new ArgumentException(Tr("changelists.specifyOneFile"));
        using var operation = BeginOperation(token);
        // A rename can predate the first 50 revisions. Only "moved from" is an old
        // name, even when a branch or a copy is recorded on the very same revision.
        P4AssetRevision? previous = null;
        var newest = 0;
        var result = await RunWithPathsAsync(workspace, ["-ztag", "-Mj", "integrated"], [depotPath],
            QueryTimeout, operation.Token, connection, onRecord: row =>
            {
                var from = Value(row, "fromFile");
                if (Value(row, "toFile") != depotPath || Value(row, "how") != "moved from" ||
                    !TryRevision(Value(row, "endToRev"), out var to) || to <= newest ||
                    !IsHistoryPath(from) || !TryRevision(Value(row, "endFromRev"), out var rev)) return;
                newest = to;
                previous = new(from, rev);
            }).ConfigureAwait(false);
        ThrowIfFailed(result, ReadTagged(result.Output));
        return previous;
    }

    internal async Task<P4HistoryRevision> ReadHeadRevisionAsync(string workspace, P4WorkspaceConnection? connection,
        string depotPath, CancellationToken cancellationToken)
    {
        var rows = await ReadHistoryRangeAsync(workspace, connection, depotPath, 1, null, 1, cancellationToken)
            .ConfigureAwait(false);
        return rows.SingleOrDefault() ?? throw new IOException(Tr("changelists.noHead"));
    }

    internal async Task<P4HistoryRevision> ReadHistoryRevisionAsync(string workspace, P4WorkspaceConnection? connection,
        P4AssetRevision revision, CancellationToken cancellationToken)
    {
        var rows = await ReadHistoryRangeAsync(workspace, connection, revision.DepotPath,
            revision.Revision, revision.Revision, 1, cancellationToken).ConfigureAwait(false);
        return rows.SingleOrDefault() ?? throw new IOException(Tr("changelists.noHistory", revision.Spec));
    }

    private async Task<IReadOnlyList<P4HistoryRevision>> ReadHistoryRangeAsync(string workspace, P4WorkspaceConnection? connection,
        string depotPath, int from, int? through, int limit, CancellationToken cancellationToken)
    {
        if (!IsHistoryPath(depotPath)) throw new ArgumentException(Tr("changelists.needFullDepotPath"));
        using var operation = BeginOperation(cancellationToken);
        var spec = through.HasValue ? FormattableString.Invariant($"{depotPath}#{from},{through}") : depotPath;
        var result = await RunWithPathsAsync(workspace, ["-ztag", "-Mj", "filelog", "-l", "-m", limit.ToString(CultureInfo.InvariantCulture)],
            [spec], QueryTimeout, operation.Token, connection).ConfigureAwait(false);
        var records = ReadTagged(result.Output);
        ThrowIfFailed(result, records);
        return ParseHistoryRows(records, depotPath, from, through, limit);
    }

    internal static IReadOnlyList<P4HistoryRevision> ParseHistoryRows(IEnumerable<IReadOnlyDictionary<string, string>> records,
        string depotPath, int from, int? through, int limit)
    {
        var revisions = new List<P4HistoryRevision>();
        foreach (var record in records)
        {
            // filelog may additionally return rename ancestry. Keep each path's cursor independent.
            if (!StringComparer.Ordinal.Equals(Value(record, "depotFile"), depotPath)) continue;
            for (var i = 0; record.TryGetValue($"rev{i}", out var value); i++)
            {
                if (!TryRevision(value, out var revision) || !TryRevision(Value(record, $"change{i}"), out var change))
                    throw new IOException(Tr("changelists.incompleteHistory"));
                if (revision < from || revision > through) continue;
                var movedFrom = new HashSet<P4AssetRevision>();
                var movedInto = new HashSet<P4AssetRevision>();
                var undid = new HashSet<P4UndoRange>();
                var undoneBy = new HashSet<P4AssetRevision>();
                var version = new P4AssetRevision(depotPath, revision);
                var howPrefix = $"how{i},";
                foreach (var (key, how) in record)
                {
                    if (!key.StartsWith(howPrefix, StringComparison.Ordinal) || how is not ("moved from" or "moved into" or "undid" or "undone by")) continue;
                    var suffix = key[3..];
                    var path = Value(record, $"file{suffix}");
                    if (!IsHistoryPath(path) || !TryRevision(Value(record, $"erev{suffix}"), out var end)) continue;
                    var other = new P4AssetRevision(path, end);
                    if (how == "moved from") movedFrom.Add(other);
                    if (how == "moved into") movedInto.Add(other);
                    if (how == "undone by" && other != version) undoneBy.Add(other);
                    if (how != "undid") continue;
                    // The tagged start is the exclusive integration base, not the first undone revision.
                    var start = Value(record, $"srev{suffix}");
                    if (!int.TryParse(start.TrimStart('#'), NumberStyles.None, CultureInfo.InvariantCulture, out var firstBase) &&
                        start != "#none") continue;
                    if (firstBase >= end) continue;
                    var range = new P4UndoRange(path, firstBase + 1, end);
                    if (!range.Contains(version)) undid.Add(range);
                }
                var time = long.TryParse(Value(record, $"time{i}"), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                    && seconds <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(seconds) : (DateTimeOffset?)null;
                revisions.Add(new(version, change, Value(record, $"user{i}"), time,
                    Value(record, $"action{i}"), Value(record, $"desc{i}"), Value(record, $"type{i}"),
                    movedFrom.Count == 1 ? movedFrom.Single() : null)
                    {
                        MovedInto = movedInto.Count == 1 ? movedInto.Single() : null,
                        Undid = undid.ToArray(), UndoneBy = undoneBy.ToArray(),
                    });
            }
        }
        return revisions.DistinctBy(row => row.Version.Revision).OrderByDescending(row => row.Version.Revision).Take(limit).ToArray();
    }

    internal static P4HistoryRevision[] IncludeUndoBacklinks(IReadOnlyList<P4HistoryRevision> rows)
    {
        // P4 records “undone by” only at the end of an undone range. Mark the other loaded versions too.
        var ranges = rows.SelectMany(r => r.Undid.Select(range => (r.Version, Range: range))).ToArray();
        if (ranges.Length == 0) return rows.ToArray();
        return rows.Select(row =>
        {
            var missing = ranges.Where(link => link.Range.Contains(row.Version) && !row.UndoneBy.Contains(link.Version))
                .Select(link => link.Version).Distinct().ToArray();
            return missing.Length == 0 ? row : row with { UndoneBy = [.. row.UndoneBy, .. missing] };
        }).ToArray();
    }

    internal static async Task<P4SubmittedLocal> ReadSubmittedLocalAsync(P4WorkspaceRecord ws, string depotPath, CancellationToken token)
    {
        if (!IsHistoryPath(depotPath)) throw new ArgumentException(Tr("changelists.specifyOneFile"));
        var records = await WorkspaceCommandAsync(ws, ["fstat", "-T", "depotFile,clientFile,isMapped,haveRev,headRev"],
            [depotPath], token, allowEmpty: true).ConfigureAwait(false);
        var row = records.SingleOrDefault(r => Value(r, "depotFile") == depotPath);
        if (row == null || !row.ContainsKey("isMapped")) return new(null, false, null, null);
        var path = Value(row, "clientFile");
        if (!Path.IsPathFullyQualified(path)) throw new IOException(Tr("changelists.noLocalPath"));
        path = WorkspacePath(ws, path);
        var exists = false;
        try { exists = (File.GetAttributes(path) & FileAttributes.Directory) == 0; }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        return new(path, exists, TryRevision(Value(row, "haveRev"), out var have) ? have : null,
            TryRevision(Value(row, "headRev"), out var head) ? head : null);
    }

    private static void ValidateSubmittedRevision(P4AssetRevision revision)
    {
        if (!IsHistoryPath(revision.DepotPath) || revision.Revision <= 0 || revision.ShelvedChange != 0)
            throw new ArgumentException(Tr("changelists.specifySubmittedRev"));
    }

    // Let p4 stream to disk with the client's text conversion. Publish only the exact
    // requested revision, and only after the process has closed the whole file.
    internal static async Task WriteHistoryCopyAsync(string workspace, P4WorkspaceConnection connection,
        P4AssetRevision version, string path, CancellationToken token)
    {
        ValidateSubmittedRevision(version);
        ValidateHistoryCopyPath(workspace, path);
        token.ThrowIfCancellationRequested();
        var temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $".heron-{Guid.NewGuid():N}.tmp");
        var staged = new FileInfo(temporary);
        try
        {
            var result = await RunWithPathsAsync(workspace, ["-ztag", "-Mj", "print", "-o"], [temporary, version.Spec],
                TimeSpan.FromHours(2), token, connection).ConfigureAwait(false);
            var rows = ReadTagged(result.Output);
            ThrowIfFailed(result, rows);
            if (!staged.Exists || staged.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException(Tr("changelists.printMissing", DisplayPath(version.Spec)));
            ValidateHistoryCopy(version, rows, staged.Length);
            staged.IsReadOnly = false;
            ValidateHistoryCopyPath(workspace, path);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: false);
        }
        catch
        {
            try
            {
                staged.Refresh();
                if (staged.Exists && !staged.Attributes.HasFlag(FileAttributes.ReparsePoint)) staged.IsReadOnly = false;
                staged.Delete();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    internal static void ValidateHistoryCopy(P4AssetRevision version,
        IReadOnlyList<IReadOnlyDictionary<string, string>> rows, long length)
    {
        // A missing revision can be a warning with exit code 0. A real empty
        // revision has a depotFile/rev record. Other informational output is fine.
        var files = rows.Where(r => r.ContainsKey("depotFile")).Take(2).ToArray();
        if (files is not [var row] || Value(row, "depotFile") != version.DepotPath ||
            !TryRevision(Value(row, "rev"), out var rev) || rev != version.Revision ||
            Value(row, "action") is "delete" or "move/delete" or "archive" or "purge")
            throw new IOException(Tr("changelists.revisionMissing", DisplayPath(version.Spec)));

        // Text conversion can legitimately change the size on disk.
        if (BaseFileType(Value(row, "type")) == "binary" &&
            long.TryParse(Value(row, "fileSize"), NumberStyles.None, CultureInfo.InvariantCulture, out var size) && size != length)
            throw new IOException(Tr("changelists.sizeMismatch", DisplayPath(version.Spec)));
    }

    internal static void ValidateHistoryCopyPath(string workspace, string destination)
    {
        if (!Path.IsPathFullyQualified(workspace) || !Path.IsPathFullyQualified(destination))
            throw new ArgumentException(Tr("changelists.saveOutsidePath"));
        var target = Path.GetFullPath(destination);
        var relative = Path.GetRelativePath(workspace, target);
        if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new IOException(Tr("changelists.saveOutsideWorkspace"));
        if (Path.Exists(target) || Path.GetFileName(target).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new IOException(Tr("changelists.targetExists"));
        for (var directory = Directory.GetParent(target); directory != null; directory = directory.Parent)
            if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException(Tr("changelists.realFolder"));
    }

    // Read previews from stdout. A thumbnail grid must not fetch six full UE packages at once.
    internal static Task<byte[]> ReadSubmittedBytesAsync(P4WorkspaceRecord ws, P4AssetRevision revision, int limit, CancellationToken token) =>
        ReadRevisionBytesAsync(ws.Root, ws.ToConnection(), revision, limit, false, token);

    internal const int ThumbnailHeaderBytes = 2 * 1024 * 1024;

    internal async Task<byte[]> ReadThumbnailHeaderAsync(string workspace, P4WorkspaceConnection? connection,
        P4AssetRevision revision, CancellationToken token)
    {
        if (!IsUnrealPath(revision.DepotPath)) throw new ArgumentException(Tr("changelists.chooseUnreal"));
        using var operation = BeginOperation(token);
        return await ReadRevisionBytesAsync(workspace, connection, revision, ThumbnailHeaderBytes, true, operation.Token)
            .ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadRevisionBytesAsync(string workspace, P4WorkspaceConnection? connection,
        P4AssetRevision revision, int limit, bool headerOnly, CancellationToken token)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        ValidateSubmittedRevision(revision);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(PrintTimeout);
        var ct = deadline.Token;
        ct.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(FindExecutable("p4.exe") ?? throw new FileNotFoundException(Tr("changelists.p4Missing")))
        {
            WorkingDirectory = workspace, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = Utf8, StandardErrorEncoding = Utf8,
        };
        foreach (var (option, value) in new[] { ("-p", connection?.Port), ("-u", connection?.User), ("-c", connection?.Client),
            ("-C", connection?.Charset ?? Environment.GetEnvironmentVariable("P4CHARSET")) })
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            start.ArgumentList.Add(option);
            start.ArgumentList.Add(value);
        }
        foreach (var arg in new[] { "-x", "-", "print", "-q" }) start.ArgumentList.Add(arg);
        if (headerOnly)
        {
            start.ArgumentList.Add("--size");
            start.ArgumentList.Add(limit.ToString(CultureInfo.InvariantCulture));
        }
        using var process = Process.Start(start) ?? throw new IOException(Tr("changelists.p4StartFailed"));
        using var stop = ct.Register(() => StopProcess(process));
        var error = process.StandardError.ReadToEndAsync(ct);
        try
        {
            try
            {
                await process.StandardInput.WriteAsync((revision.Spec + "\n").AsMemory(), ct).ConfigureAwait(false);
                await process.StandardInput.DisposeAsync().ConfigureAwait(false);
            }
            catch (IOException) { /* P4 may exit before reading the spec. */ }
            var bytes = await ReadComparisonBytesAsync(process.StandardOutput.BaseStream, limit, ct).ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            var diagnostic = await error.ConfigureAwait(false);
            ThrowIfFailed(new(process.ExitCode, "", diagnostic));
            if (bytes.Length == 0 && !string.IsNullOrWhiteSpace(diagnostic))
                throw new IOException(Tr("changelists.cannotRead", DisplayPath(revision.Spec), diagnostic.Trim()));
            return bytes;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new P4ConnectionException(Tr("changelists.readTimeout"));
        }
        finally { StopProcess(process); }
    }

    internal static async Task<byte[]> ReadComparisonBytesAsync(Stream stream, int limit, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        while (true)
        {
            var size = (int)Math.Min(buffer.Length, limit - output.Length + 1);
            var count = await stream.ReadAsync(buffer.AsMemory(0, size), token).ConfigureAwait(false);
            if (count == 0) return output.ToArray();
            if (output.Length + count > limit) throw new IOException(Tr("changelists.tooLarge"));
            output.Write(buffer, 0, count);
        }
    }

    internal async Task<int?> ReadHaveRevisionAsync(string workspace, P4WorkspaceConnection? connection,
        string depotPath, CancellationToken cancellationToken)
    {
        if (!IsHistoryPath(depotPath)) throw new ArgumentException(Tr("changelists.unsupportedDepotPath"));
        using var operation = BeginOperation(cancellationToken);
        var result = await RunWithPathsAsync(workspace, ["-ztag", "-Mj", "fstat", "-T", "depotFile,haveRev"],
            [depotPath], WorkspaceTimeout, operation.Token, connection).ConfigureAwait(false);
        var records = ReadTagged(result.Output);
        ThrowIfFailed(result, records);
        var record = records.SingleOrDefault(row => Value(row, "depotFile") == depotPath);
        return record != null && TryRevision(Value(record, "haveRev"), out var have) ? have : null;
    }

    internal async Task<P4StagedAssetPair> StageHistoryAsync(string workspace, P4WorkspaceConnection? connection,
        P4VersionInput left, P4VersionInput? right, bool isText, CancellationToken cancellationToken)
    {
        if (left.IsAbsent && (right == null || right.IsAbsent))
            throw new IOException(Tr("changelists.noFileContent"));
        var image = left.IsImage || right?.IsImage == true;
        if (image && (!left.IsAbsent && !left.IsImage || right is { IsAbsent: false, IsImage: false }))
            throw new IOException(Tr("changelists.chooseImageSides"));
        ValidateRevision(left.Revision, isText, image);
        ValidateRevision(right?.Revision, isText, image);
        using var operation = BeginOperation(cancellationToken);
        var token = operation.Token;
        return await StageVersionsCoreAsync(pair => Load(left, pair, "left"),
            pair => right == null ? Task.FromResult<string?>(null) : Load(right, pair, "right"), token).ConfigureAwait(false);

        async Task<string?> Load(P4VersionInput input, DirectoryInfo pair, string side)
        {
            if (input.LocalDepotPath is { } local)
                return await ResolvePendingRightAsync(local, workspace, connection, token).ConfigureAwait(false);
            return await PrintAsync(input.Revision, workspace, pair, side, isText, token, connection).ConfigureAwait(false);
        }
    }
}
