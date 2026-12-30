using DiffPlex;

namespace HeronUAssetDiff;

internal sealed class TextDiffModel
{
    internal const int MaxCharacters = 8_000_000;
    private const int MaxLines = 100_000;
    private const int MaxExactRegion = 4_000;
    private const int MaxPairingLines = 24;
    private const int MaxSimilarityLength = 512;
    private const int MaxInlineLength = 2_048;
    private const int MaxInlinePairs = 400;
    private const int ContextLines = 3;

    private readonly string[] left;
    private readonly string[] right;
    private readonly AlignmentBlock[] blocks;
    private readonly Dictionary<int, int> pairs = [];
    private readonly Dictionary<int, Lazy<TextDiffInlineSpans>> leftInline = [];
    private readonly Dictionary<int, Lazy<TextDiffInlineSpans>> rightInline = [];

    private TextDiffModel(string[] left, string[] right, AlignmentBlock[] blocks, TextDiffStatistics statistics,
        string? formatDifference, string? coverageNote, CancellationToken token)
    {
        this.left = left;
        this.right = right;
        this.blocks = blocks;
        Statistics = statistics;
        FormatDifference = formatDifference;
        CoverageNote = coverageNote;

        var inlinePairs = 0;
        foreach (var block in blocks)
        {
            token.ThrowIfCancellationRequested();
            if (!block.Changed) continue;
            foreach (var (oldIndex, newIndex) in FindPairs(left, block.OldStart, block.OldCount, right, block.NewStart, block.NewCount))
            {
                var oldText = left[oldIndex];
                var newText = right[newIndex];
                if (++inlinePairs <= MaxInlinePairs && oldText.Length <= MaxInlineLength && newText.Length <= MaxInlineLength)
                {
                    var inline = new Lazy<TextDiffInlineSpans>(() => InlineSpans(oldText, newText));
                    leftInline.Add(oldIndex, inline);
                    rightInline.Add(newIndex, inline);
                }
                pairs.Add(oldIndex, newIndex);
            }
        }
    }

    public TextDiffStatistics Statistics { get; }
    public string? FormatDifference { get; }
    public string? CoverageNote { get; }

    public static TextDiffModel Build(TextComparisonDocument document, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var before = Source.Read(document.LeftText ?? "", token);
        var after = ReferenceEquals(document.LeftText, document.RightText)
            ? before : Source.Read(document.RightText ?? "", token);
        var blocks = new List<AlignmentBlock>();
        var statistics = AlignSources(before, after, AppendBlock, token, out var approximate);
        return new(before.Lines, after.Lines, blocks.ToArray(), statistics, FormatChanges(document, before, after),
            approximate ? Tr("diff.approxAlign") : null, token);

        void AppendBlock(AlignmentBlock block)
        {
            if (!block.Changed && blocks.Count > 0 && !blocks[^1].Changed)
            {
                var previous = blocks[^1];
                blocks[^1] = previous with { OldCount = previous.OldCount + block.OldCount, NewCount = previous.NewCount + block.NewCount };
                return;
            }
            blocks.Add(block);
        }
    }

    public static TextDiffStatistics CountChanges(string? left, string? right, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var before = Source.Read(left ?? "", token);
        var after = ReferenceEquals(left, right) ? before : Source.Read(right ?? "", token);
        return AlignSources(before, after, null, token, out _);
    }

    private static TextDiffStatistics AlignSources(Source before, Source after, Action<AlignmentBlock>? append,
        CancellationToken token, out bool approximate)
    {
        var added = 0;
        var removed = 0;
        var hunks = 0;
        var lastChanged = false;
        var usedApproximation = false;
        Align(0, before.Lines.Length, 0, after.Lines.Length, allowAnchors: true);
        token.ThrowIfCancellationRequested();
        approximate = usedApproximation;
        return new(hunks, added, removed);

        void Align(int oldStart, int oldEnd, int newStart, int newEnd, bool allowAnchors)
        {
            token.ThrowIfCancellationRequested();
            var commonStart = oldStart;
            while (oldStart < oldEnd && newStart < newEnd && before.Lines[oldStart] == after.Lines[newStart])
            {
                oldStart++;
                newStart++;
                if ((oldStart & 1023) == 0) token.ThrowIfCancellationRequested();
            }
            var prefix = oldStart - commonStart;
            AppendUnchanged(commonStart, newStart - prefix, prefix);

            var suffix = 0;
            while (oldEnd - suffix > oldStart && newEnd - suffix > newStart &&
                   before.Lines[oldEnd - suffix - 1] == after.Lines[newEnd - suffix - 1])
            {
                suffix++;
                if ((suffix & 1023) == 0) token.ThrowIfCancellationRequested();
            }

            var oldLength = oldEnd - oldStart - suffix;
            var newLength = newEnd - newStart - suffix;
            if (oldLength == 0 || newLength == 0)
            {
                AppendChange(oldStart, oldLength, newStart, newLength);
            }
            else if (oldLength + newLength <= MaxExactRegion)
            {
                AppendExact(oldStart, oldLength, newStart, newLength);
            }
            else
            {
                var anchors = allowAnchors
                    ? FindAnchors(before.Lines, oldStart, oldLength, after.Lines, newStart, newLength, token)
                    : Array.Empty<(int Old, int New)>();
                if (anchors.Length == 0)
                {
                    usedApproximation = true;
                    AppendChange(oldStart, oldLength, newStart, newLength);
                }
                else
                {
                    var nextOld = oldStart;
                    var nextNew = newStart;
                    foreach (var (oldIndex, newIndex) in anchors)
                    {
                        Align(nextOld, oldIndex, nextNew, newIndex, allowAnchors: false);
                        AppendUnchanged(oldIndex, newIndex, 1);
                        nextOld = oldIndex + 1;
                        nextNew = newIndex + 1;
                    }
                    Align(nextOld, oldStart + oldLength, nextNew, newStart + newLength, allowAnchors: false);
                }
            }

            AppendUnchanged(oldEnd - suffix, newEnd - suffix, suffix);
        }

        void AppendExact(int oldStart, int oldLength, int newStart, int newLength)
        {
            var chunker = new SourceChunker(before.Text, new(before.Lines, oldStart, oldLength),
                new(after.Lines, newStart, newLength));
            var result = Differ.Instance.CreateDiffs(before.Text, after.Text, false, false, chunker);
            token.ThrowIfCancellationRequested();
            var oldIndex = 0;
            var newIndex = 0;
            foreach (var block in result.DiffBlocks)
            {
                AppendUnchanged(oldStart + oldIndex, newStart + newIndex, block.DeleteStartA - oldIndex);
                AppendChange(oldStart + block.DeleteStartA, block.DeleteCountA,
                    newStart + block.InsertStartB, block.InsertCountB);
                oldIndex = block.DeleteStartA + block.DeleteCountA;
                newIndex = block.InsertStartB + block.InsertCountB;
            }
            AppendUnchanged(oldStart + oldIndex, newStart + newIndex, oldLength - oldIndex);
        }

        void AppendUnchanged(int oldStart, int newStart, int count)
        {
            if (count == 0) return;
            lastChanged = false;
            append?.Invoke(new(oldStart, count, newStart, count, false));
        }

        void AppendChange(int oldStart, int oldCount, int newStart, int newCount)
        {
            if (oldCount == 0 && newCount == 0) return;
            if (!lastChanged) hunks++;
            lastChanged = true;
            removed += oldCount;
            added += newCount;
            append?.Invoke(new(oldStart, oldCount, newStart, newCount, true));
        }
    }

    // Same adjacent-block grouping and order as Project(unified: true).
    internal IEnumerable<AlignmentBlock> ChangeBlocks()
    {
        for (var i = 0; i < blocks.Length; i++)
        {
            var first = blocks[i];
            if (!first.Changed) continue;
            yield return ReadChangeBlock(ref i);
        }
    }

    private AlignmentBlock ReadChangeBlock(ref int index)
    {
        var first = blocks[index];
        while (index + 1 < blocks.Length && blocks[index + 1].Changed) index++;
        var last = blocks[index];
        return new(first.OldStart, last.OldStart + last.OldCount - first.OldStart,
            first.NewStart, last.NewStart + last.NewCount - first.NewStart, true);
    }

    public TextDiffProjection Project(bool unified, bool hideUnchanged, CancellationToken token)
    {
        var runs = new List<TextDiffRun>();
        var changes = new List<int>();
        var rowCount = 0;
        for (var i = 0; i < blocks.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var block = blocks[i];
            if (block.Changed)
            {
                if (i == 0 || !blocks[i - 1].Changed) changes.Add(rowCount);
                if (unified)
                {
                    var change = ReadChangeBlock(ref i);
                    Add(change.OldStart, -1, change.OldCount, TextDiffRunKind.Removed);
                    Add(-1, change.NewStart, change.NewCount, TextDiffRunKind.Added);
                }
                else
                {
                    AddSplitChange(block);
                }
            }
            else if (hideUnchanged)
            {
                var keepFirst = i == blocks.Length - 1 || i > 0 ? ContextLines : 0;
                var keepLast = i == 0 || i < blocks.Length - 1 ? ContextLines : 0;
                var hidden = block.OldCount - keepFirst - keepLast;
                if (hidden >= 2)
                {
                    Add(block.OldStart, block.NewStart, keepFirst, TextDiffRunKind.Unchanged);
                    Add(-1, -1, 1, TextDiffRunKind.Folded, hidden);
                    var tail = keepFirst + hidden;
                    Add(block.OldStart + tail, block.NewStart + tail, keepLast, TextDiffRunKind.Unchanged);
                }
                else Add(block.OldStart, block.NewStart, block.OldCount, TextDiffRunKind.Unchanged);
            }
            else Add(block.OldStart, block.NewStart, block.OldCount, TextDiffRunKind.Unchanged);
        }
        return new(left, right, leftInline, rightInline, runs, changes, token);

        void Add(int oldStart, int newStart, int count, TextDiffRunKind kind, int hiddenLines = 0)
        {
            if (count == 0) return;
            runs.Add(new(oldStart, newStart, count, kind, hiddenLines));
            rowCount += count;
        }

        void AddSplitChange(AlignmentBlock block)
        {
            var oldIndex = block.OldStart;
            var newIndex = block.NewStart;
            if (block.OldCount <= MaxPairingLines && block.NewCount is > 0 and <= MaxPairingLines)
            {
                for (var pairedOld = block.OldStart; pairedOld < block.OldStart + block.OldCount; pairedOld++)
                {
                    if (!pairs.TryGetValue(pairedOld, out var pairedNew)) continue;
                    AddGaps(pairedOld, pairedNew);
                    Add(pairedOld, pairedNew, 1, TextDiffRunKind.Paired);
                    oldIndex = pairedOld + 1;
                    newIndex = pairedNew + 1;
                }
            }
            AddGaps(block.OldStart + block.OldCount, block.NewStart + block.NewCount);

            void AddGaps(int oldStop, int newStop)
            {
                Add(oldIndex, -1, oldStop - oldIndex, TextDiffRunKind.Removed);
                Add(-1, newIndex, newStop - newIndex, TextDiffRunKind.Added);
            }
        }
    }

    private static TextDiffInlineSpans InlineSpans(string before, string after)
    {
        var (left, right) = DiffInteraction.Inline(before, after);
        return new(ChangedSpans(left), ChangedSpans(right));

        static TextDiffSpan[] ChangedSpans(IReadOnlyList<InlinePart> parts)
        {
            var spans = new List<TextDiffSpan>();
            var offset = 0;
            foreach (var part in parts)
            {
                if (part.Changed && part.Text.Length > 0) spans.Add(new(offset, part.Text.Length));
                offset += part.Text.Length;
            }
            return spans.ToArray();
        }
    }

    internal readonly record struct AlignmentBlock(int OldStart, int OldCount, int NewStart, int NewCount, bool Changed);

    private static (int Old, int New)[] FindPairs(string[] oldLines, int oldStart, int oldLength,
        string[] newLines, int newStart, int newLength)
    {
        if (oldLength == 0 || newLength == 0 || oldLength > MaxPairingLines || newLength > MaxPairingLines) return [];

        var pairScores = new int[oldLength, newLength];
        var best = new int[oldLength + 1, newLength + 1];
        for (var i = oldLength - 1; i >= 0; i--)
        for (var j = newLength - 1; j >= 0; j--)
        {
            var similarity = LineSimilarity(oldLines[oldStart + i], newLines[newStart + j]);
            var score = similarity > 0 ? similarity : oldLength == newLength ? 1 : 0;
            pairScores[i, j] = score;
            best[i, j] = Math.Max(score + best[i + 1, j + 1], Math.Max(best[i + 1, j], best[i, j + 1]));
        }

        var pairs = new List<(int Old, int New)>();
        var oldIndex = 0;
        var newIndex = 0;
        while (oldIndex < oldLength && newIndex < newLength)
        {
            var score = pairScores[oldIndex, newIndex];
            if (score > 0 && best[oldIndex, newIndex] == score + best[oldIndex + 1, newIndex + 1])
                pairs.Add((oldStart + oldIndex++, newStart + newIndex++));
            else if (best[oldIndex + 1, newIndex] >= best[oldIndex, newIndex + 1]) oldIndex++;
            else newIndex++;
        }
        return pairs.ToArray();
    }

    private static int LineSimilarity(string oldLine, string newLine)
    {
        if (oldLine.Length > MaxSimilarityLength || newLine.Length > MaxSimilarityLength) return 0;
        var left = oldLine.AsSpan().Trim();
        var right = newLine.AsSpan().Trim();
        if (left.SequenceEqual(right)) return 100;
        var sharedLimit = Math.Min(left.Length, right.Length);
        var prefix = 0;
        while (prefix < sharedLimit && left[prefix] == right[prefix]) prefix++;
        var suffix = 0;
        while (suffix < sharedLimit - prefix && left[^(suffix + 1)] == right[^(suffix + 1)]) suffix++;
        var shared = prefix + suffix;
        var score = 200 * shared / (left.Length + right.Length);
        return shared >= 2 && score >= 30 ? score : 0;
    }

    private static (int Old, int New)[] FindAnchors(string[] oldLines, int oldStart, int oldLength,
        string[] newLines, int newStart, int newLength, CancellationToken cancellationToken)
    {
        var left = UniquePositions(oldLines, oldStart, oldLength);
        var right = UniquePositions(newLines, newStart, newLength);
        var candidates = new List<(int Old, int New)>();
        for (var i = oldStart; i < oldStart + oldLength; i++)
        {
            if ((i & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            var line = oldLines[i];
            if (left[line] == i && right.TryGetValue(line, out var other) && other >= 0) candidates.Add((i, other));
        }
        if (candidates.Count == 0) return [];

        // Keep the longest sequence of unique common lines in the same order on both sides.
        var tails = new int[candidates.Count];
        var predecessor = new int[candidates.Count];
        var length = 0;
        for (var i = 0; i < candidates.Count; i++)
        {
            if ((i & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            var low = 0;
            var high = length;
            while (low < high)
            {
                var center = (low + high) / 2;
                if (candidates[tails[center]].New < candidates[i].New) low = center + 1;
                else high = center;
            }
            predecessor[i] = low == 0 ? -1 : tails[low - 1];
            tails[low] = i;
            if (low == length) length++;
        }

        var result = new (int Old, int New)[length];
        var cursor = tails[length - 1];
        for (var i = length - 1; i >= 0; i--)
        {
            result[i] = candidates[cursor];
            cursor = predecessor[cursor];
        }
        return result;

        Dictionary<string, int> UniquePositions(string[] lines, int start, int count)
        {
            var positions = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = start; i < start + count; i++)
            {
                if ((i & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (!positions.TryAdd(lines[i], i)) positions[lines[i]] = -1;
            }
            return positions;
        }
    }

    // A host with its own diff engine still uses the same limits and format
    // notices. Do not allocate a second copy of every line for that path.
    internal static (string Before, string After, string? Format) ReadTextPair(
        TextComparisonDocument document, CancellationToken token)
    {
        var before = Source.Read(document.LeftText ?? "", token, split: false);
        var after = ReferenceEquals(document.LeftText, document.RightText)
            ? before : Source.Read(document.RightText ?? "", token, split: false);
        static string Normalize(Source side) => (side.Endings & LineEnding.Cr) == 0
            ? side.Text : side.Text.ReplaceLineEndings("\n");
        return (Normalize(before), Normalize(after), FormatChanges(document, before, after));
    }

    private static string? FormatChanges(TextComparisonDocument document, Source before, Source after)
    {
        if (document.LeftText == null || document.RightText == null) return null;
        var changes = new List<string>();
        if (document.LeftHasBom is { } oldBom && document.RightHasBom is { } newBom && oldBom != newBom)
            changes.Add(newBom ? Tr("diff.bomAdded") : Tr("diff.bomRemoved"));
        if (before.Endings != LineEnding.None && after.Endings != LineEnding.None && before.Endings != after.Endings)
            changes.Add(Tr("diff.lineEndingChanged", EndingName(before.Endings), EndingName(after.Endings)));
        else if (before.Endings == after.Endings && EndingName(before.Endings) == Tr("diff.mixedEndings") &&
                 before.LineEndings.Length == after.LineEndings.Length &&
                 !before.LineEndings.AsSpan().SequenceEqual(after.LineEndings))
            changes.Add(Tr("diff.mixedEndingsMoved"));
        if (before.FinalNewline != after.FinalNewline)
            changes.Add(after.FinalNewline ? Tr("diff.finalNewlineAdded") : Tr("diff.finalNewlineRemoved"));
        return changes.Count == 0 ? null : string.Join(" · ", changes);
    }

    private static string EndingName(LineEnding ending) => ending switch
    {
        LineEnding.Lf => "LF",
        LineEnding.Cr => "CR",
        LineEnding.CrLf => "CRLF",
        _ => Tr("diff.mixedEndings"),
    };

    [Flags]
    private enum LineEnding : byte { None = 0, Lf = 1, Cr = 2, CrLf = 4 }

    private sealed record Source(string Text, string[] Lines, LineEnding[] LineEndings, LineEnding Endings, bool FinalNewline)
    {
        public static Source Read(string text, CancellationToken cancellationToken, bool split = true)
        {
            if (text.Length > MaxCharacters) throw new InvalidDataException(Tr("diff.textTooManyChars"));
            var lines = new List<string>();
            var lineEndings = new List<LineEnding>();
            var endings = LineEnding.None;
            var start = 0;
            while (start < text.Length)
            {
                if ((lineEndings.Count & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (lineEndings.Count == MaxLines) throw new InvalidDataException(Tr("diff.textTooManyLines"));
                var length = text.AsSpan(start).IndexOfAny('\r', '\n');
                if (length < 0)
                {
                    if (split) lines.Add(text[start..]);
                    return new(text, lines.ToArray(), lineEndings.ToArray(), endings, false);
                }

                if (split) lines.Add(text.Substring(start, length));
                start += length;
                var ending = text[start++] == '\n' ? LineEnding.Lf : LineEnding.Cr;
                if (ending == LineEnding.Cr && start < text.Length && text[start] == '\n')
                {
                    ending = LineEnding.CrLf;
                    start++;
                }
                endings |= ending;
                lineEndings.Add(ending);
            }
            return new(text, lines.ToArray(), lineEndings.ToArray(), endings, text.Length != 0);
        }
    }

    private sealed class SourceChunker(string oldText, ArraySegment<string> before, ArraySegment<string> after) : IChunker
    {
        public IReadOnlyList<string> Chunk(string text) => ReferenceEquals(text, oldText) ? before : after;
    }
}
