using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Heron.ClientControls.Text;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace SkillsManager;

/// <summary>
/// Native sharp-corner Avalonia Grid table embedded directly inside RenderAsEdit.
/// Renders formatted Markdown cells (bold, italic, inline code, links) with crisp multi-line wrapping
/// and supports 1-click in-place editing that writes straight back to the underlying Markdown table row.
/// </summary>
internal static class MarkdownTableView
{
    private static readonly MarkdownPipeline InlinePipeline = new MarkdownPipelineBuilder().UseEmphasisExtras().Build();

    internal static Control Build(
        string documentText,
        MarkdownLayout.TableSpec spec,
        double viewportWidth,
        Action<int, int, string> commitCell)
    {
        var cols = spec.ColumnCount;
        var dataRows = new List<(int SourceRowIndex, MarkdownLayout.TableRowSpec Spec, string[] Cells, bool IsHeader)>();
        for (var r = 0; r < spec.Rows.Count; r++)
        {
            if (r == 1) continue; // separator row (| --- | --- |)
            var row = spec.Rows[r];
            var cells = new string[cols];
            for (var c = 0; c < cols; c++)
            {
                var a = row.Pipes[c] + 1;
                var b = row.Pipes[c + 1];
                cells[c] = b > a ? documentText[a..b].Trim() : "";
            }
            dataRows.Add((r, row, cells, r == 0));
        }

        // Compute smart proportional Star weights based on visible (syntax-stripped) text length.
        var weights = new double[cols];
        for (var c = 0; c < cols; c++)
        {
            double maxWeight = 6;
            foreach (var row in dataRows)
            {
                var visibleLen = VisibleWeight(row.Cells[c]);
                if (visibleLen > maxWeight) maxWeight = visibleLen;
            }
            // Clamp extreme ratios so short columns stay readable while long columns get room to wrap cleanly.
            weights[c] = Math.Clamp(Math.Sqrt(maxWeight) * 1.4 + maxWeight * 0.12, 1.2, 12.0);
        }

        var grid = new Grid();
        for (var c = 0; c < cols; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition(weights[c], GridUnitType.Star));
        for (var r = 0; r < dataRows.Count; r++)
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        var cellLaunchers = new List<Action>();

        for (var r = 0; r < dataRows.Count; r++)
        {
            var row = dataRows[r];
            var isHeader = row.IsHeader;
            var isLastRow = r == dataRows.Count - 1;

            for (var c = 0; c < cols; c++)
            {
                var isLastCol = c == cols - 1;
                var rawCell = row.Cells[c];
                var cellStart = row.Spec.Pipes[c] + 1;
                var cellEnd = row.Spec.Pipes[c + 1];
                var cellIndex = cellLaunchers.Count;

                var cellBorder = new Border
                {
                    Padding = new Thickness(9, isHeader ? 6 : 5),
                    BorderThickness = new Thickness(
                        0,
                        0,
                        isLastCol ? 0 : 1,
                        isLastRow ? 0 : (isHeader ? 1 : 1)),
                    CornerRadius = new CornerRadius(0),
                    Cursor = new Cursor(StandardCursorType.Ibeam)
                };

                if (isHeader)
                    cellBorder.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgHoverBrush"));
                else if (r % 2 == 0)
                    cellBorder.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgSurfaceSubtleBrush"));
                else
                    cellBorder.Background = Brushes.Transparent;

                cellBorder.Bind(Border.BorderBrushProperty, new DynamicResourceExtension(isHeader ? "BorderStrongBrush" : "DividerBrush"));

                var display = BuildFormattedText(rawCell, isHeader);
                cellBorder.Child = display;

                void BeginEdit()
                {
                    var editBox = new TextBox
                    {
                        Text = rawCell,
                        FontSize = 12.5,
                        FontWeight = isHeader ? FontWeight.SemiBold : FontWeight.Normal,
                        TextWrapping = TextWrapping.Wrap,
                        AcceptsReturn = false,
                        BorderThickness = new Thickness(1),
                        Padding = new Thickness(4, 2),
                        MinHeight = 22,
                        Height = double.NaN,
                        CornerRadius = new CornerRadius(0)
                    };
                    editBox.Classes.Add("multiline");
                    var finished = false;

                    void Finish(bool save, int moveDelta = 0)
                    {
                        if (finished) return;
                        finished = true;
                        var nextText = (editBox.Text ?? "").Replace("\r", " ").Replace("\n", " ").Replace("|", "\\|").Trim();
                        if (save && nextText != rawCell)
                        {
                            commitCell(cellStart, cellEnd, " " + nextText + " ");
                            return;
                        }
                        cellBorder.Child = display;
                        if (moveDelta != 0)
                        {
                            var nextIdx = cellIndex + moveDelta;
                            if (nextIdx >= 0 && nextIdx < cellLaunchers.Count)
                                cellLaunchers[nextIdx]();
                        }
                    }

                    editBox.KeyDown += (_, e) =>
                    {
                        if (e.Key == Key.Enter) { e.Handled = true; Finish(save: true); }
                        else if (e.Key == Key.Escape) { e.Handled = true; Finish(save: false); }
                        else if (e.Key == Key.Tab)
                        {
                            e.Handled = true;
                            var delta = (e.KeyModifiers & KeyModifiers.Shift) != 0 ? -1 : 1;
                            Finish(save: true, moveDelta: delta);
                        }
                    };
                    editBox.LostFocus += (_, _) => Finish(save: true);

                    cellBorder.Child = editBox;
                    editBox.Focus();
                    editBox.SelectAll();
                }

                cellLaunchers.Add(BeginEdit);
                cellBorder.PointerPressed += (_, e) =>
                {
                    if (e.GetCurrentPoint(cellBorder).Properties.IsLeftButtonPressed && cellBorder.Child == display)
                    {
                        e.Handled = true;
                        BeginEdit();
                    }
                };

                Grid.SetRow(cellBorder, r);
                Grid.SetColumn(cellBorder, c);
                grid.Children.Add(cellBorder);
            }
        }

        var width = Math.Max(320, viewportWidth - 40);
        var frame = new Border
        {
            Child = grid,
            Width = width,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(0),
            Margin = new Thickness(0, 4, 0, 6)
        };
        frame.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultBrush"));
        frame.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
        return frame;
    }

    private static TextBlock BuildFormattedText(string markdownCell, bool isHeader)
    {
        var tb = new TextBlock
        {
            FontSize = 12.5,
            LineHeight = 19,
            TextWrapping = TextWrapping.Wrap,
            FontWeight = isHeader ? FontWeight.SemiBold : FontWeight.Normal,
            VerticalAlignment = VerticalAlignment.Center
        };
        tb.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(isHeader ? "TextPrimaryBrush" : "FgDefaultBrush"));

        if (string.IsNullOrEmpty(markdownCell)) return tb;

        var doc = Markdown.Parse(markdownCell, InlinePipeline);
        if (doc.FirstOrDefault() is ParagraphBlock { Inline: { } root })
            AppendInlines(tb.Inlines!, root, isHeader, bold: isHeader, italic: false, strike: false);
        else
            tb.Text = markdownCell;

        return tb;
    }

    private static void AppendInlines(InlineCollection target, ContainerInline container, bool isHeader, bool bold, bool italic, bool strike)
    {
        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    var run = new Run(literal.Content.ToString())
                    {
                        FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
                        FontStyle = italic ? FontStyle.Italic : FontStyle.Normal
                    };
                    if (strike) run.TextDecorations = TextDecorations.Strikethrough;
                    target.Add(run);
                    break;
                case CodeInline code:
                    var codeRun = new Run(code.Content)
                    {
                        FontFamily = CodeFonts.Mono,
                        FontSize = 12
                    };
                    codeRun.Bind(TextElement.BackgroundProperty, new DynamicResourceExtension("BgSurfaceSubtleBrush"));
                    target.Add(codeRun);
                    break;
                case EmphasisInline emphasis:
                    var nextBold = bold || (emphasis.DelimiterChar != '~' && emphasis.DelimiterCount >= 2);
                    var nextItalic = italic || (emphasis.DelimiterChar != '~' && emphasis.DelimiterCount % 2 == 1);
                    var nextStrike = strike || emphasis.DelimiterChar == '~';
                    AppendInlines(target, emphasis, isHeader, nextBold, nextItalic, nextStrike);
                    break;
                case LinkInline { IsImage: false } link:
                    var linkSpan = new Span { TextDecorations = TextDecorations.Underline };
                    linkSpan.Bind(TextElement.ForegroundProperty, new DynamicResourceExtension("FgLinkBrush"));
                    AppendInlines(linkSpan.Inlines, link, isHeader, bold, italic, strike);
                    target.Add(linkSpan);
                    break;
                case LineBreakInline:
                    target.Add(new Run(" "));
                    break;
                case ContainerInline nested:
                    AppendInlines(target, nested, isHeader, bold, italic, strike);
                    break;
            }
        }
    }

    private static double VisibleWeight(string cell)
    {
        if (string.IsNullOrEmpty(cell)) return 0;
        var doc = Markdown.Parse(cell, InlinePipeline);
        var plain = ExtractPlain(doc);
        double w = 0;
        foreach (var ch in plain)
            w += ch is >= '\u2E80' and <= '\u9FFF' or >= '\uFF00' and <= '\uFFEF' ? 1.8 : 1.0;
        return w;
    }

    private static string ExtractPlain(MarkdownObject node)
    {
        var sb = new System.Text.StringBuilder();
        Walk(node);
        return sb.ToString();

        void Walk(MarkdownObject obj)
        {
            switch (obj)
            {
                case LiteralInline lit: sb.Append(lit.Content); break;
                case CodeInline code: sb.Append(code.Content); break;
                case ContainerInline ci: foreach (var c in ci) Walk(c); break;
                case LeafBlock { Inline: { } inline }: Walk(inline); break;
                case ContainerBlock cb: foreach (var c in cb) Walk(c); break;
            }
        }
    }
}
