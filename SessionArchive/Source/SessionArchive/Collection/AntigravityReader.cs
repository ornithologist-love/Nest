using System.Text.Json;
using System.Text.RegularExpressions;

namespace Heron.Plugins.SessionArchive;

internal sealed partial class ArchiveCollector
{
    private static string[] LocalRoots(string value)
    {
        string[] roots;
        try { roots = string.IsNullOrWhiteSpace(value) ? [] : JsonSerializer.Deserialize<string[]>(value) ?? []; }
        catch (JsonException) { roots = Regex.Split(value, @"[\s,;]+"); }
        return roots.Where(s => !string.IsNullOrEmpty(s)).Select(s =>
            Uri.TryCreate(s, UriKind.Absolute, out var uri) && uri.IsFile ? uri.LocalPath : s).ToArray();
    }

    private static void Antigravity(string home, Action<Source> add, Action<string, Exception> error)
    {
        using var db = OpenIndex(Path.Combine(home, "conversation_summaries.db"));
        var columns = Query(db, "PRAGMA table_info(conversation_summaries)").Select(r => r.GetString(1)).ToHashSet();
        string Optional(string name) => columns.Contains(name) ? name : "NULL";
        var tables = Tables(db);
        var meta = new Dictionary<string, (bool Archived, string Name)>();
        if (tables.Contains("conversations_fts_content"))
            foreach (var item in Query(db, "SELECT c0,c7,c12 FROM conversations_fts_content WHERE c1=-1"))
                meta[item.GetString(0)] = (item[1].ToString() == "1", item[2].ToString() ?? "");
        var children = tables.Contains("conversation_parents")
            ? Query(db, "SELECT conversation_id FROM conversation_parents").Select(r => r.GetString(0)).ToHashSet() : [];
        var rows = new List<Source>();
        foreach (var item in Query(db, $"""
            SELECT conversation_id,title,{Optional("preview")},last_modified_time,{Optional("project_id")},
                   {Optional("workspace_uris")},{Optional("last_user_input_time")}
            FROM conversation_summaries WHERE coalesce(nesting_depth,0)=0 AND coalesce(parent_conversation_id,'')=''
            """))
        {
            var id = item.GetString(0);
            if (!Guid.TryParseExact(id, "D", out _) || children.Contains(id)) continue;
            try
            {
                var file = Path.Combine(home, "brain", id, ".system_generated", "logs", "transcript_full.jsonl");
                if (!File.Exists(file)) continue; // The application prunes old logs before it drops index rows.
                var info = meta.GetValueOrDefault(id);
                var flag = Path.Combine(home, "annotations", id + ".pbtxt");
                var archived = File.Exists(flag) ? Regex.IsMatch(File.ReadAllText(flag), @"(?:^|\s)archived:\s*true\b") : info.Archived;
                var roots = LocalRoots(item[5].ToString() ?? "");
                var updated = When(item[3].ToString(), File.GetLastWriteTimeUtc(file));
                rows.Add(new("antigravity", home, id, file, "antigravity")
                {
                    Cwd = roots.FirstOrDefault() ?? "", Roots = roots, Archived = archived,
                    WorkspaceName = info.Name, WorkspaceId = item[4].ToString(),
                    Updated = updated, Created = When(item[6].ToString(), updated),
                    Title = item[1].ToString() is { Length: > 0 } title ? title : item[2].ToString() ?? ""
                });
            }
            catch (Exception e) when (Recoverable(e)) { error(id, e); }
        }
        foreach (var row in rows) add(row);
    }

    private static void ReadAntigravity(Source row, CancellationToken token)
    {
        foreach (var (offset, step) in Events(row, token))
        {
            var type = Txt(step, "type");
            if (type is not ("USER_INPUT" or "PLANNER_RESPONSE")) continue;
            var key = step["step_index"]?.ToString() ?? offset.ToString();
            var time = When(step["created_at"], row.Updated);
            var text = Txt(step, "content");
            if (type == "USER_INPUT")
            {
                text = UserText(text).Replace("<USER_REQUEST>", "").Replace("</USER_REQUEST>", "");
                if (Items(step["media"]).Count != 0) text += "\n[图片：此版本仅归档对话文字]";
                row.Add(key, time, "user", text);
            }
            else
            {
                var calls = Summaries(Items(step["tool_calls"]));
                row.Add(key, time, "assistant", text, calls.Length > 0 ? "progress" : "", calls);
            }
        }
    }
}
