using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Heron.Plugins.SessionArchive;

internal enum AuditMetric { Archive, Memory }
internal sealed record AuditSeries(string Key, string Label);
internal sealed record AuditDay(DateOnly Date, int[] Counts, double Mean)
{
    public int Total => Counts.Sum();
}
internal sealed record AuditSnapshot(AuditSeries[] Series, AuditDay[] Days, int Skipped, bool HasSource);

internal sealed partial class ArchiveLibrary
{
    private static readonly AuditSeries[] ArchiveSeries =
        [new("heron-ai", "Heron"), new("codex", "Codex"), new("claude-code", "Claude Code"), new("antigravity", "Antigravity")];
    private static readonly AuditSeries[] MemorySeries = [new("experience", "经验"), new("fact", "事实")];

    public AuditSnapshot Audit(AuditMetric metric, int days, DateTimeOffset now, TimeZoneInfo zone, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(days);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(days, 90);
        var series = metric == AuditMetric.Archive ? ArchiveSeries : MemorySeries;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var first = today.AddDays(1 - days - 6); // Include six earlier dates for the first rolling average.
        var buckets = Enumerable.Range(0, days + 6).Select(_ => new int[series.Length]).ToArray();
        int skipped = 0;
        void Add(string value, int seriesIndex)
        {
            if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var stamp))
            { skipped++; return; }
            if (stamp > now) return;
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(stamp, zone).DateTime);
            var i = day.DayNumber - first.DayNumber;
            if (i >= 0 && i < buckets.Length) buckets[i][seriesIndex]++;
        }

        bool exists;
        if (metric == AuditMetric.Archive)
        {
            exists = File.Exists(Path.Combine(_archive, "index.json"));
            foreach (var (provider, index) in new[] { ("heron-ai", 0), ("ksfai", 0), ("codex", 1), ("claude-code", 2), ("antigravity", 3) })
            {
                var folder = Path.Combine(_archive, provider);
                if (!Directory.Exists(folder) || IsLink(folder)) continue;
                exists = true;
                foreach (var session in Directory.EnumerateDirectories(folder))
                {
                    token.ThrowIfCancellationRequested();
                    if (!Digest(Path.GetFileName(session)) || IsLink(session)) continue;
                    foreach (var path in Directory.EnumerateFiles(session, "*.json"))
                    {
                        token.ThrowIfCancellationRequested();
                        if (!Digest(Path.GetFileNameWithoutExtension(path))) continue;
                        try
                        {
                            if (IsLink(path) || !File.Exists(Path.ChangeExtension(path, ".md"))) { skipped++; continue; }
                            Add(ReadExportedAt(path), index);
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
                        { skipped++; }
                    }
                }
            }
        }
        else
        {
            var path = Path.Combine(_memory, "data", "data", "coding_memory_cv.db");
            exists = File.Exists(path);
            if (exists)
            {
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                    { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 3 }.ToString());
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "SELECT 0, created_at FROM coding_memory_meta UNION ALL SELECT 1, created_at FROM working_fact WHERE status='active'";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    token.ThrowIfCancellationRequested();
                    Add(reader.IsDBNull(1) ? "" : reader.GetString(1), reader.GetInt32(0));
                }
            }
        }
        return new(series, Enumerable.Range(6, days).Select(i => new AuditDay(first.AddDays(i), buckets[i],
            buckets[(i - 6)..(i + 1)].Sum(counts => counts.Sum()) / 7d)).ToArray(), skipped, exists);
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static string ReadExportedAt(string path)
    {
        // The collector places exported_at in the header, before messages. Do not load transcript bodies for statistics.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> buffer = stackalloc byte[4096];
        var data = buffer[..stream.ReadAtLeast(buffer, buffer.Length, false)];
        if (data.StartsWith("\uFEFF"u8)) data = data[3..];
        var reader = new Utf8JsonReader(data, isFinalBlock: stream.Position == stream.Length, state: default);
        while (reader.Read())
            if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1)
            {
                if (reader.ValueTextEquals("sessions"u8)) break;
                if (reader.ValueTextEquals("exported_at"u8))
                    return reader.Read() && reader.TokenType == JsonTokenType.String ? reader.GetString() ?? "" : "";
            }
        return "";
    }
}
