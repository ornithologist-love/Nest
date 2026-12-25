using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using Heron.ClientControls.Text;

namespace SkillsManager;

/// <summary>Native Markdown projection on a single editable AvaloniaEdit document, including inline YAML front matter and editable Grid tables.</summary>
internal sealed class RenderAsEdit : UserControl
{
    private readonly SkillTextEditor editor;
    private readonly string folder;
    private readonly Dictionary<string, Avalonia.Media.Imaging.Bitmap?> pictures = new(StringComparer.Ordinal);
    private readonly List<CollapsedLineSection> collapsedTables = [];
    private IReadOnlyList<MarkdownLayout.Mark> styled = [];
    private MarkdownLayout.Mark[] replacements = [];
    private MarkdownCodeBlock[] snippets = [];
    private IReadOnlyList<MarkdownLayout.TableSpec> tableSpecs = [];
    private bool suppressChange;
    private double lastLayoutWidth;

    internal event Action<string>? DraftChanged;
    internal event Action? SaveRequested;
    internal event Action? FindRequested;
    internal event Action? Ready;
    internal event Action? StateChanged;

    internal bool IsReady => true;
    internal bool CanUndo => editor.CanUndo;
    internal bool CanRedo => editor.CanRedo;
    internal string FullText => editor.Text;

    internal RenderAsEdit(string text, string folder)
    {
        this.folder = folder;
        editor = new SkillTextEditor(text, readOnly: false, markdown: false)
        {
            ShowLineNumbers = false,
            FontFamily = SkillsTypography.Latin,
            FontSize = 14,
            WordWrap = true,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(18, 12, 18, 20)
        };
        editor.Options.EnableHyperlinks = false;
        editor.Options.EnableEmailHyperlinks = false;
        Avalonia.Automation.AutomationProperties.SetName(editor, "可编辑 Markdown 正文");
        Rebuild();
        var view = editor.TextArea.TextView;
        view.ElementGenerators.Add(new Markers(this));
        view.LineTransformers.Add(new Appearance(this));
        editor.TextChanged += (_, _) =>
        {
            Rebuild();
            ApplyTableCollapses();
            view.Redraw();
            if (!suppressChange)
            {
                DraftChanged?.Invoke(editor.Text);
                StateChanged?.Invoke();
            }
        };
        SizeChanged += (_, e) =>
        {
            if (tableSpecs.Count > 0 && Math.Abs(e.NewSize.Width - lastLayoutWidth) > 8)
            {
                lastLayoutWidth = e.NewSize.Width;
                view.Redraw();
            }
        };
        editor.AddHandler(KeyDownEvent, (_, args) =>
        {
            if ((args.KeyModifiers & KeyModifiers.Control) == 0) return;
            if (args.Key == Key.S)
            {
                args.Handled = true;
                SaveRequested?.Invoke();
            }
            else if (args.Key == Key.F)
            {
                args.Handled = true;
                FindRequested?.Invoke();
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        ActualThemeVariantChanged += (_, _) => view.Redraw();
        AttachedToVisualTree += (_, _) =>
        {
            lastLayoutWidth = Bounds.Width;
            ApplyTableCollapses();
            view.Redraw();
            Ready?.Invoke();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            ClearTableCollapses();
            foreach (var image in pictures.Values) image?.Dispose();
            pictures.Clear();
            foreach (var block in snippets) block.Dispose();
            snippets = [];
        };
        Content = editor;
    }

    internal Task<string> ReadAsync() => Task.FromResult(editor.Text);

    internal void SetFullText(string fullText)
    {
        suppressChange = true;
        try { if (editor.Text != fullText) editor.Text = fullText; }
        finally { suppressChange = false; }
        Rebuild();
        ApplyTableCollapses();
        editor.TextArea.TextView.Redraw();
        StateChanged?.Invoke();
    }

    internal void Undo() { if (editor.CanUndo) editor.Undo(); StateChanged?.Invoke(); }
    internal void Redo() { if (editor.CanRedo) editor.Redo(); StateChanged?.Invoke(); }
    internal void FocusEditor() => editor.Focus();

    internal IReadOnlyList<(int Offset, int Length)> FindAll(string query)
    {
        if (string.IsNullOrEmpty(query)) return [];
        var text = editor.Text;
        var results = new List<(int, int)>();
        var idx = 0;
        while ((idx = text.IndexOf(query, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            results.Add((idx, query.Length));
            idx += Math.Max(1, query.Length);
        }
        return results;
    }

    internal void HighlightMatch(int offset, int length)
    {
        if (offset < 0 || offset + length > editor.Document.TextLength) return;
        editor.Select(offset, length);
        var loc = editor.Document.GetLocation(offset);
        editor.ScrollTo(loc.Line, loc.Column);
    }

    private void CommitTableCell(int startOffset, int endOffset, string replacement)
    {
        var doc = editor.Document;
        if (startOffset < 0 || endOffset < startOffset || endOffset > doc.TextLength) return;
        doc.Replace(startOffset, endOffset - startOffset, replacement);
    }

    private void ClearTableCollapses()
    {
        foreach (var section in collapsedTables)
        {
            try { section.Uncollapse(); }
            catch { }
        }
        collapsedTables.Clear();
    }

    private void ApplyTableCollapses()
    {
        ClearTableCollapses();
        var doc = editor.Document;
        var view = editor.TextArea.TextView;
        if (doc is null || doc.TextLength == 0) return;

        foreach (var spec in tableSpecs)
        {
            if (spec.Rows.Count < 2) continue;
            var secondOffset = Math.Clamp(spec.Rows[1].Start, 0, doc.TextLength);
            var lastOffset = Math.Clamp(spec.Rows[^1].Start, 0, doc.TextLength);
            var startLine = doc.GetLineByOffset(secondOffset);
            var endLine = doc.GetLineByOffset(lastOffset);
            if (endLine.LineNumber >= startLine.LineNumber)
                collapsedTables.Add(view.CollapseLines(startLine, endLine));
        }
    }

    private void Rebuild()
    {
        var text = editor.Text;
        var (layout, specs) = MarkdownLayout.ParseWithTables(text);
        tableSpecs = specs;
        foreach (var block in snippets) block.Dispose();
        snippets = layout.Where(mark => mark.Language is not null)
            .Select(mark => MarkdownCodeBlock.Create(text, mark)).OfType<MarkdownCodeBlock>().ToArray();
        styled = layout.Where(mark => mark.Replacement is null).ToArray();
        var end = -1;
        replacements = layout.Where(mark => mark.Replacement is not null).Where(mark =>
        {
            if (mark.Start < end) return false;
            end = mark.End;
            return true;
        }).ToArray();
    }

    private MarkdownLayout.Mark? Marker(int at)
    {
        var lo = 0;
        var hi = replacements.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (replacements[mid].Start < at) lo = mid + 1; else hi = mid;
        }
        return lo < replacements.Length ? replacements[lo] : null;
    }

    private IBrush Brush(string key, IBrush fallback) => this.TryFindResource(key, ActualThemeVariant, out var resource)
        && resource is IBrush brush ? brush : fallback;

    private sealed class Markers(RenderAsEdit owner) : VisualLineElementGenerator
    {
        public override int GetFirstInterestedOffset(int startOffset) => owner.Marker(startOffset)?.Start ?? -1;
        public override VisualLineElement? ConstructElement(int offset)
        {
            var marker = owner.Marker(offset);
            if (marker is null || marker.Start != offset || marker.End > CurrentContext.VisualLine.LastDocumentLine.EndOffset) return null;
            if (marker.TableIndex >= 0 && marker.TableIndex < owner.tableSpecs.Count)
            {
                var width = owner.Bounds.Width > 120 ? owner.Bounds.Width : 760;
                var tableControl = MarkdownTableView.Build(
                    owner.editor.Text,
                    owner.tableSpecs[marker.TableIndex],
                    width,
                    owner.CommitTableCell);
                return new InlineObjectElement(marker.End - marker.Start, tableControl);
            }
            if (marker.Image is { } url)
            {
                if (!owner.pictures.TryGetValue(url, out var picture) && owner.pictures.Count < 24)
                    owner.pictures[url] = picture = SkillImage.Load(owner.folder, url);
                if (picture is not null)
                {
                    var width = owner.Bounds.Width > 120 ? Math.Min(560, owner.Bounds.Width - 68) : 420;
                    var image = new Image
                    {
                        Source = picture,
                        Width = Math.Max(140, width),
                        MaxHeight = 340,
                        Stretch = Stretch.Uniform,
                        IsHitTestVisible = false
                    };
                    Avalonia.Automation.AutomationProperties.SetName(image, url);
                    return new InlineObjectElement(marker.End - marker.Start, image);
                }
                return new FormattedTextElement("［图片未加载］", marker.End - marker.Start);
            }
            return new FormattedTextElement(marker.Replacement!, marker.End - marker.Start);
        }
    }

    private sealed class Appearance(RenderAsEdit owner) : DocumentColorizingTransformer
    {
        protected override void ColorizeLine(DocumentLine line)
        {
            foreach (var mark in owner.styled)
            {
                if (mark.Start >= line.EndOffset) break;
                var start = Math.Max(mark.Start, line.Offset);
                var end = Math.Min(mark.End, line.EndOffset);
                if (end <= start) continue;
                ChangeLinePart(start, end, element =>
                {
                    var props = element.TextRunProperties;
                    var font = props.Typeface;
                    if (mark.FrontMatterLabel)
                    {
                        props.SetFontRenderingEmSize(11.5);
                        props.SetTypeface(new Typeface(CodeFonts.Mono, FontStyle.Normal, FontWeight.SemiBold, font.Stretch));
                        props.SetForegroundBrush(owner.Brush("FgMetaBrush", Brushes.Gray));
                    }
                    if (mark.FrontMatter)
                    {
                        props.SetFontRenderingEmSize(12.5);
                        props.SetForegroundBrush(owner.Brush("FgSecondaryBrush", Brushes.Gray));
                        props.SetBackgroundBrush(owner.Brush("BgSurfaceSubtleBrush", Brushes.Transparent));
                    }
                    if (mark.FrontMatterKey)
                    {
                        props.SetFontRenderingEmSize(12.5);
                        props.SetTypeface(new Typeface(CodeFonts.Mono, FontStyle.Normal, FontWeight.SemiBold, font.Stretch));
                        props.SetForegroundBrush(owner.Brush("FgLinkBrush", Brushes.Teal));
                        props.SetBackgroundBrush(owner.Brush("BgSurfaceSubtleBrush", Brushes.Transparent));
                    }
                    if (mark.Heading > 0)
                    {
                        props.SetFontRenderingEmSize(mark.Heading switch { 1 => 24, 2 => 20, 3 => 17, _ => 15.5 });
                        props.SetForegroundBrush(owner.Brush("TextPrimaryBrush", Brushes.Black));
                    }
                    if (mark.Bold || mark.Italic || mark.Code || mark.CodeHeader)
                        props.SetTypeface(new Typeface(mark.Code ? CodeFonts.Mono : font.FontFamily,
                            mark.Italic ? FontStyle.Italic : font.Style,
                            mark.Bold || mark.CodeHeader ? FontWeight.SemiBold : font.Weight,
                            font.Stretch));
                    if (mark.Quote)
                        props.SetForegroundBrush(owner.Brush("FgSecondaryBrush", Brushes.Gray));
                    if (mark.HorizontalRule)
                        props.SetForegroundBrush(owner.Brush("DividerBrush", Brushes.Gray));
                    if (mark.CodeHeader)
                    {
                        props.SetForegroundBrush(owner.Brush("FgLinkBrush", Brushes.Teal));
                        props.SetFontRenderingEmSize(12);
                    }
                    if (mark.Code)
                        props.SetBackgroundBrush(owner.Brush("BgSurfaceSubtleBrush", Brushes.Transparent));
                    if (mark.Link)
                        props.SetForegroundBrush(owner.Brush("FgLinkBrush", Brushes.Teal));
                    if (mark.Link || mark.Strike)
                        props.SetTextDecorations(mark.Strike ? TextDecorations.Strikethrough : TextDecorations.Underline);
                });
            }

            // TextCanvas uses a system CJK override. Apply the bundled face last,
            // preserving heading weight and size already applied by the projection.
            var text = CurrentContext.Document.GetText(line);
            for (var i = 0; i < text.Length;)
            {
                if (!IsCjk(text[i])) { i++; continue; }
                var start = i++;
                while (i < text.Length && IsCjk(text[i])) i++;
                ChangeLinePart(line.Offset + start, line.Offset + i, element =>
                {
                    var props = element.TextRunProperties;
                    var font = props.Typeface;
                    props.SetTypeface(new Typeface(SkillsTypography.Chinese, font.Style, font.Weight, font.Stretch));
                });
            }

            foreach (var snippet in owner.snippets)
            {
                if (snippet.Start > line.Offset) break;
                if (snippet.End <= line.Offset) continue;
                foreach (var token in snippet.OnLine(line.Offset))
                {
                    var start = Math.Max(token.Start, line.Offset);
                    var end = Math.Min(token.End, line.EndOffset);
                    if (end > start) ChangeLinePart(start, end, element => element.TextRunProperties.SetForegroundBrush(
                        owner.Brush(token.Brush, owner.editor.Foreground ?? Brushes.Gray)));
                }
                break;
            }
        }

        private static bool IsCjk(char ch) => ch is >= '\u2E80' and <= '\u9FFF' or >= '\uF900' and <= '\uFAFF' or >= '\uFF00' and <= '\uFFEF';
    }
}
