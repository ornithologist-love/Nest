using System.Text;

namespace Heron.Plugins.SessionArchive;

internal sealed record ToolFootprint(string Name, string Status = "");

// Compress the human-readable transcript without rewriting the structured archive or changing memory inputs.
internal static class ToolTranscript
{
    public static IEnumerable<Message> Compact(IEnumerable<Message> messages, CancellationToken token = default) =>
        CompactCore(messages, token, localize: false);

    public static IEnumerable<Message> CompactDisplay(IEnumerable<Message> messages, CancellationToken token = default) =>
        CompactCore(messages, token, localize: true);

    private static IEnumerable<Message> CompactCore(IEnumerable<Message> messages, CancellationToken token, bool localize)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        int total = 0, errors = 0;
        foreach (var message in messages)
        {
            token.ThrowIfCancellationRequested();
            if (message.Role == "tool")
            {
                var call = message.Tool ?? new ToolFootprint(message.Text);
                var name = (localize ? ArchiveLibrary.DisplayClean(call.Name) : ArchiveLibrary.Clean(call.Name)).ReplaceLineEndings(" ");
                if (name.Length == 0) continue;
                if (name.Length > 80) name = name[..(char.IsHighSurrogate(name[79]) ? 79 : 80)] + "…";
                if (!counts.TryAdd(name, 1)) counts[name]++;
                else order.Add(name);
                total++;
                if (Failed(call.Status)) errors++;
                continue;
            }
            if (total > 0) yield return Flush();
            yield return message;
        }
        if (total > 0) yield return Flush();

        Message Flush()
        {
            var line = new StringBuilder(localize
                ? ArchiveText.Format("library.tools.count", "工具调用 {0} 次", total)
                : $"工具调用 {total} 次");
            if (errors > 0) line.Append(localize
                ? ArchiveText.Format("library.tools.failed", "（失败 {0} 次）", errors)
                : $"（失败 {errors} 次）");
            const int shown = 8;
            line.Append(localize ? ArchiveText.Resolve("library.tools.colon", "：") : "：")
                .AppendJoin(" · ", order.Take(shown).Select(name =>
                    InlineCode(name) + (counts[name] > 1 ? $" ×{counts[name]}" : "")));
            if (order.Count > shown) line.Append(localize
                ? ArchiveText.Format("library.tools.more", " · 另 {0} 种", order.Count - shown)
                : $" · 另 {order.Count - shown} 种");
            counts.Clear(); order.Clear(); total = errors = 0;
            return new("tool", line.ToString());
        }
    }

    private static bool Failed(string status)
    {
        var value = status.Trim().ToLowerInvariant();
        return value is "failed" or "failure" or "error" or "errored" or "timeout" or "timed_out"
            || value.StartsWith("exit ", StringComparison.Ordinal) && int.TryParse(value[5..], out var code) && code != 0;
    }

    private static string InlineCode(string name)
    {
        int run = 0, longest = 0;
        foreach (char c in name) { run = c == '`' ? run + 1 : 0; longest = Math.Max(run, longest); }
        var fence = new string('`', longest + 1);
        var pad = longest == 0 ? "" : " ";
        return fence + pad + name + pad + fence;
    }
}
