using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;

namespace HeronUAssetDiff;

internal sealed class TextDiffPane : Heron.ClientControls.Text.TextCanvas
{
    private readonly DiffMargin margin;
    private ScrollViewer? scrollViewer;
    private TextDiffProjection? projection;
    private bool unified;
    private bool oldSide;
    private int? currentRow;

    internal TextDiffPane()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Visible;
        margin = new DiffMargin(this);
        TextArea.LeftMargins.Insert(0, margin);
        TextArea.TextView.BackgroundRenderers.Add(new DiffBackground(this));
        ActualThemeVariantChanged += (_, _) => margin.InvalidateVisual();
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        scrollViewer = e.NameScope.Find<ScrollViewer>("PART_ScrollViewer");
    }

    internal double ContentVerticalOffset => TextArea.TextView.ScrollOffset.Y;

    // TextView.Bounds is the whole document because it lives in the ScrollViewer's content presenter,
    // so the viewport and content extents have to come from the ScrollViewer itself.
    internal double ScrollViewportHeight => scrollViewer?.Viewport.Height ?? 0;

    internal double ScrollExtentHeight => scrollViewer?.Extent.Height ?? 0;

    internal void SetTextFont(string name)
    {
        FontFamily = name == TextDiffView.DefaultTextFontName ? Heron.ClientControls.Text.CodeFonts.Mono : new FontFamily(name);
        margin.InvalidateVisual();
    }

    internal void SetVerticalOffset(double offset)
    {
        // AvaloniaEdit 12 leaves ScrollToVerticalOffset unimplemented.
        if (scrollViewer != null)
            scrollViewer.Offset = new Vector(scrollViewer.Offset.X, offset);
    }

    internal void SetDocument(TextDocument document, TextDiffProjection rows, bool singleColumn, bool left, string? name)
    {
        projection = rows;
        unified = singleColumn;
        oldSide = left;
        Document = document;
        SyntaxFileName = name;
        margin.InvalidateMeasure();
        margin.InvalidateVisual();
    }

    /// <summary>
    /// Highlights the row the last F7 jump landed on, so the gutter can lift its line number.
    /// </summary>
    internal void SetCurrentRow(int? row)
    {
        if (currentRow == row) return;
        currentRow = row;
        margin.InvalidateVisual();
    }

    internal void ReleaseDocument()
    {
        if (projection == null) return;
        projection = null;
        currentRow = null;
        Document = new TextDocument();
        margin.InvalidateVisual();
    }

    private TextDiffRow? GetRow(int documentLine) => projection is { } current && documentLine > 0 && documentLine <= current.RowCount
        ? current.GetRow(documentLine - 1) : null;

    private double GutterWidth => (unified ? 2 : 1) * DiffMargin.NumberWidth + DiffMargin.SymbolWidth;

    private TextDiffLine? GetLine(TextDiffRow? row) => unified ? row?.Unified : oldSide ? row?.Left : row?.Right;

    private IBrush ResourceBrush(string key, IBrush fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out var resource) && resource is IBrush brush ? brush : fallback;

    private sealed class DiffMargin(TextDiffPane owner) : AbstractMargin
    {
        internal const double NumberWidth = 44;
        internal const double SymbolWidth = 14;
        private const double StripeWidth = 1;
        private const double StripeGap = 1;

        protected override Size MeasureOverride(Size availableSize) =>
            new((owner.unified ? 2 : 1) * NumberWidth + SymbolWidth, 0);

        protected override void OnTextViewChanged(TextView oldTextView, TextView newTextView)
        {
            if (oldTextView != null)
            {
                oldTextView.VisualLinesChanged -= OnVisualLinesChanged;
                oldTextView.ScrollOffsetChanged -= OnVisualLinesChanged;
            }
            base.OnTextViewChanged(oldTextView, newTextView);
            if (newTextView != null)
            {
                newTextView.VisualLinesChanged += OnVisualLinesChanged;
                newTextView.ScrollOffsetChanged += OnVisualLinesChanged;
            }
        }

        private void OnVisualLinesChanged(object? sender, EventArgs e) => InvalidateVisual();

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            if (TextView is not { VisualLinesValid: true } view) return;
            // Line numbers stay a quiet reference; only the row F7 landed on steps forward.
            var color = owner.ResourceBrush("FgDisabledBrush", Brushes.Gray);
            var currentColor = owner.ResourceBrush("TextDefaultBrush", Brushes.White);
            var addColor = owner.ResourceBrush("TextSuccessBrush", Brushes.SeaGreen);
            var removeColor = owner.ResourceBrush("TextDangerBrush", Brushes.IndianRed);
            var typeface = new Typeface(owner.FontFamily);
            var columns = owner.unified ? 2 : 1;
            var symbolRight = columns * NumberWidth + SymbolWidth - 3;
            foreach (var visible in view.VisualLines)
            {
                var item = owner.GetRow(visible.FirstDocumentLine.LineNumber);
                if (item == null) continue;
                var top = visible.VisualTop - view.ScrollOffset.Y;
                var isCurrent = owner.currentRow == visible.FirstDocumentLine.LineNumber - 1;
                var numberBrush = isCurrent ? currentColor : color;
                if (item.HiddenLines > 0)
                {
                    // A folded region is not a source line, so the gutter shows an ellipsis instead of a number.
                    Draw("⋯", NumberWidth - StripeWidth - 4, color);
                    continue;
                }
                if (owner.unified)
                {
                    Draw(item.Left?.SourceLine.ToString(CultureInfo.InvariantCulture), NumberWidth - StripeWidth - 4, numberBrush);
                    Draw(item.Right?.SourceLine.ToString(CultureInfo.InvariantCulture), 2 * NumberWidth - StripeWidth - 4, numberBrush);
                }
                else
                {
                    Draw(owner.GetLine(item)?.SourceLine.ToString(CultureInfo.InvariantCulture), NumberWidth - StripeWidth - 4, numberBrush);
                }

                var change = owner.GetLine(item)?.Kind;
                if (change is TextDiffLineKind.Added or TextDiffLineKind.Removed)
                {
                    var brush = change == TextDiffLineKind.Added ? addColor : removeColor;
                    // The stripe hugs the line-number column and leaves a gap per row so runs do not fuse into a border.
                    var stripeTop = top + StripeGap;
                    var stripeHeight = Math.Max(1, visible.Height - StripeGap * 2);
                    context.FillRectangle(brush, new Rect(NumberWidth - StripeWidth, stripeTop, StripeWidth, stripeHeight));
                    Draw(change == TextDiffLineKind.Added ? "+" : "−", symbolRight, brush);
                }

                void Draw(string? text, double rightEdge, IBrush brush)
                {
                    if (text == null) return;
                    var formatted = new FormattedText(text, CultureInfo.InvariantCulture, Avalonia.Media.FlowDirection.LeftToRight, typeface, 11, brush);
                    context.DrawText(formatted, new Point(rightEdge - formatted.Width, top + (visible.Height - formatted.Height) / 2));
                }
            }
        }
    }

    private sealed class DiffBackground(TextDiffPane owner) : IBackgroundRenderer
    {
        private static readonly Typeface LabelTypeface = new(FontFamily.Default);

        public KnownLayer Layer => KnownLayer.Background;

        public void Draw(TextView view, DrawingContext context)
        {
            if (!view.VisualLinesValid) return;
            var addedColor = owner.ResourceBrush("TextSuccessBrush", Brushes.SeaGreen);
            var removedColor = owner.ResourceBrush("TextDangerBrush", Brushes.IndianRed);
            var secondary = owner.ResourceBrush("TextSecondaryBrush", Brushes.Gray);
            var separator = owner.ResourceBrush("BorderSubtleBrush", Brushes.Gray);
            // Dark surfaces swallow low alpha: keep whole-row tints visible while inline marks stay about twice as strong.
            var added = Tint(addedColor, 0.10);
            var removed = Tint(removedColor, 0.10);
            var addedInline = Tint(addedColor, 0.24);
            var removedInline = Tint(removedColor, 0.24);
            var gap = Tint(secondary, 0.08);
            var collapsed = Tint(secondary, 0.12);
            foreach (var visible in view.VisualLines)
            {
                var documentLine = visible.FirstDocumentLine;
                var row = owner.GetRow(documentLine.LineNumber);
                if (row == null) continue;
                var line = owner.GetLine(row);
                var top = visible.VisualTop - view.ScrollOffset.Y;
                var fill = line?.Kind switch
                {
                    TextDiffLineKind.Added => added,
                    TextDiffLineKind.Removed => removed,
                    _ when row.HiddenLines > 0 => collapsed,
                    _ when line == null => gap,
                    _ => null,
                };
                if (fill != null)
                    context.FillRectangle(fill, new Rect(0, top, view.Bounds.Width, visible.Height));
                if (row.HiddenLines > 0)
                {
                    // Rules above and below keep a folded region from reading as one more line of source.
                    context.FillRectangle(separator, new Rect(0, top, view.Bounds.Width, 1));
                    context.FillRectangle(separator, new Rect(0, top + visible.Height - 1, view.Bounds.Width, 1));
                    var label = new FormattedText(Tr("diff.hiddenUnchanged", row.HiddenLines), CultureInfo.InvariantCulture,
                        Avalonia.Media.FlowDirection.LeftToRight, LabelTypeface, 11, secondary);
                    context.DrawText(label, new Point(owner.GutterWidth + 8, top + (visible.Height - label.Height) / 2));
                    continue;
                }
                if (line == null) continue;
                var highlight = line.Kind == TextDiffLineKind.Removed ? removedInline : addedInline;
                foreach (var span in line.Spans)
                {
                    if (span.Start < 0 || span.Length <= 0 || span.Start >= documentLine.Length) continue;
                    var range = new SimpleSegment(documentLine.Offset + span.Start, Math.Min(span.Length, documentLine.Length - span.Start));
                    foreach (var rectangle in BackgroundGeometryBuilder.GetRectsForSegment(view, range, false))
                        context.FillRectangle(highlight, rectangle);
                }
            }
        }

        private static IBrush Tint(IBrush brush, double opacity) =>
            brush is ISolidColorBrush solid ? new SolidColorBrush(solid.Color, opacity) : brush;
    }
}
