using Avalonia.Interactivity;
using Avalonia.Media.TextFormatting;
using AvaloniaEdit.Rendering;

namespace GitDeck.Desktop;

internal sealed partial class CodeView
{
    ScrollViewer? scroller;
    TextView View => Editor.TextArea.TextView;
    internal double Offset => View.ScrollOffset.Y;
    internal double Viewport => scroller?.Viewport.Height ?? Bounds.Height;

    // Keep document coordinates throughout the diff. Folding only changes the
    // mapping to pixels, never the line numbers used by staging or navigation.
    internal double DocumentLineAt(double y)
    {
        if (y <= 0) return 0;
        if (y >= View.DocumentHeight) return Editor.LineCount;
        var line = View.GetDocumentLineByVisualTop(y);
        if (line == null) return 0;
        var within = (y - View.GetVisualTopByDocumentLine(line.LineNumber)) / LineHeight;
        return line.LineNumber - 1 + Math.Clamp(within, 0, .99999);
    }

    internal double VisualTop(double line)
    {
        if (line <= 0) return 0;
        if (line >= Editor.LineCount) return View.DocumentHeight;
        int index = (int)line;
        return View.GetVisualTopByDocumentLine(index + 1) + (line - index) * LineHeight;
    }

    void ScrollTo(double top)
    {
        if (scroller == null) return;
        top = Math.Clamp(top, 0, Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height));
        if (Math.Abs(top - scroller.Offset.Y) > .1) scroller.Offset = new(scroller.Offset.X, top);
    }

    internal readonly record struct Fold(int ID, int Start, int Count);
    readonly Dictionary<int, (Fold Range, CollapsedLineSection Section)> folds = [];
    int[] foldStarts = [];
    ContextGenerator? generator;
    Action<int>? expand;

    // Fold complete lines, so a lookup is needed only
    // at a line start, and equal-length runs can share a measured caption.
    sealed class ContextGenerator(CodeView owner) : VisualLineElementGenerator
    {
        readonly Dictionary<int, FormattedText> labels = [];
        internal void ClearLabels() => labels.Clear();

        public override int GetFirstInterestedOffset(int startOffset)
        {
            var first = CurrentContext.VisualLine.FirstDocumentLine;
            return first.Offset == startOffset && owner.IsFolded(first.LineNumber - 1) ? startOffset : -1;
        }

        public override VisualLineElement? ConstructElement(int offset)
        {
            var line = CurrentContext.VisualLine.FirstDocumentLine;
            if (!owner.folds.TryGetValue(line.LineNumber - 1, out var fold)) return null;
            return new ContextElement(fold.Section.End.EndOffset - offset);
        }

        public void Draw(DrawingContext context, int count, double y, double height)
        {
            if (!labels.TryGetValue(count, out var label))
            {
                if (labels.Count >= 128) labels.Clear();
                string title = T($"↕  展开 {count} 行未改动内容", $"↕  Show {count} unchanged lines");
                labels[count] = label = MeasureLine(title, owner.Editor.FontFamily, Math.Max(10, owner.Editor.FontSize - 1), Dim);
            }
            context.FillRectangle(Chrome, new Rect(0, y, owner.View.Bounds.Width, height));
            context.DrawText(label, new Point(8, y + (height - label.Height) / 2));
        }
    }

    // A normal space keeps the same metrics as the code. Paint the caption
    // separately, so fallback fonts cannot change the height tree on scroll.
    sealed class ContextElement(int length) : VisualLineElement(1, length)
    {
        public override TextRun CreateTextRun(int startVisualColumn, ITextRunConstructionContext context) =>
            new TextCharacters(" ", context.GlobalTextRunProperties);
    }

    internal void SetFoldings(IEnumerable<Fold> ranges, Action<int> onExpand)
    {
        if (generator == null)
        {
            generator = new ContextGenerator(this);
            View.ElementGenerators.Insert(0, generator);
            Editor.TextArea.Caret.PositionChanged += (_, _) =>
            {
                if (folds.Count == 0 || Editor.IsReadOnly && Editor.SearchPanel?.IsOpened != true) return;
                int hit = Array.BinarySearch(foldStarts, CurrentLine);
                if (hit < 0) hit = ~hit - 1;
                if (hit < 0 || !folds.TryGetValue(foldStarts[hit], out var fold) ||
                    CurrentLine >= fold.Range.Start + fold.Range.Count) return;
                if (TryExpand(fold.Range.Start))
                    Dispatcher.UIThread.Post(() => { if (!disposed) Editor.ScrollToLine(CurrentLine + 1); },
                        DispatcherPriority.Background);
            };
            Editor.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
            {
                if (folds.Count == 0 || !e.GetCurrentPoint(Editor).Properties.IsLeftButtonPressed) return;
                var point = e.GetPosition(View);
                if (new Rect(View.Bounds.Size).Contains(point) && TryExpand((int)DocumentLineAt(Offset + point.Y))) e.Handled = true;
            }, RoutingStrategies.Tunnel);
        }
        ClearFoldings();
        expand = onExpand;
        foreach (var range in ranges)
        {
            if (range.Start < 0 || range.Count < 2 || range.Start + range.Count > Editor.LineCount) continue;
            var second = Editor.Document.GetLineByNumber(range.Start + 2);
            var last = Editor.Document.GetLineByNumber(range.Start + range.Count);
            folds.Add(range.Start, (range, View.CollapseLines(second, last)));
        }
        foldStarts = [.. folds.Keys.Order()];
        View.Redraw();
        RedrawGutter();
    }

    internal void Unfold(int start)
    {
        if (!folds.Remove(start, out var fold)) return;
        fold.Section.Uncollapse();
        View.Redraw(Editor.Document.GetLineByNumber(start + 1));
        RedrawGutter();
    }

    internal void ClearFoldings()
    {
        if (folds.Count == 0) return;
        foreach (var fold in folds.Values) fold.Section.Uncollapse();
        folds.Clear();
        foldStarts = [];
        expand = null;
        View.Redraw();
        RedrawGutter();
    }

    bool IsFolded(int line) => folds.ContainsKey(line);

    bool TryExpand(int line)
    {
        if (!folds.TryGetValue(line, out var fold)) return false;
        expand?.Invoke(fold.Range.ID);
        return true;
    }
}
