using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Heron.Plugins.SessionArchive;

internal sealed partial class ArchiveLibrary
{
    private static readonly SemaphoreSlim RecallSlots = new(2);
    private sealed record RecallCandidate(string Key, string Title, string Category, string Summary, string Kind, DateTimeOffset Updated);

    // The native reader is the sole authority for workspace scope and the public response.
    // The worker sees only eligible cards and returns ranked IDs, never text or evidence.
    public async Task<object[]> RecallAsync(string workspace, string query, int limit, CancellationToken token)
    {
        query = query.Trim();
        if (query.Length is 0 or > 256) throw new ArgumentException("Expected a short nonempty query.");
        if (!Path.IsPathFullyQualified(workspace)) return [];
        limit = Math.Clamp(limit, 1, 8);
        var cards = await Task.Run(() => Cards(token, workspace, summaryOnly: true).Select(row =>
            new RecallCandidate(row.Key, row.Title, row.Source, row.Memory!.Summary, row.Memory.Kind, row.Time)).ToArray(), token);
        if (cards.Length == 0) return [];

        var scoped = cards.ToDictionary(card => card.Key, StringComparer.Ordinal);
        var ranks = await RankAsync(cards, query, limit, token);
        IEnumerable<RecallCandidate> ranked;
        if (ranks == null)
        {
            var words = Regex.Split(query, @"[\s,，。；;]+").Where(word => word.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(16).ToArray();
            int Score(RecallCandidate card)
            {
                int Weight(string value) => card.Title.Contains(value, StringComparison.OrdinalIgnoreCase) ? 4 :
                    card.Summary.Contains(value, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                return Weight(query) * 20 + words.Sum(Weight);
            }
            ranked = cards.Select(card => (card, score: Score(card))).Where(hit => hit.score > 0)
                .OrderByDescending(hit => hit.score).ThenByDescending(hit => hit.card.Updated)
                .ThenBy(hit => hit.card.Key, StringComparer.Ordinal).Select(hit => hit.card);
        }
        else ranked = ranks.Distinct(StringComparer.Ordinal).Where(scoped.ContainsKey).Select(id => scoped[id]);
        return ranked.Take(limit).Select(card => (object)new { id = card.Key, title = Clip(card.Title, 120),
            category = card.Category, summary = Clip(card.Summary, 640), updated = card.Updated }).ToArray();
    }

    private static string Clip(string value, int length) => value.Length <= length ? value :
        value[..(length - (char.IsHighSurrogate(value[length - 1]) ? 1 : 0))] + "…";

    private async Task<string[]?> RankAsync(RecallCandidate[] cards, string query, int limit, CancellationToken token)
    {
        var python = Path.Combine(_memory, ".venv", "Scripts", "python.exe");
        var worker = Path.Combine(Path.GetDirectoryName(typeof(ArchiveLibrary).Assembly.Location)!, "recall.py");
        if (!OperatingSystem.IsWindows() || !File.Exists(python) || !File.Exists(worker)) return null;
        if (!await RecallSlots.WaitAsync(0, token)) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(7));
        try
        {
            var start = new ProcessStartInfo(python) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(worker)! };
            foreach (var arg in new[] { "-I", "-B", worker, _memory }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start);
            if (process == null) return null;
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(budget.Token);
                var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, budget.Token);
                var request = JsonSerializer.Serialize(new { query = Clean(query), limit, cards = cards.Select(card => new
                {
                    id = card.Key, kind = card.Kind,
                    task = Clip(card.Title, 512), text = Clip(card.Summary, 8192), files = Array.Empty<string>()
                }) });
                await process.StandardInput.WriteAsync(request.AsMemory(), budget.Token);
                process.StandardInput.Close();
                await Task.WhenAll(process.WaitForExitAsync(budget.Token), output, errors);
                return process.ExitCode == 0 ? JsonSerializer.Deserialize<string[]>(await output) : null;
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (Exception e) when (e is IOException or InvalidOperationException or JsonException or System.ComponentModel.Win32Exception)
        { token.ThrowIfCancellationRequested(); return null; }
        finally { RecallSlots.Release(); }
    }
}
