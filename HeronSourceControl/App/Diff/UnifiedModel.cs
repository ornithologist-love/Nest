using System.Text;
using TextRange = GitDeck.Core.TextRange;

namespace GitDeck.Diff;

public sealed class UnifiedModel
{
    public enum RowKind
    {
        Context,
        Deleted,
        Added,
    }

    public readonly record struct Row(RowKind Kind, int? Old, int? New);

    public static readonly UnifiedModel Empty = new([], "", [], [], 0, 0);

    private UnifiedModel(List<Row> rows, string text, List<int> blockRows, List<TextRange> words, int maxOld, int maxNew)
    {
        Rows = rows;
        Text = text;
        BlockRows = blockRows;
        Words = words;
        MaxOld = maxOld;
        MaxNew = maxNew;
    }

    public IReadOnlyList<Row> Rows { get; }

    public string Text { get; }

    internal IReadOnlyList<TextRange> Words { get; }

    /// 每个变更块在统一视图中的第一行。
    public List<int> BlockRows { get; }

    public int MaxOld { get; }

    public int MaxNew { get; }

    public static UnifiedModel Build(string baseText, string newText, IReadOnlyList<DiffBlock> blocks)
    {
        var old = Lines(baseText);
        var revised = Lines(newText);
        var rows = new List<Row>(Math.Max(old.Count, revised.Count));
        var text = new StringBuilder(Math.Max(baseText.Length, newText.Length));
        var words = new List<TextRange>();
        var blockRows = new List<int>(blocks.Count);
        int oldPos = 0, newPos = 0;

        void Append(Row row, string source, Range range)
        {
            if (rows.Count > 0) text.Append('\n');
            rows.Add(row);
            text.Append(source.AsSpan()[range]);
        }

        void Context(int end)
        {
            while (oldPos < end && oldPos < old.Count && newPos < revised.Count)
            {
                Append(new(RowKind.Context, oldPos, newPos), newText, revised[newPos]);
                oldPos++;
                newPos++;
            }
        }

        // Inline ranges use UTF-16 offsets from their own document. Map each
        // line independently because CRLF and LF both become LF in this view.
        void Changes(bool deleted, int start, int count, IReadOnlyList<TextRange> spans)
        {
            var source = deleted ? baseText : newText;
            var lines = deleted ? old : revised;
            int cursor = 0;
            for (int i = start; i < start + count && i < lines.Count; i++)
            {
                var range = lines[i];
                var begin = range.Start.Value;
                var end = range.End.Value;
                int offset = text.Length + (rows.Count == 0 ? 0 : 1) - begin;
                Append(deleted ? new(RowKind.Deleted, i, null) : new(RowKind.Added, null, i), source, range);
                while (cursor < spans.Count && spans[cursor].End <= begin) cursor++;
                for (int k = cursor; k < spans.Count && spans[k].Start < end; k++)
                {
                    int a = Math.Max(begin, (int)spans[k].Start), b = Math.Min(end, (int)spans[k].End);
                    if (a < b) words.Add(new((uint)(a + offset), (uint)(b + offset)));
                }
            }
        }
        foreach (var block in blocks)
        {
            var c = block.Change;
            Context((int)c.BaseStart);
            blockRows.Add(rows.Count);
            Changes(true, (int)c.BaseStart, (int)c.BaseCount, block.BaseInline);
            Changes(false, (int)c.Start, (int)c.Count, block.Inline);
            oldPos = (int)(c.BaseStart + c.BaseCount);
            newPos = (int)(c.Start + c.Count);
        }
        Context(old.Count);
        return new UnifiedModel(rows, text.ToString(), blockRows, words, old.Count, revised.Count);
    }

    /// 新版本第 `line` 行在统一视图中的行。
    public int RowForNewLine(int line)
    {
        for (var i = 0; i < Rows.Count; i++) if (Rows[i].New == line) return i;
        return 0;
    }

    private static List<Range> Lines(string text)
    {
        var lines = new List<Range>();
        foreach (var range in TextLineRanges.SplitLines(text))
        {
            if (range.Start.Value == text.Length) break;
            int end = range.End.Value;
            if (end > range.Start.Value && text[end - 1] == '\r') end--;
            lines.Add(range.Start..end);
        }
        return lines;
    }
}
