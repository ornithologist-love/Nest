using System.Text.Json.Nodes;

namespace Heron.Plugins.SessionArchive;

internal sealed partial class ArchiveCollector
{
    private static void Codex(string home, Action<Source> add, Action<string, Exception> error)
    {
        using var db = OpenIndex(Path.Combine(home, "state_5.sqlite"));
        var tables = Tables(db);
        var projects = new Dictionary<string, (string Name, List<string> Paths)>();
        var aliases = new Dictionary<string, string>();
        if (tables.Contains("projects") && tables.Contains("project_roots"))
        {
            foreach (var item in Query(db, "SELECT id, name FROM projects"))
                projects[item.GetString(0)] = (item[1].ToString() ?? "", []);
            foreach (var item in Query(db, "SELECT project_id, path FROM project_roots ORDER BY position"))
                if (projects.TryGetValue(item.GetString(0), out var project)) project.Paths.Add(item.GetString(1));
            if (tables.Contains("project_idempotency_keys"))
                foreach (var item in Query(db, "SELECT key, project_id FROM project_idempotency_keys"))
                    aliases[item.GetString(0)] = item.GetString(1);
        }
        var state = ObjectAt(Path.Combine(home, ".codex-global-state.json"));
        var columns = Query(db, "PRAGMA table_info(threads)").Select(r => r.GetString(1)).ToHashSet();
        string Optional(string name) => columns.Contains(name) ? name : "NULL";
        // Finish the short read transaction before processing large logs.
        var rows = new List<Source>();
        foreach (var data in Query(db, $"""
            SELECT id,source,rollout_path,title,cwd,created_at,updated_at,{Optional("project_id")},{Optional("name")},{Optional("archived")}
            FROM threads WHERE source NOT LIKE '%subagent%' ORDER BY updated_at DESC
            """))
        {
            var id = data.GetString(0);
            try
            {
                var path = data.GetString(2);
                // Codex also stores local drive paths using the Win32 extended-length prefix.
                if (OperatingSystem.IsWindows() && path.StartsWith(@"\\?\", StringComparison.Ordinal) &&
                    path.Length >= 7 && char.IsAsciiLetter(path[4]) && path[5..7] == @":\")
                    path = path[4..];
                var file = Path.GetFullPath(path, home);
                if (!File.Exists(file) && !file.EndsWith(".zst")) file += ".zst";
                var relative = Path.GetRelativePath(home, file);
                if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar) ||
                    !(file.EndsWith(".jsonl") || file.EndsWith(".jsonl.zst"))) throw new InvalidDataException("Unexpected rollout path.");
                var row = new Source("codex", home, id, file, data.GetString(1))
                {
                    Title = data[8].ToString() is { Length: > 0 } name ? name : data[3].ToString() ?? "",
                    Cwd = data[4].ToString() ?? "", Created = DateTimeOffset.FromUnixTimeSeconds(data.GetInt64(5)),
                    Updated = DateTimeOffset.FromUnixTimeSeconds(data.GetInt64(6)), Archived = !data.IsDBNull(9) && data.GetInt64(9) != 0
                };
                var assignment = state["thread-project-assignments"]?[id];
                var key = data[7].ToString() is { Length: > 0 } projectId ? projectId :
                    Txt(assignment, "projectKind") == "local" ? Txt(assignment, "projectId") : "";
                if (!projects.ContainsKey(key)) key = aliases.GetValueOrDefault(key, key);
                if (projects.TryGetValue(key, out var project))
                {
                    row.WorkspaceId = key;
                    row.WorkspaceName = project.Name;
                    row.Roots = project.Paths.ToArray();
                }
                else if (state["local-projects"]?[key] is JsonObject legacy)
                {
                    row.WorkspaceId = Txt(legacy, "id") is { Length: > 0 } native ? native : key;
                    row.WorkspaceName = Txt(legacy, "name");
                    row.Roots = Items(legacy["rootPaths"]).Select(Str).ToArray();
                }
                row.Primary = row.Roots.FirstOrDefault();
                rows.Add(row);
            }
            catch (Exception e) when (Recoverable(e)) { error(id, e); }
        }
        foreach (var row in rows) add(row);
    }

    private static void ReadCodex(Source row, CancellationToken token)
    {
        bool verified = false, userTurn = true;
        string? branch = null;
        var pendingTools = new List<Tool>();
        foreach (var (offset, record) in Events(row, token))
        {
            var type = Txt(record, "type");
            var payload = record["payload"];
            if (type == "session_meta")
            {
                if (Txt(payload, "id") != row.Id) throw new InvalidDataException("Session ID mismatch.");
                verified = true;
            }
            if (type == "event_msg" && Txt(payload, "type") == "task_started") { userTurn = false; branch = null; pendingTools.Clear(); }
            if (type == "turn_context") branch = ValidBranch(Txt(payload, "git_branch"));
            if (type == "response_item" && Txt(payload, "type") is "function_call" or "custom_tool_call")
            {
                if (userTurn && pendingTools.Count < 128 && Txt(payload, "name") is { Length: > 0 } tool)
                    pendingTools.Add(new(OneLine(tool, 80)));
                continue;
            }
            if (type != "response_item" || Txt(payload, "type") != "message") continue;
            var role = Txt(payload, "role");
            var phase = Txt(payload, "channel") is { Length: > 0 } channel ? channel : Txt(payload, "phase");
            if (role is not ("user" or "assistant") || phase == "analysis" || role == "assistant" && !userTurn) continue;
            var text = Visible(payload?["content"]);
            if (role == "user")
            {
                if (text.TrimStart().StartsWith("# AGENTS.md instructions", StringComparison.Ordinal)) continue;
                text = UserText(text);
                if (text.Length != 0) { userTurn = true; pendingTools.Clear(); }
            }
            if (string.IsNullOrWhiteSpace(text)) continue;
            var tools = role == "assistant" && phase != "commentary" && pendingTools.Count > 0 ? pendingTools.ToArray() : null;
            if (tools != null) pendingTools.Clear();
            row.Add(offset.ToString(), When(record["timestamp"]), role, text, phase switch
            {
                "commentary" => "progress", "final" or "final_answer" => "answer", _ => ""
            }, calls: tools, gitBranch: role == "user" ? branch : null);
        }
        if (!verified) throw new InvalidDataException("Missing session header.");
    }
}
