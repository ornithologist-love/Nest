using System.Globalization;
using System.Text;

namespace HeronUAssetDiff;

internal sealed record P4SyncFile(string Path, int Revision, string Action, long Bytes, P4LocalFile? Opened = null,
    int Have = 0, string Depot = "")
{
    // A historical read must not overwrite a draft saved while the preview was open.
    internal bool? ExistedAtPreview { get; init; }
}
internal sealed record P4SyncPreview(P4WorkspaceRecord Workspace, string[] Scope, IReadOnlyList<P4SyncFile> Files,
    IReadOnlyList<P4SyncEntry> Protected);
internal enum P4SyncOutcome { Updated, Protected, Resolve }
internal sealed record P4SyncEntry(string Path, P4SyncOutcome Outcome, string Action);

// Keep the user's intent and the reviewed lock-release scope together when
// the desktop hands the selection to the executor.
internal readonly record struct P4RevertReopen
{
    private readonly HashSet<string>? confirmedExclusive;
    private P4RevertReopen(bool requested, HashSet<string>? confirmedExclusive = null)
    {
        Requested = requested;
        this.confirmedExclusive = confirmedExclusive;
    }

    internal bool Requested { get; }
    internal static P4RevertReopen FromReview(bool requested, bool acknowledged, IReadOnlyList<P4LocalFile> files) =>
        new(requested, requested && acknowledged ? files.Where(f => f.Exclusive).Select(f => f.Depot).ToHashSet(StringComparer.Ordinal) : null);

    internal bool Allows(P4LocalFile file) => !Requested || !file.Exclusive || confirmedExclusive?.Contains(file.Depot) == true;

    public static implicit operator P4RevertReopen(bool requested) => new(requested);
    public static implicit operator bool(P4RevertReopen reopen) => reopen.Requested;
}

internal enum P4HunkChoice { Local, Source, Both }
internal sealed record P4ConflictHunk(int BaseStart, string[] Base, string[] Local, string[] Source);

internal sealed class P4ConflictHunkPlan
{
    internal const int MaxBytes = 1024 * 1024;
    private const int MaxDiffCells = 4_000_000;
    private const int MaxHunks = 200;
    private readonly List<(string[] Lines, int Hunk)> segments = [];
    private readonly List<P4ConflictHunk> hunks = [];
    internal IReadOnlyList<P4ConflictHunk> Hunks => hunks;

    private sealed record Edit(int Start, int End, string[] Lines, bool Local);

    internal static P4ConflictHunkPlan Build(string baseline, string local, string source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var original = Lines(baseline);
        var left = Diff(original, Lines(local), true, token);
        var right = Diff(original, Lines(source), false, token);
        var edits = left.Concat(right).OrderBy(e => e.Start).ThenBy(e => e.End).ToArray();
        var plan = new P4ConflictHunkPlan();
        var cursor = 0;
        for (var i = 0; i < edits.Length;)
        {
            token.ThrowIfCancellationRequested();
            var first = edits[i];
            var start = first.Start;
            var end = first.End;
            var next = i + 1;
            // Insertions conflict at the same point or strictly inside a
            // replacement, not on its boundaries.
            while (next < edits.Length && (edits[next].Start < end ||
                start == end && edits[next].Start == start && edits[next].End == end))
                end = Math.Max(end, edits[next++].End);

            plan.Add(original[cursor..start]);
            if (next == i + 1) plan.Add(first.Lines);
            else
            {
                var mine = Project(true);
                var theirs = Project(false);
                if (mine.SequenceEqual(theirs, StringComparer.Ordinal)) plan.Add(mine);
                else
                {
                    if (plan.hunks.Count == MaxHunks) throw new NotSupportedException("冲突段过多，请使用 P4V 合并工具。");
                    plan.segments.Add(([], plan.hunks.Count));
                    plan.hunks.Add(new(start, original[start..end], mine, theirs));
                }

                string[] Project(bool isLocal)
                {
                    var lines = new List<string>();
                    var pos = start;
                    for (var j = i; j < next; j++)
                    {
                        var edit = edits[j];
                        if (edit.Local != isLocal) continue;
                        lines.AddRange(original[pos..edit.Start]);
                        lines.AddRange(edit.Lines);
                        pos = edit.End;
                    }
                    lines.AddRange(original[pos..end]);
                    return lines.ToArray();
                }
            }
            cursor = end;
            i = next;
        }
        plan.Add(original[cursor..]);
        return plan;
    }

    private void Add(string[] lines)
    {
        if (lines.Length > 0) segments.Add((lines, -1));
    }

    internal string Compose(IReadOnlyList<P4HunkChoice?> choices)
    {
        if (choices.Count != hunks.Count || choices.Any(c => c is not (P4HunkChoice.Local or P4HunkChoice.Source or P4HunkChoice.Both)))
            throw new InvalidOperationException("请逐段选择解决方式。");
        var output = new StringBuilder();
        foreach (var (lines, index) in segments)
        {
            if (index < 0) Append(lines);
            else
            {
                if (choices[index] is P4HunkChoice.Local or P4HunkChoice.Both) Append(hunks[index].Local);
                if (choices[index] is P4HunkChoice.Source or P4HunkChoice.Both) Append(hunks[index].Source);
            }
        }
        return output.ToString();

        void Append(string[] lines)
        {
            foreach (var line in lines)
            {
                if (output.Length > 0 && output[^1] != '\n') output.Append('\n');
                output.Append(line);
            }
        }
    }

    // Each token includes its terminator, so EOF and a trailing newline are
    // distinct and a deletion is not confused with inserting a blank line.
    private static string[] Lines(string text)
    {
        var lines = new List<string>();
        var start = 0;
        while (text.IndexOf('\n', start) is var end && end >= 0)
        {
            lines.Add(text[start..++end]);
            start = end;
        }
        if (start < text.Length) lines.Add(text[start..]);
        return lines.ToArray();
    }

    private static List<Edit> Diff(string[] original, string[] other, bool local, CancellationToken token)
    {
        var start = 0;
        var end = original.Length;
        var otherEnd = other.Length;
        while (start < end && start < otherEnd && original[start] == other[start]) start++;
        while (end > start && otherEnd > start && original[end - 1] == other[otherEnd - 1]) { end--; otherEnd--; }
        if (start == end || start == otherEnd)
            return end == otherEnd ? [] : [new(start, end, other[start..otherEnd], local)];

        // Bound the worst case without a dependency on the desktop diff renderer.
        var width = otherEnd - start + 1;
        var cells = (long)(end - start + 1) * width;
        if (cells > MaxDiffCells) throw new NotSupportedException("文本改动范围过大，请使用 P4V 合并工具。");
        var lengths = new int[(int)cells];
        for (var i = end - 1; i >= start; i--)
        {
            token.ThrowIfCancellationRequested();
            for (var j = otherEnd - 1; j >= start; j--)
            {
                var k = (i - start) * width + j - start;
                lengths[k] = original[i] == other[j] ? 1 + lengths[k + width + 1] : Math.Max(lengths[k + 1], lengths[k + width]);
            }
        }
        var result = new List<Edit>();
        for (int i = start, j = start; i < end || j < otherEnd;)
        {
            if (i < end && j < otherEnd && original[i] == other[j]) { i++; j++; continue; }
            var from = i;
            var to = j;
            do
            {
                var k = (i - start) * width + j - start;
                if (j == otherEnd || i < end && lengths[k + width] >= lengths[k + 1]) i++;
                else j++;
            }
            while ((i < end || j < otherEnd) && !(i < end && j < otherEnd && original[i] == other[j]));
            // An equal-length run can contain independent adjacent line edits
            // or an identical edit made by both users. Compare them individually.
            if (i - from == j - to)
            {
                for (var offset = 0; offset < i - from; offset++)
                    result.Add(new(from + offset, from + offset + 1, [other[to + offset]], local));
            }
            else result.Add(new(from, i, other[to..j], local));
        }
        return result;
    }
}

internal sealed record P4ConflictText(string Content, Encoding Encoding, int BomLength, string Newline)
{
    internal static P4ConflictText Read(byte[] bytes, bool preserveFormat = false)
    {
        var data = bytes.AsSpan();
        Encoding encoding = new UTF8Encoding(false, true);
        if (data.StartsWith(new byte[] { 0xff, 0xfe, 0, 0 }) || data.StartsWith(new byte[] { 0, 0, 0xfe, 0xff }))
            throw new NotSupportedException("按段解决不支持 UTF-32，请使用 P4V 合并工具。");
        if (data.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) encoding = new UTF8Encoding(true, true);
        else if (data.StartsWith(new byte[] { 0xff, 0xfe })) encoding = new UnicodeEncoding(false, true, true);
        else if (data.StartsWith(new byte[] { 0xfe, 0xff })) encoding = new UnicodeEncoding(true, true, true);
        var bom = encoding.GetPreamble().Length;
        string text;
        try { text = encoding.GetString(data[bom..]); }
        catch (DecoderFallbackException error) { throw new NotSupportedException("无法识别文本编码，请使用 P4V 合并工具。", error); }
        if (text.Contains('\0')) throw new NotSupportedException("文本包含空字符，请使用 P4V 合并工具。");
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var first = text.IndexOfAny(['\r', '\n']);
        var newline = first < 0 ? "" : text[first] == '\n' ? "\n" :
            first + 1 < text.Length && text[first + 1] == '\n' ? "\r\n" : "\r";
        if (preserveFormat && first >= 0 && normalized.Replace("\n", newline) != text)
            throw new NotSupportedException("本地稿混用了多种换行符，请使用 P4V 合并工具。");
        return new(normalized, encoding, bom, newline);
    }

    internal byte[] Encode(string content, string sourceNewline)
    {
        var newline = Newline.Length > 0 ? Newline : sourceNewline.Length > 0 ? sourceNewline : Environment.NewLine;
        var bytes = Encoding.GetBytes(content.Replace("\n", newline));
        return BomLength == 0 ? bytes : [.. Encoding.GetPreamble(), .. bytes];
    }
}

internal sealed record P4HunkReview(P4WorkspaceRecord Workspace, P4Conflict Conflict, P4AssetRevision Base,
    P4ConflictHunkPlan Plan, byte[] Original, P4ConflictText Local, string SourceNewline);

public sealed partial class P4ChangelistSource
{
    internal static bool CanReviewHunks(P4Conflict conflict)
    {
        // Accept-yours is only used to acknowledge a same-file sync, not to
        // record a cross-depot integration or a shelved resolve as ignored.
        var type = conflict.File.FileType;
        var modifier = type.IndexOf('+');
        return conflict.CanMerge && conflict.File.Action == "edit" && conflict.Source.DepotPath == conflict.File.Depot &&
            conflict.Source.Revision == conflict.File.Have && IsTextFileType(BaseFileType(type)) &&
            BaseFileType(type) is not ("ktext" or "kxtext") && (modifier < 0 || !type.AsSpan(modifier + 1).Contains('k'));
    }

    internal static async Task<P4HunkReview> PreviewConflictHunksAsync(P4WorkspaceRecord ws, P4Conflict conflict, CancellationToken token)
    {
        if (!CanReviewHunks(conflict)) throw new NotSupportedException("此冲突不支持按段解决，请使用 P4V 合并工具。");
        var path = conflict.File.Path;
        var baseline = await ReadConflictBaseAsync(ws, conflict, token).ConfigureAwait(false);
        var original = await ReadHunkFileAsync(path, token).ConfigureAwait(false);
        var local = P4ConflictText.Read(original, preserveFormat: true);
        var folder = CreateStagingRoot();
        try
        {
            var pair = folder.CreateSubdirectory("conflict");
            var baseText = await ReadRevisionAsync(baseline, pair, "base").ConfigureAwait(false);
            var source = await ReadRevisionAsync(conflict.Source, pair, "source").ConfigureAwait(false);
            var plan = await Task.Run(() => P4ConflictHunkPlan.Build(baseText.Content, local.Content, source.Content, token), token)
                .ConfigureAwait(false);
            return new(ws, conflict, baseline, plan, original, local, source.Newline);
        }
        finally { DeleteRoot(folder); }

        async Task<P4ConflictText> ReadRevisionAsync(P4AssetRevision revision, DirectoryInfo pair, string side)
        {
            await ValidateTextPredecessorAsync(revision, ws.Root, ws.ToConnection(), token).ConfigureAwait(false);
            var staged = await PrintAsync(revision, ws.Root, pair, side, true, token, ws.ToConnection()).ConfigureAwait(false);
            return P4ConflictText.Read(await ReadHunkFileAsync(staged!, token).ConfigureAwait(false));
        }
    }

    private static async Task<P4AssetRevision> ReadConflictBaseAsync(P4WorkspaceRecord ws, P4Conflict conflict, CancellationToken token)
    {
        var spec = WritableSpec(ws, conflict.File.Path);
        var rows = await WorkspaceCommandAsync(ws, ["resolve", "-n", "-o", "-c", ChangeSpec(conflict.File.Change)],
            [spec], token, allowEmpty: true).ConfigureAwait(false);
        var items = rows.Where(row => row.ContainsKey("resolveType")).ToArray();
        if (items is not [var row] || Value(row, "resolveType") != "content" || Value(row, "contentResolveType") != "3waytext" ||
            !LocalPaths.Equals(Value(row, "clientFile"), conflict.File.Path) || Value(row, "fromFile") != conflict.Source.DepotPath ||
            !TryRevision(Value(row, "endFromRev"), out var end) || end != conflict.Source.Revision ||
            Value(row, "baseFile") != conflict.File.Depot || !TryRevision(Value(row, "baseRev"), out var revision) || revision >= end)
            throw new IOException("无法确认同一文件的合并基线，请刷新后重试，或使用 P4V 合并工具。");
        return new(conflict.File.Depot, revision);
    }

    private static async Task<byte[]> ReadHunkFileAsync(string path, CancellationToken token, int maxBytes = P4ConflictHunkPlan.MaxBytes)
    {
        await using var file = File.OpenRead(path);
        if (file.Length > maxBytes) throw new NotSupportedException("文本超过按段解决的大小限制，请使用 P4V 合并工具。");
        var bytes = new byte[(int)file.Length];
        await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return bytes;
    }

    internal static async Task<bool> ResolveConflictHunksAsync(P4WorkspaceRecord ws, P4HunkReview review,
        IReadOnlyList<P4HunkChoice?> choices, CancellationToken token)
    {
        if (review.Workspace != ws || !CanReviewHunks(review.Conflict)) throw new InvalidOperationException("请重新预览此冲突。");
        var file = review.Conflict.File;
        var path = file.Path;
        var expected = review.Local.Encode(review.Plan.Compose(choices), review.SourceNewline);
        var replacesLocal = !expected.AsSpan().SequenceEqual(review.Original);
        var scratch = Path.Combine(Path.GetDirectoryName(path)!, $".heron-resolve-{Guid.NewGuid():N}");
        var backup = scratch + ".bak";
        var stagedByUs = false;
        try
        {
            await CheckOpenedAsync(ws, [file], token).ConfigureAwait(false);
            if (await InspectConflictAsync(ws, file, token).ConfigureAwait(false) != review.Conflict ||
                await ReadConflictBaseAsync(ws, review.Conflict, token).ConfigureAwait(false) != review.Base)
                throw new IOException("本地稿或合并来源已变化，请重新核对。");
            var spec = WritableSpec(ws, path);
            if (replacesLocal)
            {
                await using var staged = new FileStream(scratch, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stagedByUs = true;
                await staged.WriteAsync(expected, token).ConfigureAwait(false);
            }
            if (!(await ReadHunkFileAsync(path, token).ConfigureAwait(false)).AsSpan().SequenceEqual(review.Original))
                throw new IOException("本地稿在核对期间已变化，请重新预览。");
            token.ThrowIfCancellationRequested();
            if (replacesLocal)
            {
                File.Replace(scratch, path, backup);
                if (!(await ReadHunkFileAsync(backup, CancellationToken.None).ConfigureAwait(false)).AsSpan().SequenceEqual(review.Original))
                    throw new IOException("保存时本地稿同时被修改，未登记解决。");
            }

            // Now that the reviewed content is on disk, ack without rewriting it.
            // Finish verification even if the UI cancels after the disk write.
            await WorkspaceCommandAsync(ws, ["resolve", "-Ac", "-ay", "-c", ChangeSpec(file.Change)], [spec], CancellationToken.None)
                .ConfigureAwait(false);
            var status = await FileStatusAsync(ws, [file.Depot], CancellationToken.None).ConfigureAwait(false);
            if (status is not [{ Open: true, Exists: true, Unresolved: false } after] || after.Change != file.Change ||
                after.Pending != file.Pending || !LocalPaths.Equals(after.Path, path) ||
                !(await ReadHunkFileAsync(path, CancellationToken.None, maxBytes: expected.Length).ConfigureAwait(false)).AsSpan().SequenceEqual(expected))
                throw new IOException("未能核对解决后的签出状态或磁盘内容，请刷新。");
            TryDeleteHunkTemp(backup);
            return true;
        }
        catch (Exception error) when (File.Exists(backup))
        {
            throw ConflictHunkBackupFailure(backup, error);
        }
        finally { if (stagedByUs) TryDeleteHunkTemp(scratch); }
    }

    internal static IOException ConflictHunkBackupFailure(string backup, Exception error) =>
        // The desktop displays GetBaseException().Message. Keep the recovery path there too.
        new($"按段处理未完成确认，请刷新并核对磁盘内容。原稿备份：{backup}\n{error.GetBaseException().Message}");

    private static void TryDeleteHunkTemp(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static string WritableSpec(P4WorkspaceRecord ws, string path, bool folder = false,
        HashSet<string>? parents = null, bool literal = false)
    {
        var spec = LocalSpec(ws, path, folder, literal);
        EnsureNoReparsePoint(ws, path, parents);
        return spec;
    }

    private static void EnsureNoReparsePoint(P4WorkspaceRecord ws, string path, HashSet<string>? parents = null)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ws.Root));
        for (var current = Path.GetFullPath(path); current != null && !LocalPaths.Equals(root, current);
             current = Path.GetDirectoryName(current))
        {
            if (parents != null && current != path && !parents.Add(current)) break;
            var attributes = new FileInfo(current).Attributes;
            if (attributes != (FileAttributes)(-1) && attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"路径包含符号链接或联接，请先确认实际位置：{current}");
        }
    }

    internal static async Task<P4LocalFile> ResolveHistoryFileAsync(P4WorkspaceRecord ws, P4AssetRevision version,
        CancellationToken token)
    {
        if (!IsDepotPath(version.DepotPath) || version.Revision <= 0 || version.ShelvedChange != 0)
            throw new ArgumentException("请选择已提交的文件版本。");
        var current = await FileStatusAsync(ws, [version.DepotPath], token).ConfigureAwait(false);
        return current.SingleOrDefault(f => f.Depot == version.DepotPath)
            ?? throw new IOException("所选文件不在这个工作区的映射内。");
    }

    // The exact range gives membership even when sync -n reports up-to-date.
    static async Task<Dictionary<string, int>> ChangeRevisionsAsync(P4WorkspaceRecord ws, string[] specs,
        int change, CancellationToken token)
    {
        var revisions = new Dictionary<string, int>(StringComparer.Ordinal);
        await WorkspaceCommandAsync(ws, ["files"], specs, token, allowEmpty: true, timeout: TimeSpan.FromMinutes(3),
            onRecord: row =>
            {
                token.ThrowIfCancellationRequested();
                var depot = Value(row, "depotFile");
                if (depot.Length == 0 && Value(row, "generic") == "17") return;
                if (!IsDepotPath(depot) || Value(row, "change") != ChangeSpec(change) ||
                    !TryRevision(Value(row, "rev"), out var revision))
                    throw new IOException("无法确认本次提交涉及的文件版本，请重新检查。");
                revisions[depot] = revision;
            }).ConfigureAwait(false);
        return revisions;
    }

    internal static async Task<P4SyncPreview> PreviewLocalSyncAsync(P4WorkspaceRecord ws,
        IReadOnlyList<P4LocalFile> selection, int? revision, CancellationToken token, int? change = null, bool onlyChange = false,
        DateTime? at = null, bool beforeChange = false)
    {
        if ((onlyChange && change == null) || (beforeChange && !onlyChange))
            throw new ArgumentException("请指定要取回的提交及文件范围。");
        var latest = revision == null && change == null && at == null;
        if (at != null && (revision != null || change != null || onlyChange || selection.Count != 1))
            throw new ArgumentException("按时间获取时请选择单个文件或文件夹。");
        if (revision != null && (revision <= 0 || selection.Count != 1 || selection[0].IsFolder ||
            selection[0].Depot.Length == 0 || change != null))
            throw new ArgumentException("获取指定版本时只能选择一个已入库文件。");
        if (revision != null && revision > selection[0].Head)
            throw new ArgumentException($"版本号不能超过最新版本 #{selection[0].Head}。");
        if (latest && selection.Any(f => !f.CanSync && !(f.Open && IsDepotPath(f.Depot))))
            throw new InvalidOperationException("请选择已入库文件或工作区文件夹。");
        var paths = LocalScope(ws, selection);
        var suffix = revision is int rev ? FormattableString.Invariant($"#{rev}") : "";
        if (change is int cl)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cl);
            var exact = FormattableString.Invariant($"@{cl},@{cl}");
            var matches = await WorkspaceCommandAsync(ws, ["changes", "-s", "submitted", "-m", "1"],
                [exact], token, allowEmpty: true).ConfigureAwait(false);
            if (!matches.Any(r => Value(r, "change") == ChangeSpec(cl)))
                throw new IOException($"找不到已提交的 CL {cl}，请核对编号。");
            suffix = onlyChange ? exact : FormattableString.Invariant($"@{cl}");
        }
        if (at is { } moment)
        {
            suffix = FormattableString.Invariant($"@{moment:yyyy/MM/dd:HH:mm:ss}");
            // A typo before the first submission must not turn into a plan
            // to remove every file under the chosen directory.
            var history = await WorkspaceCommandAsync(ws, ["changes", "-s", "submitted", "-m", "1"],
                [paths[0] + suffix], token, allowEmpty: true).ConfigureAwait(false);
            if (!history.Any(r => r.ContainsKey("change")))
                throw new IOException("该时间之前没有可用的提交，请核对服务器时间和所选范围。");
        }
        var specs = paths.Select(p => p + suffix).ToArray();
        Dictionary<string, int>? changeTargets = null;
        if (onlyChange && change is { } selectedChange)
        {
            changeTargets = await ChangeRevisionsAsync(ws, specs, selectedChange, token).ConfigureAwait(false);
            if (changeTargets.Count == 0) throw new IOException($"CL {change} 在所选范围内没有涉及的文件。");
            if (beforeChange)
            {
                // The preceding file revision may belong to a completely different CL.
                changeTargets = changeTargets.ToDictionary(p => p.Key, p => p.Value - 1, StringComparer.Ordinal);
                specs = changeTargets.Select(p => p.Value == 0 ? p.Key + "#none" :
                    FormattableString.Invariant($"{p.Key}#{p.Value}")).ToArray();
            }
        }
        var opened = (await ScopeFilesAsync(ws, paths, true, token).ConfigureAwait(false)).ToDictionary(f => f.Path, LocalPaths);
        if (selection.Any(f => !f.IsFolder && f.Open != opened.ContainsKey(f.Path)))
            throw new IOException("签出状态已变化，请刷新。");
        var files = new Dictionary<string, P4SyncFile>(LocalPaths);
        var protectedFiles = new Dictionary<string, P4SyncEntry>(LocalPaths);
        var openedPaths = opened.Values.ToDictionary(f => f.Depot, f => f.Path, StringComparer.Ordinal);
        var explicitFiles = selection.Where(f => !f.IsFolder).ToDictionary(f => f.Path, LocalPaths);
        var folders = selection.Where(f => f.IsFolder).Select(f => Path.EndsInDirectorySeparator(f.Path)
            ? f.Path : f.Path + Path.DirectorySeparatorChar).ToArray();
        P4LocalFile? MatchScope(string path, string depot)
        {
            if (explicitFiles.TryGetValue(path, out var exact))
            {
                if (exact.Depot != depot) throw new IOException("文件映射已变更，请刷新。");
                return exact;
            }
            if (!folders.Any(dir => path.StartsWith(dir,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                throw new IOException("同步预览包含选择范围以外的文件。");
            return null;
        }
        await WorkspaceCommandAsync(ws, ["sync", "-s", "-n"], specs, token, allowEmpty: true,
            timeout: TimeSpan.FromMinutes(3), onRecord: Collect).ConfigureAwait(false);
        void Collect(IReadOnlyDictionary<string, string> row)
        {
            token.ThrowIfCancellationRequested();
            if (ParseSyncRecord(ws, row, openedPaths) is not { } entry) return;
            var path = entry.Path;
            if (entry.Outcome != P4SyncOutcome.Updated)
            {
                if (entry.Action is "modified" or "exists")
                {
                    files.Remove(path);
                    protectedFiles[path] = entry;
                }
                return;
            }
            var action = entry.Action;
            var depot = Value(row, "depotFile");
            if (opened.ContainsKey(path) || protectedFiles.ContainsKey(path)) return;
            var exact = MatchScope(path, depot);
            if (!TryRevision(Value(row, "rev"), out var rev) || revision.HasValue && (revision != rev || action == "deleted"))
                throw new IOException("P4 返回了意外的目标版本，请刷新后重试。");
            if (changeTargets != null && (!changeTargets.TryGetValue(depot, out var expected) ||
                action != "deleted" && expected != rev))
                throw new IOException("目标文件或版本与所选提交的范围不一致，已停止操作。");
            if (action == "added" && Path.Exists(path))
            {
                protectedFiles[path] = new(path, P4SyncOutcome.Protected, "exists");
                return;
            }
            long.TryParse(Value(row, "fileSize"), NumberStyles.None, CultureInfo.InvariantCulture, out var size);
            files[path] = new(path, rev, action, size, Have: exact?.Have ?? 0, Depot: depot);
        }
        // A missing disk file with a current have record is invisible to sync -n.
        // clean -d, strictly on that one path, recovers it without deleting local additions.
        if (change != null || at != null)
        {
            var missing = explicitFiles.Values.Where(f => f.Missing)
                .ToDictionary(f => f.Path, f => new P4SyncFile(f.Path, f.Have, "restore", 0, Depot: f.Depot), LocalPaths);
            if (folders.Length > 0 && changeTargets != null)
            {
                // For an exact CL, check only its members that sync -n did not
                // cover. Never walk a whole project to find a missing sibling.
                var planned = files.Values.Select(f => f.Depot).ToHashSet(StringComparer.Ordinal);
                var remaining = changeTargets.Where(p => p.Value > 0 && !planned.Contains(p.Key) &&
                    !openedPaths.ContainsKey(p.Key)).Select(p => p.Key);
                foreach (var batch in remaining.Chunk(4096))
                {
                    token.ThrowIfCancellationRequested();
                    var states = await FileStatusAsync(ws, batch, token).ConfigureAwait(false);
                    foreach (var state in states)
                    {
                        if (!state.Missing || changeTargets.GetValueOrDefault(state.Depot) != state.Have) continue;
                        _ = MatchScope(state.Path, state.Depot);
                        missing[state.Path] = new(state.Path, state.Have, "restore", 0, Depot: state.Depot);
                    }
                }
            }
            else if (folders.Length > 0)
            {
                var missingPlan = await PreviewMissingAsync(ws, selection.Where(f => f.IsFolder).ToArray(), token)
                    .ConfigureAwait(false);
                foreach (var file in missingPlan.Files)
                {
                    if (explicitFiles.TryGetValue(file.Path, out var exact) && exact.Depot != file.Depot)
                        throw new IOException("文件映射已变更，请刷新。");
                    missing[file.Path] = file;
                }
            }
            var candidates = missing.Values.Where(f => !files.ContainsKey(f.Path) && !protectedFiles.ContainsKey(f.Path) &&
                !opened.ContainsKey(f.Path) && (changeTargets == null || changeTargets.GetValueOrDefault(f.Depot) == f.Revision)).ToArray();
            // Ask only about missing files, using exactly the original selector.
            // For a before-CL plan, verify that the previous revision still exists (not a delete/purge).
            var targets = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var batch in candidates.Chunk(4096))
            {
                if (batch.Any(f => !IsDepotPath(f.Depot))) throw new IOException("无法确认缺失文件的仓库路径。");
                var targetSpecs = batch.Select(f => f.Depot + (!beforeChange ? suffix :
                    FormattableString.Invariant($"#{f.Revision}"))).ToArray();
                await WorkspaceCommandAsync(ws, ["files", "-e"], targetSpecs, token, allowEmpty: true,
                    timeout: TimeSpan.FromMinutes(3), onRecord: row =>
                    {
                        if (!IsDepotPath(Value(row, "depotFile")) || !TryRevision(Value(row, "rev"), out var target))
                            throw new IOException("无法确认缺失文件的目标版本，请重新预览。");
                        targets[Value(row, "depotFile")] = target;
                    }).ConfigureAwait(false);
            }
            foreach (var file in candidates)
                if (CanRestoreSyncTarget(file, targets)) files.Add(file.Path, file);
        }
        else
            foreach (var file in explicitFiles.Values)
                if (file.Missing && file.Have == (revision ?? file.Head) && !files.ContainsKey(file.Path) &&
                    !protectedFiles.ContainsKey(file.Path))
                    files[file.Path] = new(file.Path, file.Have, "restore", 0, Depot: file.Depot);
        // For files open for edit, sync -n emits only informational messages.
        // Pin to the head we saw and let P4 schedule a content resolve on sync.
        foreach (var file in opened.Values)
        {
            token.ThrowIfCancellationRequested();
            if (changeTargets != null && !changeTargets.ContainsKey(file.Depot)) continue;
            _ = MatchScope(file.Path, file.Depot);
            if (protectedFiles.ContainsKey(file.Path)) continue;
            if (latest && file.CanMergeLatest)
                files[file.Path] = new(file.Path, file.Head, "resolve", 0, file, file.Have, file.Depot);
            else protectedFiles[file.Path] = new(file.Path, P4SyncOutcome.Protected, "opened");
        }
        // Historical selections and individual files can include a read-only
        // local edit. A folder-wide Get Latest keeps its streaming safe-sync path.
        if (!latest || explicitFiles.Count != 0)
        {
            var targets = latest && folders.Length != 0
                ? files.Values.Where(f => explicitFiles.ContainsKey(f.Path)) : files.Values;
            await ProtectRevisionTargetsAsync(ws, targets, files, protectedFiles, token).ConfigureAwait(false);
        }
        return new(ws, paths, files.Values.ToArray(), protectedFiles.Values.ToArray());
    }

    internal static bool CanRestoreSyncTarget(P4SyncFile missing, IReadOnlyDictionary<string, int> targets) =>
        missing.Revision > 0 && targets.TryGetValue(missing.Depot, out var target) && target == missing.Revision;

    internal static async Task<P4SyncPreview> PreviewMissingAsync(P4WorkspaceRecord ws, P4LocalFile[] selection,
        CancellationToken token)
    {
        if (selection.Length == 0 || selection.Any(f => !f.IsFolder && !f.Missing))
            throw new ArgumentException("请选择要检查的目录或缺失文件。");
        // -d only finds missing files. Never include -a or -e here: clean
        // could otherwise remove local additions or replace local edits.
        var rows = await WorkspaceCommandAsync(ws, ["clean", "-n", "-d"], LocalScope(ws, selection), token,
            allowEmpty: true, timeout: TimeSpan.FromMinutes(10)).ConfigureAwait(false);
        var folders = selection.Where(f => f.IsFolder).Select(f => Path.TrimEndingDirectorySeparator(f.Path))
            .ToHashSet(LocalPaths);
        var explicitFiles = selection.Where(f => !f.IsFolder).Select(f => f.Path).ToHashSet(LocalPaths);
        bool InScope(string path)
        {
            if (explicitFiles.Contains(path)) return true;
            for (var parent = Path.GetDirectoryName(path); parent != null; parent = Path.GetDirectoryName(parent))
                if (folders.Contains(parent)) return true;
            return false;
        }
        var files = new Dictionary<string, P4SyncFile>(LocalPaths);
        foreach (var row in rows.Where(r => r.ContainsKey("action")))
        {
            token.ThrowIfCancellationRequested();
            var path = WorkspacePath(ws, Value(row, "clientFile"));
            var depot = Value(row, "depotFile");
            if (Value(row, "action") != "refreshed" || !InScope(path) || !TryRevision(Value(row, "rev"), out var rev) || !IsDepotPath(depot))
                throw new IOException("缺失文件范围已变化，请重新检查。");
            files[path] = new(path, rev, "restore", 0, Depot: depot);
        }
        return new(ws, files.Keys.Select(p => WritableSpec(ws, p)).ToArray(), files.Values.OrderBy(f => f.Path, LocalPaths).ToArray(), []);
    }

    private static readonly (string Marker, string Reason)[] SyncProtectionMessages =
    [
        (" - can't update modified file ", "modified"), (" - can't delete modified file ", "modified"),
        (" - can't clobber writable file ", "modified"), (" - can't overwrite existing file ", "exists"),
    ];

    private static bool SyncUpToDate(string note) =>
        note.TrimEnd().EndsWith(" - file(s) up-to-date.", StringComparison.OrdinalIgnoreCase);

    internal static P4SyncEntry? ParseSyncRecord(P4WorkspaceRecord ws, IReadOnlyDictionary<string, string> row,
        IReadOnlyDictionary<string, string> pathsByDepot)
    {
        var action = Value(row, "action");
        if (action is "added" or "updated" or "deleted" or "refreshed")
            return new(WorkspacePath(ws, Value(row, "clientFile")), P4SyncOutcome.Updated, action);

        var note = Value(row, "data").TrimEnd('\r', '\n');
        if (action.Length == 0 && (note.Length == 0 || SyncUpToDate(note))) return null;
        foreach (var (marker, reason) in SyncProtectionMessages)
        {
            var index = note.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (index >= 0)
                return new(WorkspacePath(ws, note[(index + marker.Length)..]), P4SyncOutcome.Protected, reason);
        }
        var resolve = note.IndexOf(" - must resolve #", StringComparison.OrdinalIgnoreCase);
        var opened = note.IndexOf(" - is opened", StringComparison.OrdinalIgnoreCase);
        if (resolve >= 0 || opened >= 0)
        {
            var depot = note[..(resolve >= 0 ? resolve : opened)].Split('#', 2)[0];
            if (pathsByDepot.TryGetValue(depot, out var path))
                return new(path, resolve >= 0 ? P4SyncOutcome.Resolve : P4SyncOutcome.Protected, "opened");
        }
        throw new IOException(note.Length > 0 ? note : $"P4 返回了无法识别的同步操作：{action}");
    }

    // A single file can emit both "is opened" and "must resolve"; never let
    // the opened notice hide a resolve or count the same file twice.
    internal static void RecordSyncOutcome(IDictionary<string, P4SyncEntry> results, P4SyncEntry entry)
    {
        if (!results.TryGetValue(entry.Path, out var current) || current.Outcome != P4SyncOutcome.Resolve)
            results[entry.Path] = entry;
    }

    internal static void VerifySyncMappings(P4WorkspaceRecord ws, IReadOnlyCollection<P4SyncFile> expected,
        IEnumerable<IReadOnlyDictionary<string, string>> rows, bool byDepot)
    {
        var wanted = expected.ToDictionary(f => byDepot ? f.Depot : f.Path, byDepot ? StringComparer.Ordinal : LocalPaths);
        foreach (var row in rows)
        {
            if (row.ContainsKey("unmap") || row.ContainsKey("severity")) continue;
            var depot = Value(row, "depotFile");
            var local = Value(row, "path");
            if (!IsDepotPath(depot) || !Path.IsPathFullyQualified(local) ||
                !wanted.Remove(byDepot ? depot : local, out var file) || depot != file.Depot || !LocalPaths.Equals(local, file.Path))
                throw new IOException("预览后的文件映射已变化或不唯一，请重新预览。");
        }
        if (wanted.Count != 0)
            throw new IOException($"当前工作区 {ws.Name} 的文件映射已变化，请重新预览：{wanted.Values.First().Path}");
    }

    private static async Task CheckSyncMappingsAsync(P4WorkspaceRecord ws, IReadOnlyList<P4SyncFile> files, CancellationToken token)
    {
        // Looking up only one direction misses overlays and paths that moved.
        var parents = new HashSet<string>(LocalPaths);
        var localSpecs = files.Select(f => WritableSpec(ws, f.Path, parents: parents)).ToArray();
        var depotSpecs = files.Select(f => f.Depot).ToArray();
        var forward = await WorkspaceCommandAsync(ws, ["where"], localSpecs, token, allowEmpty: true).ConfigureAwait(false);
        VerifySyncMappings(ws, files, forward, byDepot: false);
        var reverse = await WorkspaceCommandAsync(ws, ["where"], depotSpecs, token, allowEmpty: true).ConfigureAwait(false);
        VerifySyncMappings(ws, files, reverse, byDepot: true);
    }

    internal static async Task RunSyncBatchesAsync(IEnumerable<P4SyncFile[]> batches,
        Func<P4SyncFile[], Task> verify, Func<P4SyncFile[], Task> execute, CancellationToken token)
    {
        var completed = 0;
        foreach (var batch in batches)
        {
            token.ThrowIfCancellationRequested();
            var writing = false;
            try
            {
                await verify(batch).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                writing = true;
                await execute(batch).ConfigureAwait(false);
                completed++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                var state = writing ? "未完成核对，可能已处理部分文件" : "执行前复验失败，未写入";
                throw new IOException($"已完成 {completed} 批；第 {completed + 1} 批{state}，已停止后续批次。{error.GetBaseException().Message}");
            }
        }
    }

    internal static async Task<IReadOnlyList<P4SyncEntry>> SyncLocalAsync(P4WorkspaceRecord ws, P4SyncPreview preview, CancellationToken token,
        Action<int, string>? progress = null, P4SyncJournal? journal = null)
    {
        if (ws != preview.Workspace) throw new InvalidOperationException("工作区已切换，请重新预览。");
        if (preview.Files.Count == 0) return preview.Protected;
        var results = preview.Protected.ToDictionary(f => f.Path, LocalPaths);
        if (preview.Files.Any(f => !IsDepotPath(f.Depot))) throw new IOException("预览中缺少有效的仓库路径，请重新预览。");
        var sync = new List<P4SyncFile>();
        var restore = new List<P4SyncFile>();
        var merges = new List<P4SyncFile>();
        foreach (var file in preview.Files)
        {
            token.ThrowIfCancellationRequested();
            if (results.ContainsKey(file.Path)) throw new IOException("同步范围与受保护文件重叠，请重新预览。");
            if (file.Revision <= 0) throw new ArgumentException("必须指定有效版本。");
            if ((file.Action is "added" or "restore") && Path.Exists(file.Path))
            {
                results[file.Path] = new(file.Path, P4SyncOutcome.Protected, "exists");
                journal?.ConfirmProtection(results[file.Path]);
                continue;
            }
            if (file.Opened != null) merges.Add(file);
            else if (file.Action == "restore") restore.Add(file);
            else sync.Add(file);
        }
        // Execute only the concrete versions that the user saw in the preview.
        // No recursive spec or #head reaches the mutating command.
        var current = (await ScopeFilesAsync(ws, preview.Scope, true, token).ConfigureAwait(false))
            .ToDictionary(f => f.Path, LocalPaths);
        if (preview.Files.Any(f => current.GetValueOrDefault(f.Path) != f.Opened))
            throw new IOException("预览后签出状态有变化，请重新拉新。");
        var processed = 0;
        // p4 -x sends up to 128 specs per request by default. Never let it
        // start another write request without a fresh mapping check.
        const int batchSize = 128;
        var batches = sync.Chunk(batchSize).Concat(restore.Chunk(batchSize)).Concat(merges.Chunk(batchSize));
        await RunSyncBatchesAsync(batches, VerifyAsync, ExecuteAsync, token).ConfigureAwait(false);
        return results.Values.ToArray();

        async Task VerifyAsync(P4SyncFile[] batch)
        {
            if (batch[0].Action == "restore")
            {
                var expected = batch.ToDictionary(f => f.Depot, StringComparer.Ordinal);
                var missing = await FileStatusAsync(ws, expected.Keys.ToArray(), token).ConfigureAwait(false);
                if (missing.Length != batch.Length || missing.Any(f => !f.Missing || !expected.TryGetValue(f.Depot, out var file) ||
                    !LocalPaths.Equals(f.Path, file.Path) || f.Have != file.Revision))
                    throw new IOException("缺失文件的本地状态已变化，请重新预览。");
            }
            await CheckSyncMappingsAsync(ws, batch, token).ConfigureAwait(false);
            if (batch.Any(f => f.Action == "added" && Path.Exists(f.Path)))
                throw new IOException("本地出现同名文件，已停止本批更新，请重新预览。");
            var revisions = batch.Where(f => f.ExistedAtPreview.HasValue).ToArray();
            if (revisions.Length > 0)
                await RecheckRevisionTargetsAsync(ws, revisions, token).ConfigureAwait(false);
        }

        async Task ExecuteAsync(P4SyncFile[] batch)
        {
            journal?.StartBatch(batch);
            var expected = batch.ToDictionary(f => f.Path, LocalPaths);
            var pathsByDepot = batch.ToDictionary(f => f.Depot, f => f.Path, StringComparer.Ordinal);
            var merging = batch[0].Opened != null;
            if (batch[0].Action == "restore")
                await WorkspaceCommandAsync(ws, ["clean", "-d"], pathsByDepot.Keys.ToArray(), token,
                    timeout: TimeSpan.FromMinutes(10), onRecord: Collect).ConfigureAwait(false);
            else
            {
                // Pin the depot identity and version. A deletion row carries
                // the old have revision, so explicitly request #none instead.
                var specs = batch.Select(f => f.Action == "deleted" ? f.Depot + "#none" :
                    FormattableString.Invariant($"{f.Depot}#{f.Revision}")).ToArray();
                var diagnostics = await WorkspaceCommandAsync(ws, ["sync", "-s"], specs, token, allowEmpty: true,
                    timeout: merging ? TimeSpan.FromMinutes(10) : TimeSpan.FromHours(2), onRecord: Collect).ConfigureAwait(false);
                // Generic 17 also includes missing revisions, not a successful no-op.
                var warning = diagnostics.FirstOrDefault(r => Value(r, "severity") == "2" && !SyncUpToDate(Value(r, "data")));
                if (warning != null) throw new IOException(Value(warning, "data").Trim());
            }

            if (merging)
            {
                var actual = await FileStatusAsync(ws, pathsByDepot.Keys.ToArray(), token).ConfigureAwait(false);
                if (actual.Length != batch.Length || actual.Any(f => !f.Open || !expected.TryGetValue(f.Path, out var prior) ||
                    prior.Depot != f.Depot || results.GetValueOrDefault(f.Path)?.Outcome != P4SyncOutcome.Protected && f.Have != prior.Revision))
                    throw new IOException("部分签出文件未更新到目标版本，请刷新检查。");
            }
            foreach (var file in batch)
                if (results.GetValueOrDefault(file.Path) is { Outcome: P4SyncOutcome.Updated } result &&
                    File.Exists(file.Path) == (result.Action == "deleted"))
                    throw new IOException($"同步后本地状态与输出不符，请刷新：{file.Path}");
            if (journal != null)
            {
                if (batch.Any(f => !results.ContainsKey(f.Path)))
                    throw new IOException("P4 未确认本批全部文件的同步结果，请刷新核对。");
                journal.CompleteBatch(batch.Select(f => results[f.Path]));
            }

            void Collect(IReadOnlyDictionary<string, string> row)
            {
                token.ThrowIfCancellationRequested();
                // Safe-sync refusals are informational, even with exit code 0.
                if (ParseSyncRecord(ws, row, pathsByDepot) is not { } entry) return;
                if (!expected.TryGetValue(entry.Path, out var file) || entry.Outcome == P4SyncOutcome.Updated &&
                    (Value(row, "depotFile") != file.Depot || !TryRevision(Value(row, "rev"), out var rev) || rev != file.Revision))
                    throw new IOException("同步结果包含本批预览之外的文件或版本，请刷新检查。");
                journal?.Observe(entry);
                if (!results.ContainsKey(entry.Path)) progress?.Invoke(++processed, entry.Path);
                RecordSyncOutcome(results, entry);
            }
        }
    }

    internal static async Task OpenLocalFilesAsync(P4WorkspaceRecord ws, IReadOnlyList<P4LocalFile> selection,
        int change, bool add, CancellationToken token, bool allowOlder = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(change);
        if (selection.Count == 0 || selection.Any(f => add ? !f.CanAdd : !f.CanEdit || f.Have != f.Head && !allowOlder))
            throw new InvalidOperationException(add ? "请选择本地未入库文件。" : "请先拉新，确认文件可签出且未被独占。");
        var paths = selection.Select(f => WritableSpec(ws, f.Path)).ToArray();
        var fresh = (await FileStatusAsync(ws, paths, token).ConfigureAwait(false)).ToDictionary(f => f.Path, LocalPaths);
        foreach (var file in selection)
        {
            if (!File.Exists(file.Path) || (fresh.TryGetValue(file.Path, out var now)
                ? (add ? !now.CanAdd : !now.CanEdit || now.Depot != file.Depot || now.Have != file.Have ||
                    now.Head != file.Head || now.FileType != file.FileType ||
                    now.Others != file.Others || now.SubmitLock != file.SubmitLock) : !add))
                throw new IOException($"文件状态已变化，请刷新：{file.Path}");
        }
        var cl = ChangeSpec(change);
        var rows = await WorkspaceCommandAsync(ws, add ? ["add", "-f", "-c", cl] : ["edit", "-c", cl],
            add ? selection.Select(f => LocalSpec(ws, f.Path, literal: true)).ToArray() : paths, token).ConfigureAwait(false);
        if (rows.Count(r => Value(r, "action") == (add ? "add" : "edit")) != paths.Length)
            throw new IOException(rows.Select(r => Value(r, "data").Trim()).FirstOrDefault(s => s.Length > 0)
                ?? "部分文件未能打开，请检查刷新后的状态。");
    }

    internal static async Task<int> RevertLocalFilesAsync(P4WorkspaceRecord ws, IReadOnlyList<P4LocalFile> selection,
        bool unchangedOnly, CancellationToken token, bool getLatest = false, P4RevertReopen reopen = default,
        HashSet<string>? revertedEdits = null)
    {
        if (selection.Count == 0 || selection.Any(f => !f.CanRevert))
            throw new ArgumentException("仅能还原选中的已打开文件。");
        if ((reopen || getLatest) && (unchangedOnly || selection.Any(f => f.Action != "edit")))
            throw new ArgumentException("拉新和重新签出仅适用于普通编辑。");
        CheckRevertReopenRisk(selection, reopen);
        ValidateMovePairs(selection);
        // Direct revert -a uses the fresh fstat selection without an intervening dialog.
        // Interactive review and submit still revalidate the reviewed snapshot.
        if (!unchangedOnly || revertedEdits == null)
            await CheckOpenedAsync(ws, selection, token, checkDisk: true).ConfigureAwait(false);
        var count = 0;
        var synced = 0;
        var reopened = 0;
        foreach (var group in selection.GroupBy(f => f.Change))
        {
            // Reverting move/add reverts both sides. Never send a standalone
            // move/delete, even across p4's automatic -x batch boundaries.
            var paths = group.Where(f => unchangedOnly ? f.Action == "edit" : f.Action != "move/delete")
                .Select(f => f.Depot).ToArray();
            if (paths.Length == 0) continue;
            var cl = ChangeSpec(group.Key);
            var stage = "还原";
            var exclusiveReleased = 0;
            try
            {
                var rows = await WorkspaceCommandAsync(ws, unchangedOnly ? ["revert", "-a", "-c", cl] : ["revert", "-c", cl],
                    paths, token, allowEmpty: unchangedOnly).ConfigureAwait(false);
                var done = rows.Where(r => !unchangedOnly || Value(r, "action") == "reverted")
                    .Select(r => Value(r, "depotFile")).Where(IsDepotPath).ToHashSet(StringComparer.Ordinal);
                revertedEdits?.UnionWith(done);
                count += done.Count;
                exclusiveReleased = group.Count(f => f.Exclusive && done.Contains(f.Depot));
                if (!unchangedOnly && group.Any(f => !done.Contains(f.Depot)))
                    throw new IOException("有文件未还原，请刷新核对签出状态。");
                if (!getLatest && !reopen) continue;

                var expected = group.ToDictionary(f => f.Depot, StringComparer.Ordinal);
                stage = getLatest ? "拉新" : "重新签出";
                var files = await ReadRevertedAsync().ConfigureAwait(false);
                if (getLatest)
                {
                    var plan = await PreviewLocalSyncAsync(ws, files, null, token).ConfigureAwait(false);
                    if (plan.Protected.Count > 0 || plan.Files.Any(f => f.Action == "deleted"))
                        throw new IOException("存在本地修改或服务器删除，请手动拉新。");
                    var result = await SyncLocalAsync(ws, plan, token).ConfigureAwait(false);
                    if (result.Any(f => f.Outcome != P4SyncOutcome.Updated))
                        throw new IOException("有文件受保护或待解决，请核对本地稿。");
                    files = await ReadRevertedAsync().ConfigureAwait(false);
                    if (files.Any(f => f.Deleted || f.Have != f.Head))
                        throw new IOException("部分文件未拉到最新版，请刷新。");
                    synced += files.Length;
                }
                if (reopen)
                {
                    stage = "重新签出";
                    if (files.Any(f => !reopen.Allows(f)))
                        throw new IOException("有文件现在需要独占签出，但没有确认过释放独占锁的风险，请手动核对签出状态。");
                    if (files.FirstOrDefault(f => f.Exclusive && f.Locked) is { } taken)
                        throw new IOException($"未能重新取得独占锁：{taken.Depot} 已被其他工作区签出" +
                            (taken.Others.Length == 0 ? "。" : $"（{taken.Others}）。"));
                    await OpenLocalFilesAsync(ws, files, group.Key, false, token, allowOlder: !getLatest).ConfigureAwait(false);
                    reopened += files.Length;
                }

                async Task<P4LocalFile[]> ReadRevertedAsync()
                {
                    var current = await FileStatusAsync(ws, paths, token).ConfigureAwait(false);
                    if (current.Length != expected.Count || current.Any(f => f.Open ||
                        !expected.TryGetValue(f.Depot, out var before) || !LocalPaths.Equals(f.Path, before.Path)))
                        throw new IOException("文件状态或映射有变化，请刷新。");
                    return current;
                }
            }
            catch (Exception error) when ((getLatest || reopen) &&
                error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or OperationCanceledException)
            {
                var completed = $"已确认还原 {count} 个" + (getLatest ? $"、拉新 {synced} 个" : "") +
                    (reopen ? $"、重新签出 {reopened} 个" : "");
                var reason = error is OperationCanceledException ? "操作已取消" : error.GetBaseException().Message;
                var lockState = exclusiveReleased > 0 && reopen.Requested ?
                    $"本批已释放 {exclusiveReleased} 个原独占锁，未能确认已全部重新取得。" : "";
                // The desktop displays GetBaseException().Message, so keep the phase in that message.
                throw new IOException($"{completed}。{cl} 的「{stage}」阶段未完成：{reason.TrimEnd('。')}。{lockState}部分文件可能已处理，请刷新核对。");
            }
        }
        return count;
    }

    internal static void CheckRevertReopenRisk(IReadOnlyList<P4LocalFile> selection, P4RevertReopen reopen)
    {
        if (selection.Any(f => !reopen.Allows(f)))
            throw new InvalidOperationException("未执行还原。独占文件（+l）还原会释放独占锁，重新签出时可能被别人抢走。请在确认窗勾选接受此风险。");
    }
}
