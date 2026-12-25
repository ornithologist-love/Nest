using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace SkillsManager;

internal sealed class MarkdownLayout
{
    internal record TableRowSpec(int Start, int End, int[] Pipes);
    internal record TableSpec(int Start, int End, int ColumnCount, List<TableRowSpec> Rows);

    internal record Mark(int Start, int End, string? Replacement = null, int Heading = 0,
        bool Bold = false, bool Italic = false, bool Code = false, bool Link = false, bool Strike = false,
        bool Table = false, string? Language = null, bool CodeHeader = false, string? Image = null,
        bool TableHeader = false, bool Quote = false, bool HorizontalRule = false,
        bool FrontMatter = false, bool FrontMatterKey = false, bool FrontMatterLabel = false,
        int TableIndex = -1);

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().UseEmphasisExtras().Build();

    internal static int FrontMatterEnd(string text)
    {
        var offset = 0;
        string NextLine()
        {
            var end = text.IndexOf('\n', offset);
            if (end < 0) end = text.Length;
            var line = text[offset..end].Trim();
            offset = Math.Min(text.Length, end + 1);
            return line;
        }
        if (NextLine() != "---") return 0;
        while (offset < text.Length)
            if (NextLine() is "---" or "...") return offset;
        return 0;
    }

    internal static IReadOnlyList<Mark> Parse(string text) => ParseWithTables(text).Marks;

    internal static (IReadOnlyList<Mark> Marks, IReadOnlyList<TableSpec> Tables) ParseWithTables(string text)
    {
        List<Mark> marks = [];
        List<TableSpec> tables = [];
        var bodyStart = FrontMatterEnd(text);
        if (bodyStart > 0) ParseFrontMatter(bodyStart);
        var body = bodyStart > 0 ? text[bodyStart..] : text;
        var tree = Markdown.Parse(body, Pipeline);
        foreach (var block in tree) Visit(block);
        return (marks.OrderBy(mark => mark.Start).ToArray(), tables);

        void ParseFrontMatter(int endOffset)
        {
            var openEnd = LineEnd(0);
            Hide(0, openEnd, "YAML");
            marks.Add(new(0, openEnd, FrontMatterLabel: true));

            var closeLineStart = LineStart(endOffset > 0 && text[endOffset - 1] == '\n' ? endOffset - 1 : endOffset);
            if (closeLineStart > 0 && closeLineStart == endOffset)
                closeLineStart = LineStart(Math.Max(0, endOffset - 2));
            var closeLineEnd = Math.Min(endOffset, LineEnd(closeLineStart));

            var pos = openEnd;
            if (pos < endOffset && text[pos] == '\r') pos++;
            if (pos < endOffset && text[pos] == '\n') pos++;

            while (pos < closeLineStart)
            {
                var le = Math.Min(closeLineStart, LineEnd(pos));
                if (le > pos)
                {
                    marks.Add(new(pos, le, FrontMatter: true));
                    var lineSpan = text.AsSpan(pos, le - pos);
                    if (lineSpan.Length > 0 && !char.IsWhiteSpace(lineSpan[0]))
                    {
                        var colon = lineSpan.IndexOf(':');
                        if (colon > 0)
                            marks.Add(new(pos, pos + colon + 1, FrontMatterKey: true));
                    }
                }
                pos = le;
                if (pos < closeLineStart && text[pos] == '\r') pos++;
                if (pos < closeLineStart && text[pos] == '\n') pos++;
            }

            if (closeLineStart > openEnd && closeLineEnd > closeLineStart)
            {
                Hide(closeLineStart, closeLineEnd, "────────────────────────────────────────");
                marks.Add(new(closeLineStart, closeLineEnd, HorizontalRule: true));
            }
        }

        void Hide(int a, int b, string replacement = "\u200B")
        {
            if (a >= 0 && b > a && b <= text.Length && text.AsSpan(a, b - a).IndexOfAny('\r', '\n') < 0)
                marks.Add(new(a, b, replacement));
        }
        int LineEnd(int p) { while (p < text.Length && text[p] is not ('\r' or '\n')) p++; return p; }
        int LineStart(int p) { while (p > 0 && text[p - 1] is not ('\r' or '\n')) p--; return p; }
        void Visit(Block block)
        {
            var a = Math.Clamp(bodyStart + block.Span.Start, bodyStart, text.Length);
            var b = Math.Clamp(bodyStart + block.Span.End + 1, a, text.Length);
            switch (block)
            {
                case HeadingBlock heading:
                    marks.Add(new(a, b, Heading: heading.Level, Bold: true));
                    if (heading.Inline?.FirstChild is { } first && heading.Inline.LastChild is { } last)
                    {
                        if (!heading.IsSetext) Hide(a, bodyStart + first.Span.Start);
                        else { var marker = LineStart(b); if (marker > a) Hide(marker, b); }
                        if (!heading.IsSetext) Hide(bodyStart + last.Span.End + 1, b);
                    }
                    break;
                case ListItemBlock item:
                    var p = a;
                    while (p < b && char.IsAsciiDigit(text[p])) p++;
                    if (p < b && text[p] is '.' or ')' or '-' or '*' or '+')
                        Hide(a, p + 1, p == a ? "•" : text[a..p] + ".");
                    break;
                case QuoteBlock:
                    marks.Add(new(a, b, Quote: true));
                    for (var line = LineStart(a); line < b;)
                    {
                        var end = LineEnd(line);
                        var prefix = line;
                        while (prefix < end && text[prefix] is ' ' or '\t') prefix++;
                        if (prefix < end && text[prefix] == '>') Hide(prefix, prefix + 1, "▎");
                        line = end + 1;
                    }
                    break;
                case ThematicBreakBlock:
                    Hide(a, Math.Min(b, LineEnd(a)), "────────────────────────────────────────");
                    marks.Add(new(a, Math.Min(b, LineEnd(a)), HorizontalRule: true));
                    break;
                case CodeBlock code:
                    if (code.Lines.Count > 0)
                    {
                        var final = code.Lines.Lines[code.Lines.Count - 1].Slice;
                        b = Math.Clamp(Math.Max(b, bodyStart + final.End + 1), a, text.Length);
                    }
                    marks.Add(new(a, b, Code: true));
                    if (code is FencedCodeBlock fence)
                    {
                        Hide(a, Math.Min(b, LineEnd(a)), fence.Info is { Length: > 0 } info ? $"‹ {info} ›" : "‹ 代码 ›");
                        var openEnd = Math.Min(b, LineEnd(a));
                        marks.Add(new(a, openEnd, CodeHeader: true));
                        var bodyStart = openEnd;
                        if (bodyStart < b && text[bodyStart] == '\r') bodyStart++;
                        if (bodyStart < b && text[bodyStart] == '\n') bodyStart++;
                        var lastLine = LineStart(b);
                        var fenceCandidate = text.AsSpan(lastLine, b - lastLine).Trim();
                        var closed = lastLine >= bodyStart && fenceCandidate.Length >= fence.OpeningFencedCharCount;
                        foreach (var c in fenceCandidate) closed &= c == fence.FencedChar;
                        var bodyEnd = closed ? lastLine : b;
                        if (bodyEnd > bodyStart && !string.IsNullOrWhiteSpace(fence.Info))
                            marks.Add(new(bodyStart, bodyEnd, Language: fence.Info));
                        if (closed) Hide(bodyEnd, b);
                    }
                    break;
                case Table:
                    marks.Add(new(a, b, Table: true));
                    TableRows(a, b);
                    break;
            }
            if (block is LeafBlock { Inline: { } inline }) Inlines(inline);
            if (block is ContainerBlock container) foreach (var child in container) Visit(child);
        }
        void TableRows(int a, int b)
        {
            var rows = new List<TableRowSpec>();
            for (var start = LineStart(a); start < b;)
            {
                var end = Math.Min(LineEnd(start), b);
                var pipes = Enumerable.Range(start, end - start).Where(p => text[p] == '|' && (p == start || text[p - 1] != '\\')).ToArray();
                rows.Add(new TableRowSpec(start, end, pipes));
                start = end + 1;
                if (start < b && text[start] == '\n') start++;
            }
            if (rows.Count < 2) return;
            marks.Add(new(rows[0].Start, rows[0].End, TableHeader: true));
            var columns = rows[0].Pipes.Length - 1;
            if (columns <= 0 || rows.Any(r => r.Pipes.Length != columns + 1 ||
                text.AsSpan(r.Start, r.Pipes[0] - r.Start).Trim().Length > 0 ||
                text.AsSpan(r.Pipes[^1] + 1, r.End - r.Pipes[^1] - 1).Trim().Length > 0))
            {
                foreach (var row in rows) foreach (var pipe in row.Pipes) Hide(pipe, pipe + 1, "│");
                return;
            }
            var tableIndex = tables.Count;
            tables.Add(new TableSpec(a, b, columns, rows));
            // Project row 0 into a native Grid table element; rows 1..N are collapsed by RenderAsEdit.
            marks.Add(new(rows[0].Start, rows[0].End, Replacement: "\u200B", TableIndex: tableIndex));
        }
        void Inlines(ContainerInline container)
        {
            foreach (var inline in container)
            {
                var a = bodyStart + inline.Span.Start;
                var b = bodyStart + inline.Span.End + 1;
                if (a < bodyStart || b > text.Length || a >= b) continue;
                switch (inline)
                {
                    case EmphasisInline emphasis:
                        Hide(a, a + emphasis.DelimiterCount);
                        Hide(b - emphasis.DelimiterCount, b);
                        marks.Add(new(a, b, Bold: emphasis.DelimiterChar != '~' && emphasis.DelimiterCount >= 2,
                            Italic: emphasis.DelimiterChar != '~' && emphasis.DelimiterCount % 2 == 1, Strike: emphasis.DelimiterChar == '~'));
                        break;
                    case CodeInline code:
                        Hide(a, a + code.DelimiterCount);
                        Hide(b - code.DelimiterCount, b);
                        marks.Add(new(a, b, Code: true));
                        break;
                    case LinkInline { IsImage: true, Url: { Length: > 0 } url }:
                        if (text.AsSpan(a, b - a).IndexOfAny('\r', '\n') < 0)
                            marks.Add(new(a, b, Replacement: "［图片］", Image: url));
                        continue;
                    case LinkInline { FirstChild: { } first, LastChild: { } last }:
                        Hide(a, bodyStart + first.Span.Start);
                        Hide(bodyStart + last.Span.End + 1, b);
                        marks.Add(new(a, b, Link: true));
                        break;
                }
                if (inline is ContainerInline nested) Inlines(nested);
            }
        }
    }
}
