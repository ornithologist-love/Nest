using Microsoft.Data.Sqlite;
using System.Text;
using System.Text.Json.Nodes;

namespace Heron.Plugins.SessionArchive;

internal sealed partial class ArchiveLibrary
{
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
                Body: notes == null ? "" : Clean(notes.ToString()),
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
}
