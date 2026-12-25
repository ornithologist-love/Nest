using System.Buffers;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using ZstdSharp;

namespace Heron.Plugins.SessionArchive;

internal sealed partial class ArchiveCollector
{
    private static string Str(JsonNode? value) => value is JsonValue v && v.TryGetValue<string>(out var text) ? text : "";
    private static string Txt(JsonNode? n, string key) => n is JsonObject obj ? Str(obj[key]) : "";
    private static bool Flag(JsonNode? n, string key) => n is JsonObject obj && obj[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    private static JsonArray Items(JsonNode? node) => node as JsonArray ?? [];
    private static JsonObject ObjectAt(string file) => File.Exists(file) ? ArchiveLibrary.Json(file) : [];
    private static DateTimeOffset When(JsonNode? value, DateTimeOffset fallback = default)
    {
        if (value is JsonValue v && v.TryGetValue<long>(out var ms)) return DateTimeOffset.FromUnixTimeMilliseconds(ms);
        if (DateTimeOffset.TryParse(Str(value), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)) return date;
        return fallback != default ? fallback : throw new InvalidDataException("Missing message time.");
    }

    private static IEnumerable<string> Directories(string parent)
    {
        if (!Directory.Exists(parent)) yield break;
        foreach (var child in Directory.EnumerateDirectories(parent))
            if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0) yield return child;
    }

    // A log is append-only. Offsets refer to UTF-8 bytes in the uncompressed stream, including CRLF.
    private static IEnumerable<(long Offset, JsonObject Event)> Events(Source row, CancellationToken token)
    {
        // Codex can inline multiple images in a single JSONL event.
        var maxLine = (row.Provider == "codex" ? 64 : 32) * 1024 * 1024;
        using var file = new FileStream(row.File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using Stream input = row.File.EndsWith(".zstd") || row.File.EndsWith(".zst") ? new DecompressionStream(file) : file;
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        using var part = new MemoryStream();
        long offset = 0;
        try
        {
            int count;
            while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                token.ThrowIfCancellationRequested();
                for (int start = 0; start < count;)
                {
                    var newline = Array.IndexOf(buffer, (byte)10, start, count - start);
                    var end = newline < 0 ? count : newline;
                    if (part.Length + end - start > maxLine) throw new InvalidDataException("Oversize record.");
                    part.Write(buffer, start, end - start);
                    if (newline < 0) break;
                    var length = checked((int)part.Length);
                    if (length > 0 && !(length == 1 && part.GetBuffer()[0] == 13))
                    {
                        var node = JsonNode.Parse(part.GetBuffer().AsSpan(0, length));
                        yield return (offset, node as JsonObject ?? throw new InvalidDataException("Invalid log record."));
                    }
                    offset += length + 1;
                    part.SetLength(0);
                    start = end + 1;
                }
            }
            row.Partial = part.Length > 0;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static string Visible(JsonNode? parts)
    {
        if (parts is not JsonArray content) return Str(parts);
        return string.Join('\n', content.Select(p => Txt(p, "type") switch
        {
            "text" or "input_text" or "output_text" => Txt(p, "text"),
            "image" or "input_image" => "[图片：此版本仅归档对话文字]",
            "audio" or "input_audio" => "[音频：此版本仅归档对话文字]",
            "document" => "[文档附件：此版本仅归档对话文字]",
            "file" or "file-attachment" => "[文件附件：此版本仅归档对话文字]",
            _ => ""
        }).Where(s => s.Length != 0));
    }
    private static readonly Regex Metadata = new(
        @"<(environment_context|agents-instructions|system_reminder|system-reminder|local-command-caveat|recommended_plugins|in-app-browser-context|external_codex_apps_open_page|ADDITIONAL_METADATA|USER_SETTINGS_CHANGE|SYSTEM_MESSAGE)\b[^>]*>[\s\S]*?</\1>",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static string UserText(string text) => Metadata.Replace(text, "").Trim();

    private static Tool? Summary(JsonNode? call)
    {
        if (call is not JsonObject o) return null;
        var name = OneLine(Txt(o, "name"), 80);
        if (name.Length == 0) name = OneLine(Txt(o, "toolName"), 80);
        if (name.Length == 0) return null;
        var args = o["args"] ?? o["arguments"] ?? o["input"];
        if (args is JsonValue && Str(args).StartsWith('{'))
        {
            try { args = JsonNode.Parse(Str(args)); } catch (System.Text.Json.JsonException) { args = null; }
        }
        // Only approved fields are retained. Never copy a raw command, result body, URL or environment.
        foreach (var field in new[] { "path", "Path", "fileName", "file_path", "query", "ToolName", "Action", "Role" })
            if (Txt(args, field) is { Length: > 0 } detail) return new(name, OneLine(detail, 160));
        return new(name);
    }
    private static Tool[] Summaries(IEnumerable<JsonNode?> parts) => parts.Select(Summary).OfType<Tool>().ToArray();

    private static SqliteConnection OpenIndex(string file)
    {
        if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Linked index.");
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 3 }.ToString());
        try
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF";
            cmd.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }
    private static IEnumerable<SqliteDataReader> Query(SqliteConnection db, string query)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = query;
        using var data = cmd.ExecuteReader();
        while (data.Read()) yield return data;
    }
    private static HashSet<string> Tables(SqliteConnection db) =>
        Query(db, "SELECT name FROM sqlite_master WHERE type = 'table'").Select(row => row.GetString(0)).ToHashSet();
}
