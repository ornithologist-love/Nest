using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Heron.Plugins.SessionArchive;

internal sealed record SourceState(string Id, string Status, int Count);
internal sealed record ArchiveProblem(string Provider, string SourceId, string Code);
internal sealed class ArchiveRun(string trigger)
{
    public string Trigger { get; } = trigger;
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FinishedAt { get; set; }
    public string Status { get; set; } = "running";
    public int Total { get; set; }
    public int Processed { get; set; }
    public int Saved { get; set; }
    public int Unchanged { get; set; }
    public int Empty { get; set; }
    public int Partial { get; set; }
    public int Failed => Errors.Count;
    public List<SourceState> Sources { get; } = [];
    public List<ArchiveProblem> Errors { get; } = [];
}

internal sealed partial class ArchiveCollector
{
    private readonly string _profile, _archive;
    private readonly string? _existingArchive;
    public string DirectoryPath => _archive;
    private readonly bool _isolated;
    private bool CaptureEdits => ArchiveLibrary.ReadEditCapture(Path.Combine(Ksf, "session-memory", "settings.json"));
    private string Ksf => Path.Combine(_profile, ".ksf");
    private string Home(string variable, string fallback) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(
        !_isolated && Environment.GetEnvironmentVariable(variable) is { Length: > 0 } path ? path : Path.Combine(_profile, fallback)));

    // --home is a closed profile. In particular it cannot inherit the interactive user's CODEX_HOME or AppData.
    public ArchiveCollector(string? profile = null, string? output = null)
    {
        _isolated = profile != null;
        _profile = profile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var existing = _isolated ? null : Environment.GetEnvironmentVariable("HERON_AI_SESSION_ARCHIVE_DIR");
        _archive = output ?? (string.IsNullOrWhiteSpace(existing) ? Path.Combine(Ksf, "session-archive") : existing);
        if (!Path.IsPathFullyQualified(_profile) || !Path.IsPathFullyQualified(_archive)) throw new ArgumentException();
    }

    // Export collects into a temporary overlay. Existing versions stay immutable and are streamed in place.
    private ArchiveCollector(ArchiveCollector source, string directory)
    {
        _profile = source._profile;
        _isolated = source._isolated;
        _archive = directory;
        _existingArchive = source._archive;
    }

    internal ArchiveRun CollectForExport(string directory, CancellationToken token)
    {
        var index = Path.Combine(_archive, "index.json");
        if (File.Exists(index)) File.Copy(index, Path.Combine(directory, "index.json"));
        return new ArchiveCollector(this, directory).Run("manual", token);
    }

    internal FileStream LockArchive()
    {
        EnsureDirectory(_archive);
        return new FileStream(Path.Combine(_archive, "collect.lock"), FileMode.OpenOrCreate,
            FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    // Older automation logs often have a run directory but no task ID. Match path components only.
    internal static bool InRunFolder(string cwd)
    {
        var path = "/" + cwd.Replace('\\', '/').Trim('/').ToLowerInvariant() + "/";
        return path.Contains("/.ksf/automation/") || path.Contains("/ksfdata/automation/") ||
            path.Contains("/devkitclientdata/aichat/workspaces/") || path.Contains("/devkitclientdata/daily-perf/schedules/") ||
            path.Contains("/ksf/workspaces/") || path.Contains("/dsh-automation-validation/") ||
            path.Contains("/script-runs/") || path.Contains("/graph-runs/") || path.Contains("/triage-runs/") ||
            path.Contains("/automation/runs/") || path.Contains("/automation/schedules/") ||
            (path.Contains("/pregel/") && (path.Contains("/runs/") || path.Contains("/schedules/")));
    }

    internal static readonly JsonSerializerOptions Format = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private static string Digest(object value) => ArchiveLibrary.Hash(JsonSerializer.Serialize(value, Format));
    private static string Stamp(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
    private static string Safe(string text) => ArchiveLibrary.Clean(text);
    private static string OneLine(string value, int limit = 240)
    {
        var s = Safe(value).ReplaceLineEndings(" ").Trim();
        return s.Length <= limit ? s : s[..(char.IsHighSurrogate(s[limit - 1]) ? limit - 1 : limit)];
    }

    private sealed record Project(string Id, string? NativeId, string Name, string PrimaryRoot, string[] Roots, string Origin);
    private sealed record PatchHunk(string Path, int OldStart, int NewStart, string[] Lines);
    private sealed record Tool(string Name, string? Detail = null, string? Status = null, PatchHunk[]? AppliedPatch = null);
    private sealed record Line(string Id, string At, string Role, string Phase, string Text, string Hash,
        Tool[]? ToolCalls, bool? MemoryEligible, string? GitBranch);
    private sealed class Source(string provider, string home, string id, string file, string source)
    {
        public string Provider => provider;
        public string Home => home;
        public string Id => id;
        public string File => file;
        public string Kind => source;
        public string? MigratedId { get; set; }
        public string? MigratedFile { get; set; }
        public string Key { get; set; } = ArchiveLibrary.Hash("[" + string.Join(",", new[] { provider, home, id }.Select(ArchiveLibrary.Quote)) + "]");
        public string Title { get; set; } = "";
        public string Cwd { get; set; } = "";
        public DateTimeOffset Created { get; set; }
        public DateTimeOffset Updated { get; set; }
        public bool Archived { get; set; }
        public bool Automation { get; set; }
        public string? WorkspaceId { get; set; }
        public string? WorkspaceName { get; set; }
        public string[] Roots { get; set; } = [];
        public string? Primary { get; set; }
        public bool Partial { get; set; }
        public List<Line> Messages { get; } = [];
        public void Add(string uid, DateTimeOffset time, string role, string text, string phase = "",
            Tool[]? calls = null, bool? eligible = null, string? gitBranch = null)
        {
            text = Safe(text);
            if (text.Length == 0 && calls is not { Length: > 0 }) return;
            var hash = calls == null ? Digest(new[] { role, text }) : Digest(new object[] { role, text, calls });
            Messages.Add(new(uid, Stamp(time), role, phase, text, hash, calls is { Length: > 0 } ? calls : null, eligible, gitBranch));
        }
        public Project Workspace()
        {
            static string Normalize(string s)
            {
                var key = s.Replace(@"\\?\", "").Replace('\\', '/').TrimEnd('/');
                return key.StartsWith("//") || key is [_, ':', ..] ? key.ToLowerInvariant() : key;
            }
            string primary = Safe(Primary ?? Cwd), native = Safe(WorkspaceId ?? "");
            var roots = Roots.Prepend(primary).Select(Safe).Where(s => s.Length > 0).DistinctBy(Normalize).ToArray();
            var name = Safe(WorkspaceName ?? "");
            if (name.Length == 0) name = primary.TrimEnd('/','\\').Replace('\\','/').Split('/').Last();
            var hasId = native.Length != 0;
            return new(hasId ? Provider + ":" + Digest(new[] { Home, native }) : "legacy:" + Digest(Normalize(primary)),
                hasId ? native : null, name.Length > 0 ? name : "未指定工作区", primary, roots, hasId ? "native" : "legacy-cwd");
        }
    }

    private static void EnsureDirectory(string path)
    {
        if (Directory.CreateDirectory(path).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Link in archive path.");
    }
    private static void Write(string file, object value, bool replace = true)
    {
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (value is string text) stream.Write(Encoding.UTF8.GetBytes(text));
                else JsonSerializer.Serialize(stream, value, Format);
                stream.WriteByte(10);
                stream.Flush(true);
            }
            File.Move(temp, file, replace);
        }
        finally { File.Delete(temp); }
    }

    private static bool Recoverable(Exception e) => e is IOException or InvalidDataException or UnauthorizedAccessException
        or JsonException or FormatException or ArgumentException or InvalidOperationException or OverflowException
        or RegexMatchTimeoutException or Microsoft.Data.Sqlite.SqliteException or ZstdSharp.ZstdException;
    private static string Reason(Exception e) => e switch
    {
        InvalidDataException => "invalid_data", FileNotFoundException or DirectoryNotFoundException => "file_missing",
        UnauthorizedAccessException => "access_denied", JsonException => "invalid_json",
        Microsoft.Data.Sqlite.SqliteException => "sqlite", _ => e.GetType().Name
    };

    public ArchiveRun Run(string trigger, CancellationToken token, IProgress<int>? progress = null)
    {
        var run = new ArchiveRun(trigger);
        var latest = Path.Combine(_archive, "latest.json");
        var index = Path.Combine(_archive, "index.json");
        // Keep manual and scheduled collection mutually exclusive, including across processes.
        using var writer = LockArchive();
        try
        {
            Write(latest, run);
            var manifest = File.Exists(index) ? ArchiveLibrary.Json(index) :
                new JsonObject { ["schema"] = "session-archive/index-v1", ["sessions"] = new JsonObject() };
            if (manifest["schema"]?.ToString() != "session-archive/index-v1" || manifest["sessions"] is not JsonObject sessions)
                throw new InvalidDataException("Unknown archive schema.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var migratedKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in sessions)
            {
                if (!ArchiveLibrary.Digest(key) || value is not JsonObject entry || Txt(entry, "provider") != "heron-ai") continue;
                if (Txt(entry, "migrated_id") is { Length: > 0 } mapped) migratedKeys[mapped] = key;
                else if (Txt(entry, "source_id") is { Length: > 0 } id) migratedKeys.TryAdd(id, key);
            }

            void Collect(string provider, bool installed, Action<Action<Source>, Action<string, Exception>> discover)
            {
                token.ThrowIfCancellationRequested();
                int count = 0, failures = run.Failed;
                void Error(string id, Exception e) =>
                    run.Errors.Add(new(provider, id.Length == 0 ? "" : ArchiveLibrary.Hash(id)[..12], Reason(e)));
                void Visit(Source row)
                {
                    token.ThrowIfCancellationRequested();
                    if ((row.Kind == "maf" || row.MigratedId != null) &&
                        migratedKeys.TryGetValue(row.MigratedId ?? row.Id, out var known)) row.Key = known;
                    if (!seen.Add(row.Key)) return;
                    count++;
                    run.Total++;
                    try { Capture(row, sessions, run, token); }
                    catch (Exception e) when (Recoverable(e)) { Error(row.Id, e); }
                    run.Processed++;
                    if (run.Processed == 1 || run.Processed % 25 == 0) progress?.Report(run.Processed);
                    if (run.Processed % 100 == 0) Write(latest, run);
                }
                if (installed)
                {
                    try { discover(Visit, Error); }
                    catch (Exception e) when (Recoverable(e)) { Error("", e); }
                }
                run.Sources.Add(new(provider, !installed ? "missing" : run.Failed > failures ? "error" : "ready", count));
                token.ThrowIfCancellationRequested();
                if (count > 0) Write(index, manifest);
            }

            var codex = Home("CODEX_HOME", ".codex");
            var claude = Home("CLAUDE_CONFIG_DIR", ".claude");
            var agy = Path.Combine(_profile, ".gemini", "antigravity");
            Collect("heron-ai", Directory.Exists(Path.Combine(Ksf, "maf", "web", "chats")) ||
                Directory.Exists(Path.Combine(Ksf, "dsh", "sessions")), (add, error) => Heron(add, error, token));
            Collect("codex", File.Exists(Path.Combine(codex, "state_5.sqlite")), (add, error) => Codex(codex, add, error));
            Collect("claude-code", Directory.Exists(Path.Combine(claude, "projects")) ||
                Directory.Exists(Path.Combine(claude, "projects-archive")), (add, error) => Claude(claude, add, error));
            Collect("antigravity", File.Exists(Path.Combine(agy, "conversation_summaries.db")), (add, error) => Antigravity(agy, add, error));
            if (!File.Exists(index)) Write(index, manifest);
            run.Status = run.Failed > 0 || run.Partial > 0 ? "partial" : "completed";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { run.Status = "cancelled"; }
        catch (Exception e) when (Recoverable(e))
        {
            run.Status = "failed";
            run.Errors.Add(new("archive", "", Reason(e)));
        }
        run.FinishedAt = DateTimeOffset.UtcNow;
        Write(latest, run);
        return run;
    }

    private static (long Size, long Ticks) Signature(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new FileNotFoundException();
        return (file.Length, file.LastWriteTimeUtc.Ticks);
    }

    private void Capture(Source row, JsonObject sessions, ArchiveRun run, CancellationToken token)
    {
        var source = row.File;
        var originalChat = row.MigratedFile;
        var stat = Signature(source);
        (long Size, long Ticks)? linked = originalChat != null ? Signature(originalChat) : null;
        var chat = row.Kind == "maf" ? stat : linked;
        var captureEdits = CaptureEdits;
        var signature = Digest(new { version = 5, captureEdits, row.Automation, row.File, stat.Size, stat.Ticks, row.Kind, row.Title, row.Cwd,
            row.Created, row.Updated, row.Archived, row.WorkspaceId, row.WorkspaceName, row.Primary, row.Roots, row.MigratedId,
            linkedSize = linked?.Size, linkedTicks = linked?.Ticks });
        var old = sessions[row.Key] as JsonObject;
        var previous = old?["fingerprint"]?.ToString() ?? "";
        var folder = Path.Combine(_archive, row.Provider, row.Key);
        bool Present(string hash, string ext) => File.Exists(Path.Combine(folder, hash + ext)) ||
            (_existingArchive != null && File.Exists(Path.Combine(_existingArchive, row.Provider, row.Key, hash + ext)));
        var hasSnapshot = ArchiveLibrary.Digest(previous) && Present(previous, ".json");
        var complete = hasSnapshot && Present(previous, ".md");
        // A running MAF chat may have been cached as empty during normal collection.
        if (old?["signature"]?.ToString() == signature && (complete || previous.Length == 0 && _existingArchive == null))
        {
            if (complete) run.Unchanged++; else run.Empty++;
            return;
        }
        switch (row.Provider == "codex" ? "codex" : row.Kind)
        {
            case "maf": ReadMaf(row, token, captureEdits: captureEdits); break;
            case "heron-ai":
                var history = ReadHistory(row, token, captureEdits);
                if (history == null) { run.Empty++; return; }
                row = history;
                break;
            case "claude-code": ReadClaude(row, token); break;
            case "antigravity": ReadAntigravity(row, token); break;
            default: ReadCodex(row, token); break;
        }
        token.ThrowIfCancellationRequested();
        if (Signature(source) != stat || originalChat != null && Signature(originalChat) != linked)
            throw new IOException("Source changed during collection.");
        if (row.Partial)
        {
            run.Partial++;
            if (hasSnapshot) return;
        }
        if (row.Messages.Count == 0)
        {
            // A torn log or an empty migration placeholder must never hide the last good archive.
            if (!row.Partial && previous.Length == 0)
                sessions[row.Key] = new JsonObject { ["provider"] = row.Provider, ["source_id"] = row.Id,
                    ["signature"] = signature, ["fingerprint"] = "", ["archived_at"] = Stamp(run.StartedAt) };
            run.Empty++;
            return;
        }
        row.Automation |= InRunFolder(row.Cwd);
        var workspace = row.Workspace();
        var title = OneLine(string.IsNullOrWhiteSpace(row.Title) ? row.Id : row.Title);
        var updated = Stamp(row.Updated);
        var content = Digest(row.Messages.Select(m => new[] { m.Id, m.Hash, m.Phase }));
        var session = new { provider = row.Provider, source_home = row.Home, source_id = row.Id, title,
            cwd = Safe(row.Cwd), source = row.Kind, workspace, created_at = Stamp(row.Created), updated_at = updated,
            archived = row.Archived, automation = row.Automation, content_hash = content, partial_tail = row.Partial, messages = row.Messages };
        var fingerprint = Digest(session);
        // Keep immutable history and the previous pointer until both representations exist.
        EnsureDirectory(Path.Combine(_archive, row.Provider));
        EnsureDirectory(folder);
        var json = Path.Combine(folder, fingerprint + ".json");
        var md = Path.Combine(folder, fingerprint + ".md");
        var stamp = Stamp(run.StartedAt);
        if (!File.Exists(json))
            Write(json, new { schema = "codex2dsh/archive-v1", exported_at = stamp, source_home = row.Home,
                source_homes = new Dictionary<string, string> { [row.Provider] = row.Home }, sessions = new[] { session } }, false);
        else
        {
            var existing = ArchiveLibrary.Json(json);
            if (existing["sessions"]?[0]?["content_hash"]?.ToString() != content)
                throw new InvalidDataException("Damaged snapshot.");
            stamp = existing["exported_at"]?.ToString() ?? stamp;
        }
        if (!File.Exists(md)) Write(md, Markdown(row, title, workspace, stamp, content), false);
        if (previous == fingerprint && complete) run.Unchanged++; else run.Saved++;
        sessions[row.Key] = new JsonObject { ["provider"] = row.Provider, ["source_id"] = row.Id,
            ["signature"] = row.Partial ? null : signature, ["fingerprint"] = fingerprint, ["archived_at"] = stamp,
            ["title"] = title, ["cwd"] = Safe(row.Cwd), ["updated_at"] = updated, ["automation"] = row.Automation,
            ["source_ticks"] = chat?.Ticks, ["source_length"] = chat?.Size,
            ["migrated_id"] = row.MigratedId, ["workspace"] = JsonSerializer.SerializeToNode(workspace, Format) };
    }

    private static string Markdown(Source row, string title, Project workspace, string exportedAt, string content)
    {
        var text = new StringBuilder("# ").AppendLine(title).AppendLine()
            .AppendLine($"- 来源 {row.Provider} · {row.Id}").AppendLine($"- 工作区 {OneLine(workspace.Name)}")
            .AppendLine($"- 工作目录 {OneLine(row.Cwd)}").AppendLine($"- 创建于 {Stamp(row.Created)}")
            .AppendLine($"- 更新于 {Stamp(row.Updated)}").AppendLine($"- 导出于 {exportedAt}").AppendLine($"- 内容指纹 {content}");
        if (row.Partial) text.AppendLine("\n> 日志末尾写入中，仅展示完整记录。");
        var stamps = new Queue<string>();
        IEnumerable<Message> Readable()
        {
            foreach (var m in row.Messages)
            {
                if (m.Text.Length != 0)
                {
                    stamps.Enqueue(m.At);
                    yield return new(m.Role, m.Text);
                }
                foreach (var tool in m.ToolCalls ?? [])
                    yield return new("tool", "", new ToolFootprint(tool.Name, tool.Status ?? ""));
            }
        }
        foreach (var m in ToolTranscript.Compact(Readable()))
        {
            if (m.Role == "tool") text.AppendLine().Append("> ").AppendLine(m.Text);
            else text.Append("\n## ").Append(ArchiveLibrary.Label(m.Role)).Append(" · ")
                .AppendLine(stamps.Dequeue()).AppendLine().AppendLine(m.Text);
        }
        return text.ToString();
    }
}
