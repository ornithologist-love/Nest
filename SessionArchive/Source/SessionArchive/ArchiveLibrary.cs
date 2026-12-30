using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Heron.Plugins.SessionArchive;

internal enum Section { Sessions, Cards }
internal sealed record Entry(string Key, string Title, string Source, string Workspace, DateTimeOffset Time,
    string? File = null, string Body = "", string? Evidence = null,
    bool Automation = false, long SourceTicks = 0, long SourceLength = 0, CardInfo? Memory = null, string? SourceId = null,
    string? Evolution = null, string? Edits = null)
{
    public override string ToString() => Title + " · " + Caption;
    public string Caption => string.Join("  ·  ", new[] { Automation ? ArchiveText.Format("archive.caption.automation", "{0} · 自动化", Source) : Source, Path.GetFileName(Workspace.TrimEnd('/', '\\')),
        Time == default ? "" : Time.ToLocalTime().ToString("MM-dd") }.Where(s => s.Length > 0));
}
internal sealed record Message(string Role, string Text, ToolFootprint? Tool = null)
{
    public override string ToString() => ArchiveLibrary.DisplayLabel(Role);
}
internal sealed record Snapshot(List<Entry> Entries, int Skipped, string Summary = "", string Details = "");

internal sealed partial class ArchiveLibrary
{
    private readonly string _archive, _memory, _chats;
    private readonly ArchiveCollector _collector;

    public ArchiveLibrary(string? profile = null)
    {
        _collector = new ArchiveCollector(profile);
        var root = Path.GetFullPath(Path.Combine(profile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ksf"));
        _archive = _collector.DirectoryPath;
        _memory = Path.Combine(root, "session-memory");
        _chats = Path.Combine(root, "maf", "web", "chats");
    }

    public MemorySettingsFile Settings => new(_memory);
    internal string MemoryDirectory => _memory;

    public ArchiveRun Collect(CancellationToken token, IProgress<int> progress) => _collector.Run("manual", token, progress);

    private static string Text(JsonNode? n, string key) => n?[key]?.ToString() ?? "";
    private static DateTimeOffset Date(string value) => DateTimeOffset.TryParse(value, out var time) ? time : default;
    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    internal static bool Digest(string key) => key.Length == 64 && key.All(char.IsAsciiHexDigit);
    internal static JsonObject Json(string file)
    {
        var info = new FileInfo(file);
        if (info.Length > 256L * 1024 * 1024 || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException(ArchiveText.Resolve("library.file.tooLarge", "无法读取超大文件或链接。"));
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return JsonNode.Parse(stream)?.AsObject() ?? throw new InvalidDataException();
    }
    private static readonly Dictionary<string, string> Providers = new()
    {
        ["heron-ai"] = "Heron", ["ksfai"] = "Heron", ["codex"] = "Codex",
        ["claude-code"] = "Claude Code", ["antigravity"] = "Antigravity"
    };

    public Snapshot Read(Section section, CancellationToken token, string scene = "coding")
    {
        if (section == Section.Cards) return new(scene == "chat" ? [] : Cards(token, scene: scene).OrderByDescending(c => c.Time).ToList(), 0);
        var entries = new Dictionary<string, Entry>();
        var chatKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var skipped = 0;
        void TryFile(Action read)
        {
            try { read(); }
            catch (Exception e) when (e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException
                or InvalidOperationException or ArgumentException or FormatException or RegexMatchTimeoutException) { skipped++; }
        }
        var index = Path.Combine(_archive, "index.json");
        if (File.Exists(index)) TryFile(() =>
        {
            foreach (var (key, row) in Json(index)["sessions"] as JsonObject ?? throw new InvalidDataException())
            {
                token.ThrowIfCancellationRequested();
                TryFile(() =>
                {
                    string provider = Text(row,"provider"), fingerprint = Text(row,"fingerprint");
                    if (fingerprint.Length == 0) return;
                    if (!Digest(key) || !Digest(fingerprint) || !Providers.TryGetValue(provider, out var label))
                        throw new InvalidDataException();
                    var file = Path.Combine(_archive, provider, key, fingerprint + ".json");
                    if (!File.Exists(file)) throw new FileNotFoundException();
                    // New snapshots have a complete listing in the index. Keep old entries lazy after the next collection.
                    var doc = row?["title"] != null && row["updated_at"] != null ? row : Archived(file);
                    var id = Text(doc,"source_id");
                    if (id.Length == 0) throw new InvalidDataException();
                    var name = DisplayClean(Text(doc,"title"));
                    var cwd = DisplayClean(Text(doc, "cwd"));
                    if (cwd.Length == 0) cwd = DisplayClean(Text(doc?["workspace"], "name"));
                    entries[key] = new Entry(key, name.Length > 0 ? name : id, label, cwd, Date(Text(doc,"updated_at")), file,
                        Automation: row?["automation"]?.GetValue<bool>() == true || ArchiveCollector.InRunFolder(cwd),
                        SourceTicks: row?["source_ticks"]?.GetValue<long>() ?? 0,
                        SourceLength: row?["source_length"]?.GetValue<long>() ?? 0, SourceId: id);
                    if (label == "Heron") chatKeys[Text(row,"migrated_id") is { Length: > 0 } mapped ? mapped : id] = key;
                });
            }
        });
        if (Directory.Exists(_chats))
        foreach (var file in Directory.EnumerateFiles(_chats, "*.json"))
        {
            token.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "D", out _)) continue;
            TryFile(() =>
            {
                var id = Path.GetFileNameWithoutExtension(file);
                var key = chatKeys.GetValueOrDefault(id) ?? id;
                var archived = entries.GetValueOrDefault(key);
                var stat = new FileInfo(file);
                if (archived?.SourceTicks == stat.LastWriteTimeUtc.Ticks && archived.SourceLength == stat.Length) return;
                var doc = Json(file);
                if (Text(doc, "id") != id) throw new InvalidDataException();
                if (doc["deleted"]?.GetValue<bool>() == true || doc["rounds"] is not JsonArray rounds ||
                    rounds.Count == 0 && (archived != null || doc["seed"] is not JsonArray { Count: > 0 })) return;
                var time = DateTimeOffset.FromUnixTimeMilliseconds(doc["updated"]?.GetValue<long>() ?? 0);
                var isTask = doc["createdByTaskID"] != null || ArchiveCollector.InRunFolder(Text(doc,"workspace")) ||
                    rounds.Any(r => r?["schedule"] != null);
                entries[key] = new Entry(key, DisplayClean(Text(doc,"title")), "Heron",
                    DisplayClean(Text(doc,"workspace")), time, file, Automation: isTask, SourceId: id);
            });
        }
        var latest = Path.Combine(_archive, "latest.json");
        var summary = "";
        var details = "";
        if (File.Exists(latest)) TryFile(() =>
        {
            var report = Json(latest);
            var date = Date(Text(report,"finished_at"));
            if (date == default) return;
            var status = Text(report,"status") switch
            {
                "partial" => ArchiveText.Resolve("library.status.partial", "部分完成"),
                "failed" => ArchiveText.Resolve("library.status.failed", "归档失败"),
                "cancelled" => ArchiveText.Resolve("library.status.cancelled", "已取消"),
                _ => ArchiveText.Resolve("library.status.completed", "归档完成")
            };
            summary = ArchiveText.Format("library.summary.line", "{0:MM-dd HH:mm}  {1} · 新增或更新 {2} · 未变 {3}",
                date.ToLocalTime(), status, Text(report,"saved"), Text(report,"unchanged"));
            if (Text(report,"failed") is { Length: > 0 } failed and not "0")
                summary += ArchiveText.Format("library.summary.failed", " · 失败 {0}", failed);
            if (Text(report,"partial") is { Length: > 0 } pending and not "0")
                summary += ArchiveText.Format("library.summary.pending", " · 待补全 {0}", pending);
            details = string.Join(Environment.NewLine, (report["sources"] as JsonArray ?? []).Select(x =>
            {
                var name = Providers.GetValueOrDefault(Text(x,"id"), Text(x,"id"));
                var info = Text(x,"status") switch
                {
                    "missing" => ArchiveText.Resolve("library.source.missing", "未发现"),
                    "error" => ArchiveText.Resolve("library.source.error", "读取异常"),
                    _ => ArchiveText.Format("library.source.count", "{0} 条", Text(x,"count"))
                };
                return name + "  " + info;
            }));
        });
        return new(entries.Values.OrderByDescending(e => e.Time).ToList(), skipped, summary, details);
    }

    public Snapshot Search(IEnumerable<Entry> entries, string query, bool fullText, CancellationToken token)
    {
        bool Match(string text) => text.Contains(query, StringComparison.OrdinalIgnoreCase);
        var matches = new List<Entry>();
        int skipped = 0;
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (Match(entry.Key) || Match(entry.Title) || Match(entry.Workspace) || Match(entry.Body) ||
                Match(entry.Memory?.Root ?? "") || Match(entry.SourceId ?? ""))
            {
                matches.Add(entry);
                continue;
            }
            if (!fullText || entry.File == null) continue;
            try
            {
                if (ToolTranscript.CompactDisplay(Preview(entry, token), token).Any(m => Match(m.Text))) matches.Add(entry);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or
                UnauthorizedAccessException or InvalidOperationException or ArgumentException or RegexMatchTimeoutException)
            { skipped++; }
        }
        return new(matches, skipped);
    }

    private static JsonObject Archived(string file) => Json(file)["sessions"] is JsonArray { Count: 1 } sessions &&
        sessions[0] is JsonObject doc ? doc : throw new InvalidDataException(ArchiveText.Resolve("library.archive.invalid", "归档格式无效。"));

    public List<Message> Preview(Entry entry, CancellationToken token)
    {
        if (entry.File == null) return [new(entry.Source, entry.Body)];
        var result = new List<Message>();
        if (Path.GetDirectoryName(entry.File) == _chats)
        {
            var chat = Json(entry.File);
            if (chat["deleted"]?.GetValue<bool>() == true || Text(chat,"id") + ".json" != Path.GetFileName(entry.File))
                throw new InvalidDataException(ArchiveText.Resolve("library.session.changed", "会话已变更，请刷新。"));
            void Append(JsonArray? items)
            {
                if (items is null) return;
                foreach (var item in items)
                {
                    token.ThrowIfCancellationRequested();
                    if (Text(item,"parent") is not ("" or "main")) continue;
                    var role = Text(item,"role");
                    if (role is not ("user" or "assistant" or "tool")) continue;
                    var text = DisplayClean(Text(item,"text"));
                    if (role == "user" && chat["attachments"]?[Text(item,"id")] != null)
                        text += "\n" + ArchiveText.Resolve("library.preview.attachment", "[附件]");
                    if (text.Length != 0) result.Add(new(role, text,
                        role == "tool" ? new ToolFootprint(text, Text(item,"status")) : null));
                }
            }
            Append(chat["seed"] as JsonArray);
            foreach (var round in chat["rounds"] as JsonArray ?? []) Append(round?["items"] as JsonArray);
        }
        else
        {
            foreach (var item in Archived(entry.File)["messages"] as JsonArray ?? [])
            {
                token.ThrowIfCancellationRequested();
                var role = Text(item,"role");
                if (role is not ("user" or "assistant")) continue;
                var value = Text(item,"text");
                if (value.Length > 0) result.Add(new(role, DisplayClean(value)));
                foreach (var call in item?["tool_calls"] as JsonArray ?? [])
                    result.Add(new("tool", DisplayClean(Text(call,"name") + " " + Text(call,"detail")),
                        new ToolFootprint(Text(call,"name"), Text(call,"status"))));
            }
        }
        return result;
    }

    private static readonly Regex Secrets = new(
        @"-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----[\s\S]*?-----END (?:RSA |EC |OPENSSH )?PRIVATE KEY-----|\b(?:sk-|ck_|tvly-|gh[pousr]_|github_pat_|AIza)[\w.-]{16,}|\beyJ[\w-]+\.[\w-]+\.[\w-]+|(?:api[ _-]?key|authorization|access[ _-]?token|password|密钥|密码)\s*[""']?\s*[:=：是为]\s*[""']?(?:Bearer\s+)?[^\s,""';<>\\]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    internal static bool HasSecret(string s) => Secrets.IsMatch(s);
    internal static string Clean(string s) => Secrets.Replace(s, "[已隐藏]").Trim();
    internal static string DisplayClean(string s) => Clean(s).Replace("[已隐藏]", ArchiveText.Resolve("library.redact.hidden", "[已隐藏]"), StringComparison.Ordinal);
    internal static string Label(string role) => role switch { "user" => "用户", "assistant" => "助手", "tool" => "工具", _ => role };
    internal static string DisplayLabel(string role) => role switch
    {
        "user" => ArchiveText.Resolve("library.role.user", "用户"),
        "assistant" => ArchiveText.Resolve("library.role.assistant", "助手"),
        "tool" => ArchiveText.Resolve("library.role.tool", "工具"),
        _ => role
    };

    public static string Export(Entry item, List<Message> messages, bool json)
    {
        var title = DisplayClean(item.Title).ReplaceLineEndings(" ");
        var id = DisplayClean(item.SourceId ?? item.Key).ReplaceLineEndings(" ");
        if (json) return JsonSerializer.Serialize(new { title, source = item.Source, source_id = id, updated_at = item.Time,
            messages = messages.Select(m => new { role = m.Role, text = DisplayClean(m.Text) }) }, new JsonSerializerOptions { WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        var text = new StringBuilder("# ").AppendLine(title).AppendLine()
            .Append(item.Source).Append(" · ").AppendLine(id);
        foreach (var m in ToolTranscript.CompactDisplay(messages))
            if (m.Role == "tool") text.AppendLine().Append("> ").AppendLine(m.Text);
            else text.Append("\n## ").AppendLine(DisplayLabel(m.Role)).AppendLine().AppendLine(DisplayClean(m.Text));
        return text.ToString();
    }
}
