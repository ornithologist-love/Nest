using System.Text;

namespace SkillsManager;

internal enum DiffLineKind { Context, Added, Removed, Header }

internal sealed record DiffLine(DiffLineKind Kind, int? OldLine, int? NewLine, string Text);

internal static class TextDiff
{
    private const int MaxLinesForLcs = 2000;
    private const int ContextRadius = 3;

    internal static IReadOnlyList<DiffLine> Compute(string? oldText, string? newText)
    {
        var oldLines = SplitLines(oldText);
        var newLines = SplitLines(newText);

        if (oldLines.Length == 0 && newLines.Length == 0) return [];
        if (oldLines.Length == 0)
            return newLines.Select((line, idx) => new DiffLine(DiffLineKind.Added, null, idx + 1, line)).ToArray();
        if (newLines.Length == 0)
            return oldLines.Select((line, idx) => new DiffLine(DiffLineKind.Removed, idx + 1, null, line)).ToArray();

        // Trim common prefix and suffix to keep LCS fast even on large SKILL.md files.
        var prefix = 0;
        var minLen = Math.Min(oldLines.Length, newLines.Length);
        while (prefix < minLen && oldLines[prefix] == newLines[prefix]) prefix++;

        var suffix = 0;
        while (suffix < minLen - prefix && oldLines[oldLines.Length - 1 - suffix] == newLines[newLines.Length - 1 - suffix]) suffix++;

        var aCount = oldLines.Length - prefix - suffix;
        var bCount = newLines.Length - prefix - suffix;

        var raw = new List<DiffLine>(oldLines.Length + newLines.Length);
        for (var i = 0; i < prefix; i++)
            raw.Add(new(DiffLineKind.Context, i + 1, i + 1, oldLines[i]));

        if ((long)aCount * bCount > (long)MaxLinesForLcs * MaxLinesForLcs)
        {
            // Fallback for huge files: show removed block then added block.
            for (var i = 0; i < aCount; i++)
                raw.Add(new(DiffLineKind.Removed, prefix + i + 1, null, oldLines[prefix + i]));
            for (var j = 0; j < bCount; j++)
                raw.Add(new(DiffLineKind.Added, null, prefix + j + 1, newLines[prefix + j]));
        }
        else if (aCount > 0 || bCount > 0)
        {
            var dp = new int[aCount + 1, bCount + 1];
            for (var i = aCount - 1; i >= 0; i--)
            {
                for (var j = bCount - 1; j >= 0; j--)
                {
                    dp[i, j] = oldLines[prefix + i] == newLines[prefix + j]
                        ? dp[i + 1, j + 1] + 1
                        : Math.Max(dp[i + 1, j], dp[i, j + 1]);
                }
            }

            int ai = 0, bi = 0;
            while (ai < aCount && bi < bCount)
            {
                if (oldLines[prefix + ai] == newLines[prefix + bi])
                {
                    raw.Add(new(DiffLineKind.Context, prefix + ai + 1, prefix + bi + 1, oldLines[prefix + ai]));
                    ai++;
                    bi++;
                }
                else if (dp[ai + 1, bi] >= dp[ai, bi + 1])
                {
                    raw.Add(new(DiffLineKind.Removed, prefix + ai + 1, null, oldLines[prefix + ai]));
                    ai++;
                }
                else
                {
                    raw.Add(new(DiffLineKind.Added, null, prefix + bi + 1, newLines[prefix + bi]));
                    bi++;
                }
            }
            while (ai < aCount)
            {
                raw.Add(new(DiffLineKind.Removed, prefix + ai + 1, null, oldLines[prefix + ai]));
                ai++;
            }
            while (bi < bCount)
            {
                raw.Add(new(DiffLineKind.Added, null, prefix + bi + 1, newLines[prefix + bi]));
                bi++;
            }
        }

        for (var i = 0; i < suffix; i++)
        {
            var oIdx = oldLines.Length - suffix + i;
            var nIdx = newLines.Length - suffix + i;
            raw.Add(new(DiffLineKind.Context, oIdx + 1, nIdx + 1, oldLines[oIdx]));
        }

        // Collapse long unchanged spans into hunks.
        var keep = new bool[raw.Count];
        for (var i = 0; i < raw.Count; i++)
        {
            if (raw[i].Kind == DiffLineKind.Context) continue;
            var from = Math.Max(0, i - ContextRadius);
            var to = Math.Min(raw.Count - 1, i + ContextRadius);
            for (var k = from; k <= to; k++) keep[k] = true;
        }

        var result = new List<DiffLine>();
        var skipping = false;
        var skippedCount = 0;
        for (var i = 0; i < raw.Count; i++)
        {
            if (keep[i])
            {
                if (skipping && skippedCount > 0)
                {
                    result.Add(new(DiffLineKind.Header, null, null, Tr("diff.skipped", skippedCount)));
                    skipping = false;
                    skippedCount = 0;
                }
                result.Add(raw[i]);
            }
            else
            {
                skipping = true;
                skippedCount++;
            }
        }
        if (skipping && skippedCount > 0)
            result.Add(new(DiffLineKind.Header, null, null, Tr("diff.skipped", skippedCount)));

        return result;
    }

    internal static string? TryReadTextFile(string folder, string relativePath)
    {
        var full = Path.Combine(folder, relativePath);
        if (!File.Exists(full)) return null;
        SkillStore.CheckPath(full);
        var info = new FileInfo(full);
        if (info.Length > 512 * 1024) return Tr("diff.tooLarge", FormatSize(info.Length));
        var bytes = File.ReadAllBytes(full);
        if (bytes.Take(Math.Min(bytes.Length, 4096)).Any(b => b == 0))
            return Tr("diff.binary", FormatSize(info.Length));
        return Encoding.UTF8.GetString(bytes);
    }

    internal static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024.0):0.##} MB"
    };

    private static string[] SplitLines(string? text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        return text.Replace("\r\n", "\n").Split('\n');
    }
}
