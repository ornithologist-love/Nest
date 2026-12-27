using System.Globalization;
using System.Text.RegularExpressions;

namespace HeronUAssetDiff;

public sealed record TextDiffStatistics(int Changes, int AddedLines, int RemovedLines);

public sealed partial class P4ChangelistSource
{
    internal static bool HasSubmittedSummary(P4ChangelistAsset asset) =>
        asset.IsText && !asset.UsesLocalRight && asset.Left is { ShelvedChange: 0 } left &&
        asset.Right is { ShelvedChange: 0 } right && left.Revision == right.Revision - 1 &&
        StringComparer.Ordinal.Equals(left.DepotPath, right.DepotPath);

    internal async Task<IReadOnlyDictionary<string, TextDiffStatistics>> ReadSubmittedStatsAsync(
        P4ChangelistAsset asset, CancellationToken cancellationToken)
    {
        using var operation = BeginOperation(cancellationToken);
        var token = operation.Token;
        var result = await RunAsync(asset.WorkspaceDirectory,
            ["describe", "-ds", asset.Change.ToString(CultureInfo.InvariantCulture)], QueryTimeout, token,
            connection: asset.Connection).ConfigureAwait(false);
        ThrowIfFailed(result);
        return ParseSubmittedStats(result.Output, token);
    }

    internal static IReadOnlyDictionary<string, TextDiffStatistics> ParseSubmittedStats(string output, CancellationToken token)
    {
        var stats = new Dictionary<string, TextDiffStatistics>(StringComparer.Ordinal);
        using var lines = new StringReader(output);
        var inDifferences = false;
        string? spec = null;
        long hunks = 0, added = 0, removed = 0;
        var counts = 0;
        var valid = true;
        while (lines.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (!inDifferences)
            {
                inDifferences = line.TrimEnd() == "Differences ...";
                continue;
            }

            line = line.Trim();
            if (line.StartsWith("==== ", StringComparison.Ordinal))
            {
                FinishFile();
                var header = StatsFileHeader().Match(line);
                spec = header.Success && IsTextFileType(BaseFileType(header.Groups["type"].Value))
                    ? header.Groups["spec"].Value : null;
                hunks = added = removed = 0;
                counts = 0;
                valid = true;
                continue;
            }
            if (spec == null || line.Length == 0) continue;

            var count = StatsCount().Match(line);
            if (!count.Success ||
                !int.TryParse(count.Groups["chunks"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var chunks) ||
                !int.TryParse(count.Groups["first"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var first))
            {
                valid = false;
                continue;
            }
            hunks += chunks;
            switch (count.Groups["kind"].Value)
            {
                case "add" when !count.Groups["second"].Success:
                    valid &= (counts & 1) == 0;
                    counts |= 1;
                    added += first;
                    break;
                case "deleted" when !count.Groups["second"].Success:
                    valid &= (counts & 2) == 0;
                    counts |= 2;
                    removed += first;
                    break;
                case "changed" when int.TryParse(count.Groups["second"].ValueSpan, NumberStyles.None,
                    CultureInfo.InvariantCulture, out var second):
                    valid &= (counts & 4) == 0;
                    counts |= 4;
                    removed += first;
                    added += second;
                    break;
                default:
                    valid = false;
                    break;
            }
        }
        FinishFile();
        return stats;

        void FinishFile()
        {
            if (spec != null && valid && counts != 0 && hunks <= int.MaxValue &&
                added <= int.MaxValue && removed <= int.MaxValue)
                stats[spec] = new((int)hunks, (int)added, (int)removed);
        }
    }

    [GeneratedRegex(@"^==== (?<spec>//.+#[0-9]+) \((?<type>[^()]+)\) ====$", RegexOptions.CultureInvariant)]
    private static partial Regex StatsFileHeader();

    [GeneratedRegex(@"^(?<kind>add|deleted|changed)\s+(?<chunks>[0-9]+)\s+chunks?\s+(?<first>[0-9]+)(?:\s*/\s*(?<second>[0-9]+))?\s+lines?$",
        RegexOptions.CultureInvariant)]
    private static partial Regex StatsCount();
}
