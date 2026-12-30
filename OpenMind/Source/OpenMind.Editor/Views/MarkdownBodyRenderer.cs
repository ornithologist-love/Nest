using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using OpenMind.MindView;
using OpenMind.MindView.Controls;

namespace OpenMind.Views;

internal static class MarkdownBodyRenderer
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePreciseSourceLocation().UsePipeTables().DisableHtml().Build();

    internal static Control Render(string source, double fontSize, bool heading, Action<Uri> openLink)
    {
        var links = TopicLinks.Parse(source).ToLookup(link => link.SourceStart);
        var orderedLinks = links.SelectMany(group => group).ToArray();
        var panel = Blocks(Markdown.Parse(source, Pipeline), fontSize);
        return panel;

        StackPanel Blocks(ContainerBlock blocks, double size)
        {
            var output = new StackPanel { Spacing = 6 };
            foreach (var block in blocks) output.Children.Add(Block(block, size));
            return output;
        }

        Control Block(Block block, double size)
        {
            switch (block)
            {
                case HeadingBlock h:
                    return Text(h.Inline, Math.Max(size, size + 5 - h.Level), FontWeight.SemiBold);
                case ParagraphBlock p:
                    return Text(p.Inline, size, heading ? FontWeight.SemiBold : FontWeight.Normal);
                case CodeBlock code:
                    return Box(new SelectableTextBlock { Text = code.Lines.ToString(), FontFamily = FontFamily.Parse("Consolas, monospace"),
                        FontSize = size, TextWrapping = TextWrapping.Wrap }, fill: true);
                case QuoteBlock quote:
                    return Box(Blocks(quote, size), fill: false);
                case ListBlock list:
                    var rows = new StackPanel { Spacing = 3 };
                    var number = int.TryParse(list.OrderedStart, NumberStyles.None, CultureInfo.InvariantCulture, out var start) ? start : 1;
                    foreach (var item in list.OfType<ListItemBlock>())
                    {
                        var label = list.IsOrdered ? $"{number++}." : "•";
                        var body = Blocks(item, size);
                        Grid.SetColumn(body, 1);
                        rows.Children.Add(new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 6,
                            Children = { new TextBlock { Text = label, FontSize = size }, body } });
                    }
                    return rows;
                case Table table:
                    var grid = new Grid();
                    foreach (var (row, rowIndex) in table.OfType<TableRow>().Select((r, i) => (r, i)))
                    {
                        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                        foreach (var (cell, columnIndex) in row.OfType<TableCell>().Select((c, i) => (c, i)))
                        {
                            while (grid.ColumnDefinitions.Count <= columnIndex) grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
                            var border = Box(Blocks(cell, size), fill: row.IsHeader);
                            border.BorderThickness = new Thickness(0, 0, 1, 1);
                            Grid.SetRow(border, rowIndex);
                            Grid.SetColumn(border, columnIndex);
                            grid.Children.Add(border);
                        }
                    }
                    return grid;
                case ThematicBreakBlock:
                    return new Border { Height = 1, [!Border.BackgroundProperty] = new DynamicResourceExtension("BorderDefaultBrush") };
                case ContainerBlock nested:
                    return Blocks(nested, size);
                default:
                    return new TextBlock();
            }
        }

        Border Box(Control content, bool fill) => new()
        {
            Child = content, Padding = new Thickness(7, 4),
            BorderThickness = fill ? new Thickness(0) : new Thickness(2, 0, 0, 0),
            [!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderDefaultBrush"),
            [!Border.BackgroundProperty] = new DynamicResourceExtension(fill ? "BgSurfaceSubtleBrush" : "BgSurfaceBrush")
        };

        TextBlock Text(ContainerInline? inlines, double size, FontWeight weight)
        {
            var text = new TopicLinkPreview { FontSize = size, FontWeight = weight, TextWrapping = TextWrapping.Wrap };
            var content = new InlineCollection();
            var ranges = new List<(int Start, int End, Uri Address)>();
            var position = 0;
            Append(inlines, content);
            text.SetInlines(content, ranges);
            text.LinkClicked += openLink;
            return text;

            void AddText(InlineCollection output, string value, bool code = false)
            {
                if (value.Length == 0) return;
                var run = new Run(value);
                if (code) run.FontFamily = FontFamily.Parse("Consolas, monospace");
                output.Add(run);
                position += value.Length;
            }

            void Append(ContainerInline? parent, InlineCollection output)
            {
                for (var inline = parent?.FirstChild; inline != null; inline = inline.NextSibling)
                {
                    switch (inline)
                    {
                        case LinkInline { IsImage: true } image:
                            AddText(output, Tr("markdown.imageAlt")); Append(image, output); AddText(output, "]");
                            break;
                        case LinkInline or AutolinkInline when links[inline.Span.Start].FirstOrDefault() is { } link:
                            var start = position;
                            output.Add(new Run(link.Label) { TextDecorations = TextDecorations.Underline });
                            position += link.Label.Length;
                            ranges.Add((start, position, link.Address));
                            break;
                        case LiteralInline literal:
                            // The block pipeline leaves bare URLs in text; retain their trusted link ranges.
                            var plain = literal.Content.ToString();
                            var index = 0;
                            foreach (var bare in orderedLinks.Where(l => l.SourceStart >= literal.Span.Start && l.SourceStart + l.SourceLength <= literal.Span.End + 1))
                            {
                                var offset = bare.SourceStart - literal.Span.Start;
                                if (offset < index || offset + bare.SourceLength > plain.Length) continue;
                                AddText(output, plain[index..offset]);
                                output.Add(new Run(bare.Label) { TextDecorations = TextDecorations.Underline });
                                ranges.Add((position, position + bare.Label.Length, bare.Address));
                                position += bare.Label.Length;
                                index = offset + bare.SourceLength;
                            }
                            AddText(output, plain[index..]);
                            break;
                        case EmphasisInline emphasis:
                            var span = new Span();
                            if (emphasis.DelimiterCount == 2) span.FontWeight = FontWeight.Bold;
                            else span.FontStyle = FontStyle.Italic;
                            Append(emphasis, span.Inlines);
                            output.Add(span);
                            break;
                        case CodeInline code:
                            AddText(output, code.Content, code: true);
                            break;
                        case LineBreakInline { IsHard: true }:
                            output.Add(new LineBreak()); position++; break;
                        case LineBreakInline:
                            AddText(output, " "); break;
                        case HtmlEntityInline entity:
                            AddText(output, entity.Transcoded.ToString()); break;
                        case ContainerInline nested:
                            Append(nested, output); break;
                    }
                }
            }
        }
    }
}
