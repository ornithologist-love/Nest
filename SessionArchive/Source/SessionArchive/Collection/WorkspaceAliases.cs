using System.Text.Json.Nodes;

namespace Heron.Plugins.SessionArchive;

internal sealed record CardInfo(string Root, int RecallCount, DateTimeOffset LastRecall, string Summary, string Kind, string Branch = "", string Provider = "");

// A display name is never a path. Only aliases the user explicitly registered may join two roots.
internal sealed class WorkspaceAliases
{
    private readonly Dictionary<string, string> _map = new(StringComparer.Ordinal);

    public WorkspaceAliases(JsonObject file)
    {
        if (file["version"]?.ToString() != "1" || file["groups"] is not JsonArray groups) return;
        foreach (var group in groups.OfType<JsonObject>())
        {
            var root = Key(group["root"]?.ToString() ?? "");
            if (root.Length == 0) continue;
            Add(root, root);
            foreach (var item in group["paths"] as JsonArray ?? []) Add(Key(item?.ToString() ?? ""), root);
            foreach (var item in group["names"] as JsonArray ?? [])
            {
                var name = item?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(name) && name.IndexOfAny(['\\', '/', ':']) < 0)
                    Add("name:" + name.ToLowerInvariant(), root);
            }
        }
    }

    private static string Key(string path)
    {
        path = path.Trim();
        if (!Path.IsPathFullyQualified(path)) return "";
        try
        {
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).Replace('\\','/');
            if (!OperatingSystem.IsWindows()) return path;
            if (path.StartsWith("//?/UNC/", StringComparison.OrdinalIgnoreCase)) path = "//" + path[8..];
            else if (path.StartsWith("//?/")) path = path[4..];
            return path.ToLowerInvariant();
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return ""; }
    }

    private void Add(string key, string root)
    {
        if (key.Length != 0 && !_map.TryAdd(key, root) && _map[key] != root) _map[key] = "";
    }

    public string Resolve(string value)
    {
        var path = Key(value);
        return path.Length > 0 ? _map.GetValueOrDefault(path, path)
            : _map.GetValueOrDefault("name:" + value.Trim().ToLowerInvariant(), "");
    }
}
