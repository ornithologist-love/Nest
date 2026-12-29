using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Heron.Plugins.SessionArchive;

internal sealed partial class ArchiveCollector
{
    private Dictionary<string, bool> DesktopArchives()
    {
        var states = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var parents = Directories(Path.Combine(Home("LOCALAPPDATA","AppData/Local"), "Claude-Data"))
                .Append(Path.Combine(Home("APPDATA","AppData/Roaming"), "Claude"))
                .Append(Path.Combine(_profile, "Library", "Application Support", "Claude"))
                .Append(Path.Combine(_profile, ".config", "Claude"));
            foreach (var parent in parents)
            foreach (var org in Directories(Path.Combine(parent, "claude-code-sessions")).SelectMany(Directories))
            {
                var archived = Items(ObjectAt(Path.Combine(org, "archived-sessions.idx"))["archived"]).Select(Str).ToHashSet();
                foreach (var file in Directory.EnumerateFiles(org, "local_*.json"))
                {
                    var stem = Path.GetFileNameWithoutExtension(file);
                    if (!Guid.TryParseExact(stem[6..], "D", out _) || File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) continue;
                    using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    var bytes = new byte[Math.Min(8192, stream.Length)];
                    stream.ReadExactly(bytes);
                    var match = Regex.Match(Encoding.UTF8.GetString(bytes), @"""cliSessionId""\s*:\s*""([a-f0-9-]{36})""", RegexOptions.IgnoreCase);
                    var id = match.Success ? match.Groups[1].Value : stem[6..];
                    states[id] = states.GetValueOrDefault(id) || archived.Contains(stem);
                }
            }
        }
        catch (Exception e) when (Recoverable(e)) { /* Desktop flags are optional. CLI logs are independent. */ }
        return states;
    }

    private void Claude(string home, Action<Source> add, Action<string, Exception> error)
    {
        var desktop = DesktopArchives();
        foreach (var archived in new[] { false, true })
        {
            var root = Path.Combine(home, archived ? "projects-archive" : "projects");
            if (!Directory.Exists(root)) continue;
            var directories = Directories(root);
            if (archived) directories = directories.Prepend(root);
            foreach (var directory in directories)
            foreach (var file in Directory.EnumerateFiles(directory, "*.jsonl"))
            {
                var id = Path.GetFileNameWithoutExtension(file);
                if (!Guid.TryParseExact(id, "D", out _)) continue;
                add(new("claude-code", home, id, file, "claude-code")
                {
                    WorkspaceId = directory == root ? null : Path.GetFileName(directory),
                    Updated = File.GetLastWriteTimeUtc(file), Archived = desktop.GetValueOrDefault(id, archived)
                });
            }
        }
    }

    private static void ReadClaude(Source row, CancellationToken token)
    {
        bool verified = false;
        var positions = new Dictionary<string, int>();
        foreach (var (offset, record) in Events(row, token))
        {
            if (Flag(record, "isSidechain")) continue;
            var same = Txt(record, "sessionId") == row.Id;
            verified |= same; // A fork may start with its ancestor's messages.
            var type = Txt(record, "type");
            if (type == "custom-title" && same && Txt(record, "customTitle") is { Length: > 0 } custom) row.Title = custom;
            if (row.Cwd.Length == 0) row.Cwd = Txt(record, "cwd");
            if (type is not ("user" or "assistant") || Txt(record["message"], "role") != type ||
                Flag(record, "isMeta") || Flag(record, "isCompactSummary")) continue;
            var parts = record["message"]?["content"];
            var text = Visible(parts);
            if (type == "user")
            {
                text = UserText(text);
                if (row.Title.Length == 0) row.Title = OneLine(text, 160);
            }
            var calls = type == "assistant" ? Summaries(Items(parts).Where(p => Txt(p, "type") == "tool_use")) : [];
            if (string.IsNullOrWhiteSpace(text)) continue;
            var time = When(record["timestamp"]);
            if (row.Created == default) row.Created = time;
            var key = Txt(record, "uuid") is { Length: > 0 } id ? id : offset.ToString();
            row.Add(key, time, type, text, calls.Length > 0 ? "progress" : "", calls,
                gitBranch: same && type == "user" ? ValidBranch(Txt(record, "gitBranch")) : null);
            if (!positions.TryAdd(key, row.Messages.Count - 1))
            {
                row.Messages[positions[key]] = row.Messages[^1];
                row.Messages.RemoveAt(row.Messages.Count - 1);
            }
        }
        if (!verified) throw new InvalidDataException("Unverified session.");
    }
}
