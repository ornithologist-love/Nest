using System.Text;
using Markdig;
using Markdig.Extensions.AutoLinks;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace OpenMind.MindView;

internal static class TopicLinks
{
    private const string ProseSeparators = "，。；：！？、（）【】《》〈〉「」『』…“”‘’";
    private static readonly MarkdownPipeline Pipeline = CreatePipeline();

    internal sealed record Link(int SourceStart, int SourceLength, string Label, Uri Address);

    private static MarkdownPipeline CreatePipeline()
    {
        var options = new AutoLinkOptions { AllowDomainWithoutPeriod = true, UseHttpsForWWWLinks = true };
        options.ValidPreviousCharacters += ProseSeparators;
        return new MarkdownPipelineBuilder().UsePreciseSourceLocation().UseAutoLinks(options).Build();
    }

    public static IReadOnlyList<Link> Parse(string? source)
    {
        if (source is null || !(source.Contains("http", StringComparison.OrdinalIgnoreCase)
            || source.Contains("www.", StringComparison.OrdinalIgnoreCase))) return [];

        var links = new List<Link>();
        foreach (var leaf in Markdown.Parse(source, Pipeline).Descendants<LeafBlock>())
            Collect(leaf.Inline);
        return links;

        void Collect(ContainerInline? container)
        {
            for (var inline = container?.FirstChild; inline != null; inline = inline.NextSibling)
            {
                var span = inline.Span;
                if (span.Start < 0 || span.End >= source.Length || span.Length <= 0) continue;
                switch (inline)
                {
                    case LinkInline { IsImage: false, IsAutoLink: true }:
                        // Adjacent Chinese prose isn't part of a bare URL. Explicit links may contain this punctuation.
                        var length = source.AsSpan(span.Start, span.Length).IndexOfAny(ProseSeparators.AsSpan());
                        if (length < 0) length = span.Length;
                        var label = source.Substring(span.Start, length);
                        Add(span.Start, length, label, label.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
                            ? "https://" + label : label);
                        break;
                    case LinkInline { IsImage: false } link:
                        var text = new StringBuilder();
                        AppendLabel(text, link, source);
                        Add(span.Start, span.Length, text.ToString(), link.Url);
                        break;
                    case AutolinkInline auto:
                        Add(span.Start, span.Length, auto.Url, auto.Url);
                        break;
                    case ContainerInline nested when inline is not LinkInline:
                        Collect(nested);
                        break;
                }
            }
        }

        void Add(int start, int length, string? label, string? destination)
        {
            if (length == 0 || destination is null || destination.Any(ch => char.IsControl(ch) || ch == '\\')
                || !Uri.TryCreate(destination, UriKind.Absolute, out var address)
                || address.Scheme is not ("http" or "https") || address.Host.Length == 0) return;
            links.Add(new Link(start, length, string.IsNullOrWhiteSpace(label) ? destination : label, address));
        }
    }

    private static void AppendLabel(StringBuilder text, ContainerInline container, string source)
    {
        for (var inline = container.FirstChild; inline != null; inline = inline.NextSibling)
        {
            switch (inline)
            {
                case LiteralInline literal: text.Append(literal.Content.ToString()); break;
                case HtmlEntityInline entity: text.Append(entity.Transcoded.ToString()); break;
                case CodeInline code: text.Append(code.Content); break;
                case LineBreakInline: text.Append(' '); break;
                case ContainerInline nested: AppendLabel(text, nested, source); break;
                default:
                    if (inline.Span.Start >= 0 && inline.Span.End < source.Length && inline.Span.Length > 0)
                        text.Append(source, inline.Span.Start, inline.Span.Length);
                    break;
            }
        }
    }
}
