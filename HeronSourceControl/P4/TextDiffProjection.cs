using System.Text;

namespace HeronUAssetDiff;

internal enum TextDiffLineKind { Unchanged, Removed, Added }
internal readonly record struct TextDiffSpan(int Start, int Length);
internal sealed record TextDiffInlineSpans(TextDiffSpan[] Left, TextDiffSpan[] Right);

internal sealed record TextDiffLine(int SourceLine, string Text, TextDiffLineKind Kind,
    Lazy<TextDiffInlineSpans>? Inline = null)
{
    public IReadOnlyList<TextDiffSpan> Spans => Kind == TextDiffLineKind.Removed
        ? Inline?.Value.Left ?? [] : Inline?.Value.Right ?? [];
}

internal sealed record TextDiffRow(TextDiffLine? Left, TextDiffLine? Right, int HiddenLines = 0)
{
    public TextDiffLine? Unified => Right ?? Left;
}

internal enum TextDiffRunKind { Unchanged, Removed, Added, Paired, Folded }

// Source offsets are zero-based; -1 means that the run has no lines on that side.
internal readonly record struct TextDiffRun(int LeftStart, int RightStart, int Count, TextDiffRunKind Kind,
    int HiddenLines = 0);

internal sealed class TextDiffProjection
{
    private readonly string[] left;
    private readonly string[] right;
    private readonly Dictionary<int, Lazy<TextDiffInlineSpans>> leftInline;
    private readonly Dictionary<int, Lazy<TextDiffInlineSpans>> rightInline;
    private readonly IndexedRun[] runs;

    internal TextDiffProjection(string[] left, string[] right, Dictionary<int, Lazy<TextDiffInlineSpans>> leftInline,
        Dictionary<int, Lazy<TextDiffInlineSpans>> rightInline, List<TextDiffRun> sourceRuns,
        IReadOnlyList<int> changeRows, CancellationToken token)
    {
        this.left = left;
        this.right = right;
        this.leftInline = leftInline;
        this.rightInline = rightInline;
        ChangeRows = changeRows;
        runs = new IndexedRun[sourceRuns.Count];

        var index = default(IndexedRun);
        for (var i = 0; i < sourceRuns.Count; i++)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            var run = sourceRuns[i];
            index = new(run, index.End + run.Count,
                run.LeftStart < 0 ? index.LeftEnd : run.LeftStart + run.Count,
                run.RightStart < 0 ? index.RightEnd : run.RightStart + run.Count,
                index.Added + MarkedLines(run, TextDiffRunKind.Added),
                index.Removed + MarkedLines(run, TextDiffRunKind.Removed),
                index.Folded + MarkedLines(run, TextDiffRunKind.Folded));
            runs[i] = index;
        }
        RowCount = index.End;
    }

    public int RowCount { get; }
    public IReadOnlyList<int> ChangeRows { get; }

    public TextDiffRow GetRow(int row)
    {
        var index = RunAt(row);
        var run = runs[index].Run;
        var offset = row - (runs[index].End - run.Count);
        return new(MakeLine(run.LeftStart, offset, left, leftInline, TextDiffLineKind.Removed),
            MakeLine(run.RightStart, offset, right, rightInline, TextDiffLineKind.Added), run.HiddenLines);

        TextDiffLine? MakeLine(int start, int rowOffset, string[] lines, Dictionary<int, Lazy<TextDiffInlineSpans>> inline,
            TextDiffLineKind changedKind)
        {
            if (start < 0) return null;
            var sourceLine = start + rowOffset;
            return run.Kind == TextDiffRunKind.Unchanged
                ? new(sourceLine + 1, lines[sourceLine], TextDiffLineKind.Unchanged)
                : new(sourceLine + 1, lines[sourceLine], changedKind, inline.GetValueOrDefault(sourceLine));
        }
    }

    public string GetText(bool takeLeft, bool unified, CancellationToken token)
    {
        var text = new StringBuilder();
        var row = 0;
        foreach (var index in runs)
        {
            var run = index.Run;
            var useLeft = takeLeft || (unified && run.RightStart < 0);
            var lines = useLeft ? left : right;
            var start = useLeft ? run.LeftStart : run.RightStart;
            for (var offset = 0; offset < run.Count; offset++)
            {
                if ((row & 1023) == 0) token.ThrowIfCancellationRequested();
                if (row++ > 0) text.Append('\n');
                if (start >= 0) text.Append(lines[start + offset]);
            }
        }
        return text.ToString();
    }

    public int FindAnchorRow(int? leftLine, int? rightLine)
    {
        var low = 0;
        var high = runs.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (runs[middle].LeftEnd >= leftLine || runs[middle].RightEnd >= rightLine) high = middle;
            else low = middle + 1;
        }
        if (low == runs.Length) return RowCount - 1;

        var index = runs[low];
        var run = index.Run;
        var offset = Math.Min(Offset(leftLine, run.LeftStart), Offset(rightLine, run.RightStart));
        return index.End - run.Count + offset;

        int Offset(int? line, int start) => start >= 0 && line is int target && target <= start + run.Count
            ? Math.Max(0, target - start - 1) : run.Count;
    }

    public void FillMarks(bool[] added, bool[] removed, bool[] folded)
    {
        var previousEnd = 0;
        var previous = (Added: 0, Removed: 0, Folded: 0);
        for (var bucket = 0; bucket < added.Length; bucket++)
        {
            var end = (int)(((long)(bucket + 1) * RowCount + added.Length - 1) / added.Length);
            if (end == previousEnd) continue;

            var index = runs[RunAt(end - 1)];
            var tail = index.End - end;
            var current = (Added: index.Added - MarkedLines(index.Run, TextDiffRunKind.Added, tail),
                Removed: index.Removed - MarkedLines(index.Run, TextDiffRunKind.Removed, tail),
                Folded: index.Folded - MarkedLines(index.Run, TextDiffRunKind.Folded, tail));
            added[bucket] = current.Added > previous.Added;
            removed[bucket] = current.Removed > previous.Removed;
            folded[bucket] = current.Folded > previous.Folded;
            previousEnd = end;
            previous = current;
        }
    }

    private int RunAt(int row)
    {
        var low = 0;
        var high = runs.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (row < runs[middle].End) high = middle;
            else low = middle + 1;
        }
        return low;
    }

    private static int MarkedLines(TextDiffRun run, TextDiffRunKind kind, int? count = null) =>
        run.Kind == kind || (run.Kind == TextDiffRunKind.Paired && kind is TextDiffRunKind.Added or TextDiffRunKind.Removed)
            ? count ?? run.Count : 0;

    private readonly record struct IndexedRun(TextDiffRun Run, int End, int LeftEnd, int RightEnd,
        int Added, int Removed, int Folded);
}
