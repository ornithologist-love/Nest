using Microsoft.Data.Sqlite;
using System.Text;
using System.Text.Json.Nodes;

namespace Heron.Plugins.SessionArchive;

internal sealed partial class ArchiveLibrary
{
    private string QueueFile => Path.Combine(_memory, "review-queue.json");
    private static JsonObject OptionalObject(string file)
    {
        try { return File.Exists(file) ? Json(file) : []; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidDataException or System.Text.Json.JsonException or InvalidOperationException) { return []; }
    }

    private IEnumerable<Entry> Cards(CancellationToken token, string? workspace = null, bool summaryOnly = false, string scene = "coding")
    {
        var db = Path.Combine(_memory, "data", "data", scene == "working" ? "coding_memory.db" : "coding_memory_cv.db");
        if (!File.Exists(db)) yield break;
        var metaFile = Path.Combine(_memory, "card-metadata.json");
        var metadata = File.Exists(metaFile) ? Json(metaFile) : new JsonObject();
        var stats = summaryOnly ? new JsonObject() : OptionalObject(Path.Combine(_memory, "recall-stats.json"));
        var aliases = new WorkspaceAliases(OptionalObject(Path.Combine(_memory, "workspace-aliases.json")));
        var requested = workspace == null ? null : aliases.Resolve(workspace);
        if (requested == "") yield break;
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = db, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 3 }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT experience_id, 'experience', task, solution, workspace_id, coalesce(updated_at, created_at), session_id, branch, source
            FROM coding_memory_meta
            UNION ALL
            SELECT fact_id, 'fact', subject, statement, workspace_id, created_at, session_id, branch, source
            FROM working_fact WHERE status='active'
            """;
        using var data = cmd.ExecuteReader();
        string Get(int i) => data[i].ToString() ?? "";
        while (data.Read())
        {
            token.ThrowIfCancellationRequested();
            var id = Get(0);
            var extra = metadata[id];
            var sources = extra?["source_workspaces"] as JsonArray ?? [];
            var roots = sources.SelectMany(w => new[] { Text(w, "primary_root") }
                .Concat((w?["roots"] as JsonArray ?? []).Select(item => item?.ToString() ?? "")))
                .Select(aliases.Resolve).Distinct(StringComparer.Ordinal).ToArray();
            var fallback = aliases.Resolve(Get(4));
            var root = roots.Length > 1 ? "" : roots.FirstOrDefault() ?? fallback;
            if (requested != null && (root != requested ||
                fallback.Length != 0 && fallback != requested)) continue;
            var title = extra?["task"]?.ToString() ?? Get(2);
            var body = Get(3);
            var notes = summaryOnly ? null : new StringBuilder(body);
            var recall = stats[id] as JsonObject;
            int.TryParse(Text(recall, "count"), out var count);
            var category = Text(extra, "category") switch
            {
                "lesson" => "经验", "regret" => "复盘", "pitfall" => "易错点", "preference" => "偏好",
                "constraint" => "约束", "fact" => "事实", _ => Get(1) == "fact" ? "事实" : "经验"
            };
            string? origin = null;
            foreach (var evidence in extra?["evidence"] as JsonArray ?? [])
            {
                if (Text(evidence,"session_id") is { Length: > 0 } source && Digest(source)) origin ??= source;
                if (requested == null)
                    notes!.Append("\n\n").AppendLine(Text(evidence,"title")).Append(Text(evidence,"text"));
            }
            var displayed = Text(extra, "workspace_name") is { Length: > 0 } name ? name : Get(4);
            yield return new(id, Clean(title.Length > 0 ? title : body), category, Clean(displayed), Date(Get(5)),
                Body: notes == null ? "" : Clean(notes.ToString()), Version: summaryOnly ? null : CardVersion(id, Get(1), title, body),
                Evidence: origin ?? (Digest(Get(6)) ? Get(6) : null),
                Memory: new(root, count, Date(Text(recall, "last_at")), Clean(body), Get(1), Clean(Get(7)), Clean(Get(8))));
        }
    }

    internal static string Quote(string value)
    {
        var b = new StringBuilder("\"");
        foreach (var c in value) b.Append(c switch {
            '"' => "\\\"", '\\' => "\\\\", '\n' => "\\n", '\r' => "\\r", '\t' => "\\t",
            '\b' => "\\b", '\f' => "\\f", < ' ' => $"\\u{(int)c:x4}", _ => c.ToString()
        });
        return b.Append('"').ToString();
    }

    // The existing review queue hashes JSON with a space after each comma and literal Unicode.
    internal static string CardVersion(params string[] fields)
    {
        return Hash("[" + string.Join(", ", fields.Select(Quote)) + "]")[..16];
    }

    private JsonObject Queue()
    {
        var queue = Json(QueueFile);
        if (Text(queue,"schema") != "session-memory/review-queue-v1" || queue["items"] is not JsonObject ||
            queue["decisions"] is not JsonObject) throw new InvalidDataException("审核队列格式不匹配。");
        return queue;
    }

    private Snapshot Reviews(CancellationToken token)
    {
        if (!File.Exists(QueueFile)) return new([], 0);
        var items = Queue()["items"]!.AsObject();
        var current = Cards(token).ToDictionary(c => c.Key);
        var entries = new List<Entry>();
        int stale = 0;
        foreach (var (key, row) in items)
        {
            token.ThrowIfCancellationRequested();
            if (row?["cards"] is not JsonArray { Count: > 0 } cards ||
                cards.Any(c => current.GetValueOrDefault(Text(c,"id"))?.Version != Text(c,"fingerprint")))
            { stale++; continue; }
            var kind = Text(row,"type") switch { "drop" => "删除建议", "merge" => "合并建议", "conflict" => "冲突", _ => null };
            if (kind is null) { stale++; continue; }
            var first = current[Text(cards[0],"id")];
            var body = new StringBuilder();
            foreach (var value in new[] { Text(row,"reason"), Text(row,"note"), Text(row["draft"],"task"),
                Text(row["draft"],"text"), Text(row["draft"],"solution"), Text(row["draft"],"conflicts") })
                if (!string.IsNullOrEmpty(value) && value != "[]") body.AppendLine(value).AppendLine();
            foreach (var card in cards) body.AppendLine(Text(card,"task")).AppendLine(Text(card,"text")).AppendLine();
            entries.Add(new(key, first.Title, kind, first.Workspace, Date(Text(row,"created_at")), Body: Clean(body.ToString()),
                Version: Hash(row.ToJsonString()), Decision: kind == "删除建议" ? "keep" : "skip"));
        }
        return new(entries.OrderByDescending(e => e.Time).ToList(), stale);
    }

    // Only decisions which do not mutate the vector store are safe alongside the legacy writer.
    public void Decide(Entry entry, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var gate = File.Open(Path.Combine(_memory, "writing.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        gate.Lock(0, 1);
        var queue = Queue();
        var items = queue["items"]!.AsObject();
        var row = items[entry.Key];
        if (row == null || entry.Version != Hash(row.ToJsonString()) || row["cards"] is not JsonArray { Count: > 0 } cards ||
            entry.Decision != (Text(row,"type") == "drop" ? "keep" : "skip"))
            throw new InvalidOperationException("建议已更新，请刷新。");
        var current = Cards(token).ToDictionary(c => c.Key);
        if (cards.Any(c => current.GetValueOrDefault(Text(c,"id"))?.Version != Text(c,"fingerprint")))
            throw new InvalidOperationException("闪卡已更新，请刷新。");
        queue["decisions"]![entry.Key] = new JsonObject {
            ["at"] = DateTimeOffset.UtcNow, ["decision"] = entry.Decision, ["choices"] = null,
            ["fingerprints"] = new JsonArray(cards.Select(c => Text(c,"fingerprint")).Order(StringComparer.Ordinal)
                .Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) };
        items.Remove(entry.Key);
        var tmp = QueueFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, queue.ToJsonString());
            token.ThrowIfCancellationRequested();
            File.Move(tmp, QueueFile, true);
        }
        finally { File.Delete(tmp); }
    }
}
