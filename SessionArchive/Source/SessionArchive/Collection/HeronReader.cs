using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Heron.Plugins.SessionArchive;

internal sealed partial class ArchiveCollector
{
    private void Heron(Action<Source> add, Action<string, Exception> error, CancellationToken token)
    {
        var maf = Path.Combine(Ksf, "maf");
        var dsh = Path.Combine(Ksf, "dsh");
        var logs = Path.Combine(dsh, "sessions");
        var chats = Path.Combine(maf, "web", "chats");
        var migrated = new Dictionary<string, Source>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(logs))
        {
            try
            {
                var registry = ObjectAt(Path.Combine(dsh, "storages", "workspace.json"));
                var extra = ObjectAt(Path.Combine(dsh, "heron-ai-workspaces.json"));
                var archived = Items(registry["global"]?["archivedSessionIds"]).Select(Str).ToHashSet();
                var workspaces = new Dictionary<string, (string Key, JsonObject Info)>();
                if (registry["tables"]?["workspaces"] is JsonObject map)
                    foreach (var (key, item) in map)
                        if (item is JsonObject info)
                            foreach (var id in Items(info["sessionIds"])) workspaces[Str(id)] = (key, info);

                // Use the same bounded directory traversal and generation precedence as HistoryImport.
                var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3,
                    AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
                var candidates = Directory.EnumerateFiles(logs, "session*.jsonl*", options)
                    .Where(f => Regex.IsMatch(Path.GetFileName(f), @"^session(?:\.v[1-4])?\.jsonl(?:\.zstd)?$"))
                    .GroupBy(Path.GetDirectoryName).Select(g => g.Max(StringComparer.Ordinal)!);
                foreach (var file in candidates)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        Signature(file);
                        var header = Events(new("heron-ai", dsh, "", file, "heron-ai"), token).FirstOrDefault().Event;
                        if (header == null || Txt(header, "type") != "session" || Txt(header, "id") is not { Length: > 0 } id)
                            throw new InvalidDataException("Invalid session header.");
                        if (Txt(header, "origin") == "subagent" || header["parentSession"] != null ||
                            header["delegationDepth"]?.GetValue<int>() > 0) continue;
                        var updated = new DateTimeOffset(File.GetLastWriteTimeUtc(file));
                        var row = new Source("heron-ai", dsh, id, file, "heron-ai")
                        {
                            Created = When(header["createdAt"], updated), Updated = updated, Cwd = Txt(header, "cwd"),
                            Automation = Txt(header, "origin") == "automation", Archived = archived.Contains(id)
                        };
                        if (workspaces.TryGetValue(id, out var w))
                        {
                            row.WorkspaceId = w.Key;
                            row.WorkspaceName = Txt(w.Info, "title");
                            var data = extra[w.Key];
                            row.Primary = Txt(data, "primaryPath") is { Length: > 0 } primary ? primary : Txt(w.Info, "path");
                            row.Roots = (data?["memberRoots"] as JsonArray ?? Items(data?["roots"]).Concat(Items(data?["additionalRoots"])))
                                .Select(r => Txt(r, "path")).Where(p => p.Length != 0).ToArray();
                        }
                        // The same 128 bits and System.Text.Json escaping as HistoryImport.ChatID.
                        var relative = Path.GetRelativePath(logs, file);
                        var chatId = Guid.ParseExact(ArchiveLibrary.Hash(JsonSerializer.Serialize(relative))[..32], "N").ToString();
                        migrated[chatId] = row;
                    }
                    catch (Exception e) when (Recoverable(e)) { error(Path.GetFileName(Path.GetDirectoryName(file)) ?? "", e); }
                }
            }
            catch (Exception e) when (Recoverable(e)) { error("dsh", e); }
        }

        if (Directory.Exists(chats))
        foreach (var file in Directory.EnumerateFiles(chats, "*.json"))
        {
            token.ThrowIfCancellationRequested();
            var id = Path.GetFileNameWithoutExtension(file);
            if (!Guid.TryParseExact(id, "D", out _)) continue;
            // A migrated chat initially holds a copy of the transcript in its seed. Defer reading it
            // until the collector knows whether either file changed since the last complete snapshot.
            if (migrated.TryGetValue(id, out var original))
            {
                original.MigratedId = id;
                original.MigratedFile = file;
            }
            else add(new("heron-ai", maf, id, file, "maf"));
        }
        foreach (var row in migrated.Values) add(row);
    }

    private Source? ReadHistory(Source row, CancellationToken token, bool captureEdits)
    {
        if (row.MigratedFile is { } file && row.MigratedId is { } id)
        {
            var doc = ArchiveLibrary.Json(file);
            if (Txt(doc, "id") != id) throw new InvalidDataException("Invalid chat ID.");
            if (Flag(doc, "deleted")) return null;
            if (Items(doc["rounds"]).Count != 0)
            {
                // A continued conversation supersedes the old body, but keeps its archive and evidence links.
                var active = new Source("heron-ai", Path.Combine(Ksf, "maf"), id, file, "maf")
                    { Key = row.Key, MigratedId = id };
                ReadMaf(active, token, doc, captureEdits);
                return active;
            }
            row.Archived = Flag(doc, "archived");
            row.Title = Txt(doc, "title");
        }
        ReadDSH(row, token);
        return row;
    }

    private void ReadMaf(Source row, CancellationToken token, JsonObject? chat = null, bool captureEdits = false)
    {
        chat ??= ArchiveLibrary.Json(row.File);
        if (Txt(chat, "id") != row.Id || chat["rounds"] is not JsonArray rounds || chat["seed"] is not JsonArray seed)
            throw new InvalidDataException("Invalid chat document.");
        if (Flag(chat, "deleted") || (_existingArchive == null && rounds.Any(r => Txt(r, "status") == "running"))) return;
        row.Title = Txt(chat, "title");
        row.Cwd = Txt(chat, "workspace");
        row.Updated = When(chat["updated"]);
        row.Created = When(rounds.FirstOrDefault()?["started"], row.Updated);
        row.Archived = Flag(chat, "archived");
        row.Automation = InRunFolder(row.Cwd) || chat["createdByTaskID"] != null || rounds.Any(r => r?["schedule"] != null);
        int inherited = chat["forkRounds"]?.GetValue<int>() ?? 0;
        void Append(JsonArray items, string key, DateTimeOffset time, bool eligible, string? branch = null)
        {
            for (var i = 0; i < items.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var item = items[i];
                if (Txt(item, "parent") is not ("" or "main")) continue;
                var role = Txt(item, "role");
                if (role is not ("user" or "assistant" or "tool")) continue;
                var text = Txt(item, "text");
                if (role == "user" && Txt(item, "id") is { Length: > 0 } file && chat["attachments"]?[file] != null)
                    text += "\n[文件附件：此版本仅归档对话文字]";
                if (role == "tool")
                {
                    var status = OneLine(Txt(item, "status"), 32);
                    var patch = captureEdits && eligible && branch != null && status == "completed" &&
                        Txt(item, "errorCode").Length == 0 ? AppliedEdits(item?["patch"]) : null;
                    row.Add(key + ":" + i, time, "assistant", "", "progress",
                        [new(OneLine(text), Status: status, AppliedPatch: patch)], eligible);
                }
                else row.Add(key + ":" + i, time, role, text, calls: [], eligible: eligible,
                    gitBranch: eligible && role == "user" ? branch : null);
            }
        }
        Append(seed, "seed", row.Created, false);
        for (var i = 0; i < rounds.Count; i++)
        {
            var round = rounds[i] ?? throw new InvalidDataException();
            var branch = ValidBranch(Txt(round, "gitBranch"));
            Append(Items(round["items"]), Txt(round, "id"), When(round["started"], row.Updated),
                !row.Automation && i >= inherited && Txt(round, "status") == "completed", branch);
        }
    }

    private static string LegacyTitle(Source row, JsonObject header)
    {
        var segment = Regex.Replace(row.Id, @"[^A-Za-z0-9._-]", ch => "~" + ((int)ch.Value[0]).ToString("X4"));
        try
        {
            var cache = ObjectAt(Path.Combine(row.Home, "storages", "session_projcache", "sessions", segment + ".json"))["record"];
            var owner = cache?["identity"];
            if (owner?["createdAt"] != null && JsonNode.DeepEquals(owner["createdAt"], header["createdAt"]) &&
                Txt(owner, "cwd") == row.Cwd) return Txt(cache?["rows"]?["title"], "val");
        }
        catch (Exception e) when (Recoverable(e)) { /* Optional title metadata must not block a transcript. */ }
        return "";
    }

    private static void ReadDSH(Source row, CancellationToken token)
    {
        var keepTitle = row.Title.Length != 0;
        foreach (var (offset, record) in Events(row, token))
        {
            var type = Txt(record, "type");
            if (type == "session")
            {
                if (Txt(record, "id") != row.Id) throw new InvalidDataException("Session ID changed.");
                if (!keepTitle && LegacyTitle(row, record) is { Length: > 0 } title)
                {
                    row.Title = title;
                    keepTitle = true;
                }
                continue;
            }
            var data = record["data"];
            if (type == "session/title" && !keepTitle) row.Title = Txt(data, "title");
            if (type is not ("user/message" or "assistant/message")) continue;
            var user = type == "user/message";
            if (user && Txt(data?["source"], "kind") is not ("user" or "user-question-reply")) continue;
            var parts = Items((user ? data : data?["message"])?["content"]);
            var text = Visible(parts);
            var calls = user ? [] : Summaries(parts.Where(p => Txt(p, "type") == "tool-call"));
            if (row.Title.Length == 0 && user) row.Title = OneLine(text, 120);
            row.Add(record["seq"]?.ToString() ?? offset.ToString(), When(record["time"], row.Created),
                user ? "user" : "assistant", text, calls.Length > 0 ? "progress" : "", calls);
        }
    }
}
