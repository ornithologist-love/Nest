using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Heron.Plugins.SessionArchive;

internal sealed class MemoryQueryException(string message, string key = "") : Exception(message)
{
    public string Key { get; } = key;
}

internal sealed partial class ArchiveLibrary
{
    private const string Unavailable = "HY 记忆检索暂不可用，请稍后重试。";
    private const string UnavailableKey = "memory.unavailable";
    private static readonly SemaphoreSlim RecallSlots = new(2);
    private static readonly HashSet<string> MemorySources = ["heron-ai", "ksfai", "codex", "claude-code", "antigravity", "default"];
    private sealed record RecallHit(string id, string? summary, string? history, string? edits, string? source, string? session);
    private sealed record RecallResponse(RecallHit[]? hits, WriteReceipt? receipt);
    internal sealed record WriteReceipt(string status, string scene, string code, string request_id)
    {
        public string Label => status switch
        {
            "no_new_memory" => ArchiveText.Resolve("memory.receipt.noNew", "已处理，没有新增可召回记忆"),
            "retry_pending" => ArchiveText.Resolve("memory.receipt.retry", "写入失败，待重试"),
            "unconfirmed" => ArchiveText.Resolve("memory.receipt.unconfirmed", "写入未确认，不会盲目重试"),
            "stored" => ArchiveText.Resolve("memory.receipt.stored", "已写入记忆（尚未验证召回）"),
            "stored_not_recalled" => ArchiveText.Resolve("memory.receipt.storedNotRecalled", "已写入，本次未召回"),
            "different_scene" => ArchiveText.Resolve("memory.receipt.differentScene", "已写入其他场景"),
            "recalled" => ArchiveText.Resolve("memory.receipt.recalled", "已写入，本次已召回"),
            _ => ArchiveText.Resolve("memory.receipt.unknown", "写入状态未知")
        };
        public string Description => string.Join(" · ", new[] { Label, Clean(scene), Clean(code), Clean(request_id) }.Where(x => x.Length > 0));
    }

    private Dictionary<string, (string Root, string[] Sources)> ChatSessions(string? workspace)
    {
        var aliases = new WorkspaceAliases(OptionalObject(Path.Combine(_memory, "workspace-aliases.json")));
        var root = workspace == null ? null : aliases.Resolve(workspace);
        var sessions = new Dictionary<string, (string, string[])>(StringComparer.Ordinal);
        if (root == "") return sessions;
        var index = OptionalObject(Path.Combine(_archive, "index.json"))["sessions"] as JsonObject ?? [];
        foreach (var (key, value) in index)
        {
            if (!Digest(key) || value is not JsonObject row || !Digest(Text(row, "fingerprint")) ||
                row["automation"]?.GetValue<bool>() == true || !MemorySources.Contains(Text(row, "provider"))) continue;
            var project = row["workspace"];
            var roots = new[] { Text(project, "primary_root"), Text(row, "cwd") }
                .Concat((project?["roots"] as JsonArray ?? []).Select(n => n?.ToString() ?? ""))
                .Where(p => p.Length > 0).Select(aliases.Resolve).Distinct().ToArray();
            if (roots is not [var candidate] || candidate == "" || root != null && root != candidate) continue;
            var provider = Text(row, "provider");
            sessions.Add(key, (candidate, provider == "heron-ai" ? ["heron-ai", "ksfai"] : [provider]));
        }
        return sessions;
    }

    public string[] RecallWorkspaceRoots() => ChatSessions(null).Values.Select(item => item.Root).Distinct().Order().ToArray();
    public string? RecallWorkspaceFor(string key) => ChatSessions(null).TryGetValue(key, out var item) ? item.Root : null;

    private async Task<(List<Entry> Rows, WriteReceipt? Receipt)> SearchNativeAsync(List<Entry> entries, string? workspace,
        string query, string scene, string? history, string? source, bool strictScope, int limit, string? receiptSession, CancellationToken token)
    {
        var scoped = entries.ToDictionary(row => row.Key, StringComparer.Ordinal);
        var sessions = scene == "chat" || receiptSession != null ? await Task.Run(() => ChatSessions(workspace), token) : null;
        if (receiptSession != null && sessions?.ContainsKey(receiptSession) != true) receiptSession = null;
        if (scene == "chat" && sessions?.Count == 0) return ([], null);
        var response = await InvokeRecallAsync(new { query = Clean(query), workspace, limit, scene, history, source, strict_scope = strictScope,
            receipt_session = receiptSession, sessions = scene == "chat" ? sessions?.ToDictionary(p => p.Key, p => p.Value.Sources) : null,
            cards = entries.ToDictionary(c => c.Key, c => new { branch = c.Memory!.Branch, source = c.Memory.Provider }) }, token);
        var ranked = new List<Entry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var hit in response.hits ?? [])
        {
            if (string.IsNullOrEmpty(hit.id) || !seen.Add(hit.id)) continue;
            if (scene == "chat")
            {
                if (hit.session == null || sessions == null || !sessions.TryGetValue(hit.session, out var owners) ||
                    !owners.Sources.Contains(hit.source) || source != null && source != hit.source || string.IsNullOrWhiteSpace(hit.summary)) continue;
                var summary = Clip(Clean(hit.summary), 640);
                ranked.Add(new(hit.id, Clip(summary, 96), "个人偏好 / 对话事实", owners.Root, default, Body: summary,
                    Evidence: hit.session, Memory: new(owners.Root, 0, default, summary, "chat", Provider: hit.source!)));
            }
            else if (scoped.TryGetValue(hit.id, out var row))
            {
                var evolution = history != null && !string.IsNullOrWhiteSpace(hit.history) ? Clip(Clean(hit.history), 1000) : null;
                var edits = history == "edits" && !string.IsNullOrWhiteSpace(hit.edits) ? Clip(Clean(hit.edits), 1600) : null;
                ranked.Add(row with { Evolution = evolution, Edits = edits });
            }
            if (ranked.Count == limit) break;
        }
        return (ranked, response.receipt);
    }

    public async Task<object[]> RecallAsync(string workspace, string query, int limit, CancellationToken token,
        string scene = "coding", bool history = false, string? source = null, bool edits = false)
    {
        query = query.Trim();
        if (query.Length is 0 or > 256) throw new ArgumentException("Expected a short nonempty query.");
        if (scene is not ("coding" or "working" or "chat")) throw new ArgumentException("Expected coding, working or chat.");
        if (source != null && !MemorySources.Contains(source)) throw new ArgumentException("Unknown memory source.");
        if (!Path.IsPathFullyQualified(workspace)) return [];
        limit = Math.Clamp(limit, 1, 8);
        var cards = scene == "chat" ? [] : await Task.Run(() => Cards(token, workspace, summaryOnly: true, scene: scene).ToList(), token);
        if (scene != "chat" && cards.Count == 0) return [];
        var (ranked, _) = await SearchNativeAsync(cards, workspace, query, scene, edits && scene == "coding" ? "edits" : history ? "summary" : null,
            source, strictScope: true, limit, receiptSession: null, token);
        return ranked.Select(card => (object)new { id = card.Key, title = Clip(card.Title, 120),
            category = card.Source, summary = Clip(card.Memory!.Summary, 640), updated = card.Time, scene,
            source = card.Memory.Provider, branch = string.IsNullOrEmpty(card.Memory.Branch) ? null : card.Memory.Branch,
            branch_status = card.Memory.Branch.Length == 0 ? "unknown" : "recorded",
            history = card.Evolution, edit_history = card.Edits }).ToArray();
    }

    public async Task<Snapshot> SearchMemoriesAsync(List<Entry> entries, string? workspace, string query, CancellationToken token,
        string scene, string? history, string? receiptSession)
    {
        if (entries.Count == 0 && scene != "chat" && receiptSession == null) return new([], 0);
        var (rows, receipt) = await SearchNativeAsync(entries, workspace, Clip(query.Trim(), 256), scene, history, null,
            strictScope: workspace != null, limit: 50, receiptSession, token);
        return new(rows, 0, Summary: receipt?.Label ?? "", Details: receipt?.Description ?? "");
    }

    private static readonly Regex ReceiptCodePattern = new(@"^[A-Za-z0-9_-]{1,80}$", RegexOptions.CultureInvariant);

    public Task<WriteReceipt?> GetReceiptAsync(string archiveKey, CancellationToken token)
    {
        if (!Digest(archiveKey)) return Task.FromResult<WriteReceipt?>(null);
        return Task.Run(() => ReadReceipt(archiveKey, token), token);
    }

    private WriteReceipt? ReadReceipt(string archiveKey, CancellationToken token)
    {
        var dbPath = Path.Combine(_memory, "data", "data", "cache.db");
        if (!File.Exists(dbPath)) return null;
        try
        {
            token.ThrowIfCancellationRequested();
            var owners = ReadHyIdentityOwners();
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
            }.ToString());
            conn.Open();
            using (var check = conn.CreateCommand())
            {
                check.CommandText = "SELECT 1 FROM sqlite_master WHERE name='write_outcomes'";
                if (check.ExecuteScalar() is null) return null;
            }
            using var cmd = conn.CreateCommand();
            var placeholders = new string[owners.Length];
            for (var i = 0; i < owners.Length; i++)
            {
                placeholders[i] = $"$u{i}";
                cmd.Parameters.AddWithValue(placeholders[i], owners[i]);
            }
            cmd.Parameters.AddWithValue("$session", archiveKey);
            cmd.CommandText =
                $"SELECT request_id, status, result_json FROM write_outcomes WHERE session_id=$session " +
                $"AND user_id IN ({string.Join(",", placeholders)}) AND operation='add' " +
                "ORDER BY created_at DESC, rowid DESC LIMIT 1";
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            var requestId = reader.IsDBNull(0) ? "" : reader.GetString(0);
            var durable = reader.IsDBNull(1) ? null : reader.GetString(1);
            var payload = reader.IsDBNull(2) ? null : reader.GetString(2);
            return SummarizeReceipt(requestId, durable, payload);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException
            or InvalidDataException or JsonException or InvalidOperationException)
        {
            throw new MemoryQueryException(Unavailable, UnavailableKey);
        }
    }

    private string[] ReadHyIdentityOwners(string? directory = null)
    {
        var path = Path.Combine(directory ?? _memory, "hy-identity.json");
        if (!File.Exists(path))
            return [(Environment.GetEnvironmentVariable("USERNAME") ?? "user").ToLowerInvariant()];
        var doc = Json(path);
        if (doc.Count == 0)
            return [(Environment.GetEnvironmentVariable("USERNAME") ?? "user").ToLowerInvariant()];
        if (doc["user_id"] is not JsonValue userVal || !userVal.TryGetValue<string>(out var user) || string.IsNullOrWhiteSpace(user))
            throw new InvalidDataException("HY identity configuration is invalid");
        var owners = new List<string> { user };
        if (doc["legacy_user_ids"] is { } legacyNode)
        {
            if (legacyNode is not JsonArray legacy) throw new InvalidDataException("HY identity configuration is invalid");
            foreach (var item in legacy)
            {
                if (item is not JsonValue val || !val.TryGetValue<string>(out var id) || string.IsNullOrWhiteSpace(id))
                    throw new InvalidDataException("HY identity configuration is invalid");
                if (!owners.Contains(id, StringComparer.Ordinal)) owners.Add(id);
            }
        }
        return owners.ToArray();
    }

    internal static WriteReceipt SummarizeReceipt(string requestId, string? durable, string? payload)
    {
        JsonObject raw;
        try { raw = string.IsNullOrWhiteSpace(payload) ? [] : JsonNode.Parse(payload) as JsonObject ?? []; }
        catch (JsonException) { raw = []; }
        var scene = Text(raw, "variant");
        if (scene.Length == 0) scene = Text(raw, "scene");
        var hasIds = new[] { "fact_ids", "experience_ids", "memory_ids" }.Any(field =>
            raw[field] is JsonArray arr && arr.Any(item => item is JsonValue v && v.TryGetValue<string>(out _)));
        var rawCode = Text(raw, "agent_error_code");
        if (rawCode.Length == 0) rawCode = Text(raw, "error_code");
        var code = ReceiptCodePattern.IsMatch(rawCode) ? rawCode : "";
        var rollback = raw["l1_rollback"] as JsonObject;
        var isUnsafe = IsTruthy(raw["partial_agent_persist"])
            || IsTruthy(raw["l1_rollback_failed"])
            || (rollback?["retry_safe"] is JsonValue rs && rs.TryGetValue<bool>(out var retrySafe) && !retrySafe);
        var succeeded = raw["success"] is JsonValue sv && sv.TryGetValue<bool>(out var ok) && ok;
        string status;
        if (durable is not (null or "succeeded" or "failed") || isUnsafe
            || code is "write_outcome_unconfirmed" or "write_outcome_unknown" or "write_outcome_not_terminal")
            status = "unconfirmed";
        else if (durable == "failed" || !succeeded)
            status = "retry_pending";
        else if (hasIds)
            status = "stored";
        else
            status = "no_new_memory";
        return new WriteReceipt(status, scene, code, requestId);
    }

    private static bool IsTruthy(JsonNode? node) => node switch
    {
        null => false,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        JsonValue v when v.TryGetValue<long>(out var n) => n != 0,
        JsonValue v when v.TryGetValue<double>(out var d) => d != 0,
        JsonValue v when v.TryGetValue<string>(out var s) => s.Length > 0,
        JsonArray a => a.Count > 0,
        JsonObject o => o.Count > 0,
        _ => false
    };

    private static string Clip(string value, int length) => value.Length <= length ? value :
        value[..(length - (char.IsHighSurrogate(value[length - 1]) ? 1 : 0))] + "…";

    private async Task<RecallResponse> InvokeRecallAsync(object input, CancellationToken token)
    {
        var python = Path.Combine(_memory, ".venv", "Scripts", "python.exe");
        var worker = Path.Combine(Path.GetDirectoryName(typeof(ArchiveLibrary).Assembly.Location)!, "recall.py");
        if (!OperatingSystem.IsWindows() || !File.Exists(python) || !File.Exists(worker)) throw new MemoryQueryException(Unavailable, UnavailableKey);
        if (!await RecallSlots.WaitAsync(0, token)) throw new MemoryQueryException("HY 检索繁忙，请稍后重试。", "memory.busy");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            var start = new ProcessStartInfo(python) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(worker)! };
            foreach (var arg in new[] { "-I", "-B", worker, _memory }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new IOException();
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(budget.Token);
                var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, budget.Token);
                await process.StandardInput.WriteAsync(JsonSerializer.Serialize(input).AsMemory(), budget.Token);
                process.StandardInput.Close();
                await Task.WhenAll(process.WaitForExitAsync(budget.Token), output, errors);
                return process.ExitCode switch
                {
                    0 => JsonSerializer.Deserialize<RecallResponse>(await output) ?? throw new JsonException(),
                    3 => throw new MemoryQueryException("HY 正在写入，请稍后重试。", "memory.writing"),
                    4 => throw new MemoryQueryException("HY 检索超时，请稍后重试。", "memory.timeout"),
                    _ => throw new IOException()
                };
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new MemoryQueryException("HY 检索超时，请稍后重试。", "memory.timeout"); }
        catch (Exception e) when (e is IOException or InvalidOperationException or JsonException or System.ComponentModel.Win32Exception)
        { token.ThrowIfCancellationRequested(); throw new MemoryQueryException(Unavailable, UnavailableKey); }
        finally { RecallSlots.Release(); }
    }
}
