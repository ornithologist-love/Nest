using System.Globalization;

namespace HeronUAssetDiff;

internal sealed record P4Submission(int Change, string User, string Client, DateTimeOffset? Time, string Description)
{
    internal static bool TryNumber(string? text, out int change)
    {
        var value = text?.Trim();
        if (value?.StartsWith("CL", StringComparison.OrdinalIgnoreCase) == true) value = value[2..].TrimStart();
        else if (value?.StartsWith("@=", StringComparison.Ordinal) == true) value = value[2..];
        else if (value?.StartsWith('@') == true) value = value[1..];
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out change) && change > 0;
    }

    public string Line => Description.Split('\n', 2)[0].Trim();
    public string Label => $"CL {Change}  ·  {User}  ·  {(Time is { } time ? time.ToLocalTime().ToString("yyyy-MM-dd HH:mm", Catalog.FormatCulture) : "")}";
}
internal sealed record P4SubmissionRange
{
    internal bool ByDate { get; }
    internal string First { get; }
    internal string Last { get; }
    internal string Label => (ByDate ? "" : "CL ") + (First == Last ? First : Tr("history.rangeTo", First, Last));

    internal P4SubmissionRange(DateOnly first, DateOnly last)
    {
        if (first > last) throw new ArgumentException(Tr("history.endBeforeStart"));
        ByDate = true;
        First = first.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        Last = last.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    internal P4SubmissionRange(int first, int last)
    {
        if (first <= 0 || last < first) throw new ArgumentException(Tr("history.invalidClRange"));
        First = first.ToString(CultureInfo.InvariantCulture);
        Last = last.ToString(CultureInfo.InvariantCulture);
    }

    // P4 dates use the server's calendar. A CL cursor avoids dropping or
    // repeating entries that share the same second at the page boundary.
    internal string Spec(int? before)
    {
        var from = ByDate ? First.Replace('-', '/') + ":00:00:00" : First;
        var through = before.HasValue ? (before.Value - 1).ToString(CultureInfo.InvariantCulture) :
            ByDate ? Last.Replace('-', '/') + ":23:59:59" : Last;
        return $"@{from},@{through}";
    }
}

internal sealed record P4SubmissionPage(IReadOnlyList<P4Submission> Items, int? Before);
internal sealed record P4SubmissionDetails(P4Submission Header, IReadOnlyList<P4HistoryRevision> Files, int? WholeFileCount = null);
internal sealed record P4SubmissionAuthor(string User, string Name);

// Have is the sync record, not a check of the file's contents. Compare it to this
// submission, not to head. The sync review still checks disk edits before any write.
internal sealed record P4SubmissionStamp(string Label, bool NeedsUpdate = false)
{
    internal static P4SubmissionStamp ForFile(P4HistoryRevision submitted, P4LocalFile file)
    {
        var target = submitted.Version.Revision;
        var suffix = file.Have > 0 ? $" #{file.Have}/{file.Head}" : $" –/{file.Head}";
        var state = file.Action switch
        {
            "move/delete" => Tr("history.pendingRenameOld"),
            "move/add" => Tr("history.pendingRenameNew"),
            "delete" => Tr("common.markedForDelete"),
            "add" => Tr("history.pendingAdd"),
            _ when file.Open => Tr("common.checkedOut"),
            _ when submitted.Action == "move/delete" => Tr("history.renamedInChange"),
            _ when submitted.IsAbsent => Tr("history.deletedInChange"),
            _ when submitted.IsPurged => Tr("history.contentArchived"),
            _ when file.HeadAction == "move/delete" => Tr("history.alreadyRenamed"),
            _ when file.Deleted => Tr("history.headDeleted"),
            _ when file.Have == 0 && file.Exists => Tr("history.localFilePresent"),
            _ when file.Have == 0 => Tr("history.notSynced"),
            _ when file.Missing => Tr("common.localMissing"),
            _ when file.Have < target => Tr("history.behind"),
            _ when file.Have > target => Tr("history.newer"),
            _ => Tr("history.sameRevision"),
        };
        var update = !file.Open && !file.Unresolved && !file.Deleted && !submitted.IsAbsent && !submitted.IsPurged &&
            file.Head >= target && file.Have <= target && (file.Have > 0 || !file.Exists) &&
            (file.Have < target || file.Missing);
        return new(state + suffix, update);
    }
}
internal sealed record P4LineOrigin(int Number, int Change, string User, string Time, string Text);

public sealed partial class P4ChangelistSource
{
    internal static bool IsSubmittedAsset(P4HistoryRevision row) =>
        IsUnrealPath(row.Version.DepotPath) && BaseFileType(row.FileType) != "symlink";

    internal static bool CanDiffSubmitted(P4HistoryRevision row) =>
        !row.IsPurged && BaseFileType(row.FileType) != "symlink" &&
        (IsSubmittedAsset(row) || IsImagePath(row.Version.DepotPath) || IsHistoryText(row));

    private static P4Submission Submission(IReadOnlyDictionary<string, string> row)
    {
        if (!TryRevision(Value(row, "change"), out var number) || Value(row, "status") != "submitted")
            throw new IOException(Tr("history.selectSubmittedCl"));
        var time = long.TryParse(Value(row, "time"), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            && seconds <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(seconds) : (DateTimeOffset?)null;
        return new(number, Value(row, "user"), Value(row, "client"), time, Value(row, "desc").Trim());
    }

    // A local ".../*part*" skips files directly in the chosen directory.
    // "...part*" also matches those files. The final '*' never crosses a slash.
    internal static string SubmissionPath(P4WorkspaceRecord ws, string folder, string name)
    {
        var root = LocalSpec(ws, folder, true);
        if (name.Length == 0) return root;
        if (name.Any(char.IsControl) || name.Contains("...", StringComparison.Ordinal) ||
            name.IndexOfAny(['/', '\\', '*', '?', ':', '"', '<', '>', '|']) >= 0)
            throw new ArgumentException(Tr("history.fileNameHint"));
        return root + EscapePathText(name) + "*";
    }

    internal static async Task<List<P4SubmissionAuthor>> SubmissionAuthorsAsync(P4WorkspaceRecord ws, CancellationToken token)
    {
        var people = new List<P4SubmissionAuthor>();
        var result = await RunAsync(ws.Root, ["-ztag", "-Mj", "users"], QueryTimeout, token,
            connection: ws.ToConnection(), onRecord: row =>
            {
                var user = Value(row, "User");
                if (user.Length == 0) return;
                var name = Value(row, "FullName").Trim();
                people.Add(new(user, name is "*hidden*" || name == user ? "" : name));
            }).ConfigureAwait(false);
        ThrowIfFailed(result, ReadTagged(result.Output));
        return people;
    }

    internal static async Task<P4SubmissionPage> SubmittedAsync(P4WorkspaceRecord ws, string folder, string user,
        int? before, CancellationToken token, string client = "", P4SubmissionRange? range = null, string fileName = "")
    {
        if (before is <= 1) return new([], null);
        if (user.Any(char.IsControl) || user.StartsWith('-')) throw new ArgumentException(Tr("history.invalidUser"));
        if (client.Any(char.IsControl) || client.StartsWith('-')) throw new ArgumentException(Tr("history.invalidWorkspace"));
        // -e is a *lower* bound. Page towards older changes using an upper
        // revision bound on the path. By default show every client's changes.
        var spec = SubmissionPath(ws, folder, fileName) + (range?.Spec(before) ??
            (before.HasValue ? FormattableString.Invariant($"@1,@{before - 1}") : ""));
        string[] args = ["changes", "-s", "submitted", "-l", "-m", (HistoryPageSize + 1).ToString(CultureInfo.InvariantCulture)];
        if (user.Length > 0) args = [.. args, "-u", user];
        if (client.Length > 0) args = [.. args, "-c", client];
        var rows = await WorkspaceCommandAsync(ws, args, [spec], token, allowEmpty: true).ConfigureAwait(false);
        var items = rows.Where(r => r.ContainsKey("change")).Select(Submission).ToArray();
        return new(items.Take(HistoryPageSize).ToArray(), items.Length > HistoryPageSize ? items[HistoryPageSize - 1].Change : null);
    }

    private static async Task<Dictionary<string, string>> ReadDescriptionAsync(string root,
        P4WorkspaceConnection? connection, int number, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(number);
        var id = ChangeSpec(number);
        var result = await RunAsync(root, ["-ztag", "-Mj", "describe", "-s", id], QueryTimeout, token,
            connection: connection).ConfigureAwait(false);
        var rows = ReadTagged(result.Output);
        var renumbered = rows.Any(r => Value(r, "generic") == "17");
        if (renumbered)
        {
            // P4 can replace a pending number with a new submitted number.
            result = await RunAsync(root, ["-ztag", "-Mj", "describe", "-s", "-O", id], QueryTimeout, token,
                connection: connection).ConfigureAwait(false);
            rows = ReadTagged(result.Output);
        }
        ThrowIfFailed(result, rows);
        var row = rows.SingleOrDefault(r => r.ContainsKey("change"));
        if (row == null || !TryRevision(Value(row, "change"), out _) ||
            (renumbered ? Value(row, "oldChange") != id || Value(row, "status") != "submitted" : Value(row, "change") != id))
            throw new IOException(Tr("history.clNotFound", number));
        return row;
    }

    internal static async Task<P4SubmissionDetails> DescribeSubmissionAsync(P4WorkspaceRecord ws, int number,
        CancellationToken token)
    {
        var row = await ReadDescriptionAsync(ws.Root, ws.ToConnection(), number, token).ConfigureAwait(false);
        var header = Submission(row);
        var files = new List<P4HistoryRevision>();
        for (var i = 0; row.TryGetValue($"depotFile{i}", out var path); i++)
        {
            if (!IsDepotPath(path) || !TryRevision(Value(row, $"rev{i}"), out var revision))
                throw new IOException(Tr("history.invalidFileRevision"));
            files.Add(new(new(path, revision), header.Change, header.User, header.Time, Value(row, $"action{i}"),
                header.Description, Value(row, $"type{i}"), null));
        }
        return new(header, files);
    }

    internal static async Task<P4SubmissionDetails> ReadSubmissionInScopeAsync(P4WorkspaceRecord ws, int number,
        string folder, string fileName, CancellationToken token)
    {
        var submission = await DescribeSubmissionAsync(ws, number, token).ConfigureAwait(false);
        if (fileName.Length == 0 && LocalPaths.Equals(Path.TrimEndingDirectorySeparator(ws.Root), folder)) return submission;
        // Match the server's actual client view, case rules and file revisions. A depot basename
        // alone cannot separate identically named files inside and outside the selected directory.
        var change = ChangeSpec(submission.Header.Change);
        var spec = SubmissionPath(ws, folder, fileName) + "@=" + change;
        var versions = new HashSet<P4AssetRevision>();
        await WorkspaceCommandAsync(ws, ["files"], [spec], token, allowEmpty: true, onRecord: row =>
        {
            if (Value(row, "change") == change && TryRevision(Value(row, "rev"), out var rev))
                versions.Add(new(Value(row, "depotFile"), rev));
        }).ConfigureAwait(false);
        var matches = submission.Files.Where(f => versions.Contains(f.Version)).ToArray();
        return new(submission.Header, matches, submission.Files.Count);
    }

    internal static async Task<IReadOnlyList<P4LineOrigin>> LineOriginsAsync(string root, P4WorkspaceConnection? connection,
        P4HistoryRevision revision, CancellationToken token)
    {
        if (revision.IsAbsent || revision.IsPurged || revision.Version.Revision <= 0 ||
            !IsDepotPath(revision.Version.DepotPath) || !HistoryIsText(revision))
            throw new ArgumentException(Tr("history.annotateTextOnly"));
        var lines = new List<P4LineOrigin>();
        var characters = 0L;
        var result = await RunWithPathsAsync(root, ["-ztag", "-Mj", "annotate", "-c", "-u"], [revision.Version.Spec],
            TimeSpan.FromMinutes(2), token, connection, onRecord: row =>
            {
                if (!TryRevision(Value(row, "lower"), out var change)) return;
                var text = Value(row, "data").TrimEnd('\r', '\n');
                characters += text.Length;
                if (lines.Count == 100000 || characters > 8 * 1024 * 1024)
                    throw new IOException(Tr("history.annotateTooLarge"));
                lines.Add(new(lines.Count + 1, change, Value(row, "user"), Value(row, "time"), text));
            }).ConfigureAwait(false);
        ThrowIfFailed(result, ReadTagged(result.Output));
        return lines;
    }
}
