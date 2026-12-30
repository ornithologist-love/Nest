using System.Globalization;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;

namespace GitDeck.Desktop;

// All gutter indices are zero-based, matching the Rust diff and blame models.
internal sealed partial class CodeView : Grid, IDisposable
{
    internal readonly TextCanvas Editor = new();
    internal readonly record struct Mark(LineChangeKind Kind, bool Excluded = false, bool Conflict = false);
    internal readonly Dictionary<int, Mark> Marks = [];
    internal readonly Dictionary<int, ReviewFinding> Findings = [];
    internal readonly List<GitDeck.Core.TextRange> Words = [];
    internal Func<int, string>? Number;
    internal Func<int, BlameCommit?>? Annotation;
    internal Action<int>? ClickLine;
    internal event Action? Scrolled;
    internal bool ShowBlame;
    internal string? UserEmail;
    internal bool Checkable;
    internal bool Tint;
    internal int CurrentLine => Editor.TextArea.Caret.Line - 1;
    internal double LineHeight => Math.Max(1, Editor.TextArea.TextView.DefaultLineHeight);
    internal double FirstLine => DocumentLineAt(Offset);
    internal string Text { get => Editor.Text; set => Editor.Text = value; }
    internal string? Language { get; }
    internal int Version { get; private set; }
    readonly MarginView gutter;
    readonly MapView map;
    readonly bool fullMap;
    readonly Colorizer colors;
    readonly TextBlock inline = Label("", Dim, 11);
    readonly Canvas overlay = new() { ClipToBounds = true };
    bool disposed;
    int highlightVersion = -1;
    readonly Dictionary<Color, IBrush> brushes = [];
    IBrush BrushFor(Color color) => brushes.TryGetValue(color, out var brush) ? brush :
        brushes[color] = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(color);

    internal CodeView(string path, string text, bool editable = false, bool mini = false)
    {
        fullMap = mini;
        ClipToBounds = true;
        Editor.Resources["BgSurfaceBrush"] = Base;
        Editor.Resources["TextDefaultBrush"] = Ink;
        Editor.Resources["NavSelectedBgBrush"] = Selection;
        Editor.IsReadOnly = !editable;
        Editor.ShowLineNumbers = false;
        Editor.Options.HighlightCurrentLine = editable;
        Editor.Options.AllowScrollBelowDocument = false;
        Editor.Options.EnableHyperlinks = false;
        Editor.Options.EnableEmailHyperlinks = false;
        Editor.Options.IndentationSize = 4;
        Editor.Padding = new Thickness(0);
        Editor.Text = text;
        Editor.Document.UndoStack.ClearAll();
        Language = TextSyntax.LanguageForPath(path);
        var view = Editor.TextArea.TextView;
        colors = new(this);
        view.LineTransformers.Add(colors);
        view.BackgroundRenderers.Add(new LineBackground(this));
        gutter = new MarginView(this);
        map = new MapView(this, mini);
        inline.FontStyle = FontStyle.Italic;
        overlay.Children.Add(inline);
        var body = new Grid { ClipToBounds = true, Children = { Editor, overlay } };
        ColumnDefinitions = new("Auto,*,Auto");
        Children.AddRange([gutter, body, map]);
        SetColumn(body, 1);
        SetColumn(map, 2);
        Editor.TemplateApplied += (_, e) => scroller = e.NameScope.Find<ScrollViewer>("PART_ScrollViewer");
        view.ScrollOffsetChanged += (_, _) => { RedrawGutter(); Scrolled?.Invoke(); };
        view.VisualLinesChanged += (_, _) => gutter.InvalidateVisual();
        view.SizeChanged += (_, _) => RedrawGutter();
        Editor.TextArea.Caret.PositionChanged += (_, _) => RedrawGutter();
        Editor.TextChanged += (_, _) => { Version++; ScheduleColor(); };
        EditorSettings.Changed += ApplyFont;
        ActualThemeVariantChanged += ThemeChanged;
        ApplyFont();
        Loaded += (_, _) => ScheduleColor();
        MenuFor(Editor, () =>
        [
            Item(Tr("menu.edit.undo"), () => Editor.Undo(), editable && Editor.CanUndo),
            Item(Tr("menu.edit.redo"), () => Editor.Redo(), editable && Editor.CanRedo),
            new Separator(),
            Item(Tr("menu.edit.cut"), Editor.Cut, editable),
            Item(Tr("menu.edit.copy"), Editor.Copy),
            Item(Tr("menu.edit.paste"), Editor.Paste, editable),
            Item(Tr("menu.edit.selectAll"), Editor.SelectAll),
            new Separator(),
            Item(Tr("menu.edit.find"), () => Find(false)),
            Item(Tr("menu.edit.replace"), () => Find(true), editable),
        ]);
    }

    internal void Find(bool replace)
    {
        // AvaloniaEdit creates its search panel in OnApplyTemplate. A shortcut can
        // arrive in the same dispatcher turn as selecting the editor tab.
        Editor.ApplyTemplate();
        var panel = Editor.SearchPanel;
        if (panel == null)
        {
            if (!disposed && !Editor.IsLoaded)
            {
                void OnLoaded(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
                {
                    Editor.Loaded -= OnLoaded;
                    if (!disposed) Find(replace);
                }
                Editor.Loaded += OnLoaded;
            }
            return;
        }
        panel.IsReplaceMode = replace && !Editor.IsReadOnly;
        if (Editor.SelectionLength > 0 && !Editor.SelectedText.Contains('\n')) panel.SearchPattern = Editor.SelectedText;
        panel.Open();
        panel.Reactivate();
    }
    internal void Reveal(int index)
    {
        int number = Math.Clamp(index + 1, 1, Editor.LineCount);
        Editor.CaretOffset = Editor.Document.GetLineByNumber(number).Offset;
        Editor.ScrollToLine(number);
    }
    internal void ScrollLine(double first) => ScrollTo(VisualTop(first));
    internal void Redraw()
    {
        Editor.TextArea.TextView.Redraw();
        map.RedrawMarks();
        RedrawGutter();
    }

    void RedrawGutter()
    {
        var digits = Editor.LineCount.ToString().Length;
        var characters = Number == null ? Math.Max(3, digits) : Math.Max(5, digits) * 2 + 3;
        gutter.Width = (ShowBlame ? 183 : 0) + (Checkable ? 18 : 0) +
            (Number == null ? 26 : 14) + characters * .62 * Editor.FontSize;
        gutter.InvalidateVisual();
        map.UpdateViewport();
        inline.IsVisible = false;
        if (!fullMap || !EditorSettings.InlineBlame || Annotation?.Invoke(CurrentLine) is not { } c) return;
        double y = (CurrentLine - FirstLine) * LineHeight;
        if (y + LineHeight < 0 || y > Bounds.Height) return;
        var line = Editor.Document.GetLineByNumber(CurrentLine + 1);
        if (line.Length > 400) return;
        double x = MeasureLine(Editor.Document.GetText(line).Replace("\t", "    "), Editor.FontFamily, Editor.FontSize, Ink).WidthIncludingTrailingWhitespace + 28 - Editor.HorizontalOffset;
        if (x > overlay.Bounds.Width - 52) return;
        inline.IsVisible = true;
        var author = UserEmail != null && UserEmail.Equals(c.AuthorEmail, StringComparison.OrdinalIgnoreCase) ? Tr("blame.inline.you") : c.AuthorName;
        inline.Text = c.IsUncommitted ? Tr("editor.notCommitted") : $"{author}   ·   {LogDates.Short(c.AuthorTime)}   ·   {c.Summary}";
        inline.MaxWidth = Math.Max(0, overlay.Bounds.Width - x - 16);
        ToolTip.SetTip(inline, $"{ShortId(c.Hash)}   {c.AuthorName}   <{c.AuthorEmail}>\n{c.Summary}");
        Canvas.SetLeft(inline, x);
        Canvas.SetTop(inline, y + Math.Max(0, (LineHeight - 16) * .5));
    }
    static FormattedText MeasureLine(string text, FontFamily family, double size, IBrush color) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(family), size, color);

    void ThemeChanged(object? sender, EventArgs args) => ApplyFont();
    FontFamily? fontOverride;
    internal void SetCodeFont(FontFamily font)
    {
        fontOverride = font;
        ApplyFont();
    }

    void ApplyFont()
    {
        gutter.ClearLabels();
        generator?.ClearLabels();
        Editor.FontFamily = fontOverride ?? EditorSettings.ResolveFont(EditorSettings.FontFamily);
        Editor.FontSize = EditorSettings.FontSize;
        Editor.Options.LineHeightFactor = EditorSettings.LineSpacing;
        Editor.Background = Background = Base;
        Editor.Foreground = Ink;
        Editor.TextArea.CaretBrush = Ink;
        Editor.TextArea.SelectionBrush = Selection;
        Editor.TextArea.TextView.CurrentLineBorder = null;
        Editor.TextArea.TextView.CurrentLineBackground = Tone("BgSurfaceSubtleBrush");
        map.Width = fullMap ? 72 : 11;
        map.IsVisible = Settings.GetBool(fullMap ? "minimap" : "overview", true);
        Redraw();
    }
    async void ScheduleColor()
    {
        // In a split diff the unified document can stay hidden for the entire
        // tab lifetime. Parse only editors that actually reach the screen.
        if (!IsLoaded || disposed || highlightVersion == Version) return;
        int version = Version;
        if (!Editor.IsReadOnly && version != 0) await Task.Delay(190);
        if (disposed || !IsLoaded || version != Version || highlightVersion == version) return;
        highlightVersion = version;
        var text = Text;
        var info = await Task.Run(() =>
        {
            SyntaxSpan[] tokens = Language == null ? [] : TextSyntax.Highlight(Language, text) ?? [];
            var stripes = fullMap ? MapView.Sample(text) : [];
            return (tokens, stripes);
        });
        if (disposed || version != Version) return;
        colors.Spans = info.tokens;
        map.Samples = info.stripes;
        Redraw();
    }
    public void Dispose()
    {
        disposed = true;
        ClearFoldings();
        EditorSettings.Changed -= ApplyFont;
        ActualThemeVariantChanged -= ThemeChanged;
    }

    sealed class Colorizer(CodeView owner) : DocumentColorizingTransformer
    {
        internal SyntaxSpan[] Spans = [];
        protected override void ColorizeLine(DocumentLine line)
        {
            if (owner.IsFolded(line.LineNumber - 1)) return;
            int start = line.Offset, end = line.EndOffset;
            if (start >= end) return;
            int low = 0, high = Spans.Length;
            while (low < high)
            {
                int mid = (low + high) / 2;
                if (Spans[mid].End <= start) low = mid + 1;
                else high = mid;
            }
            for (int i = low; i < Spans.Length && Spans[i].Start < end; i++)
            {
                var token = Spans[i];
                int a = Math.Max(start, (int)token.Start), b = Math.Min(end, (int)token.End);
                if (a >= b) continue;
                var brush = owner.BrushFor(SyntaxTheme.Token(token.Kind, Dark));
                ChangeLinePart(a, b, e => e.TextRunProperties.SetForegroundBrush(brush));
            }
            if (!owner.Marks.TryGetValue(line.LineNumber - 1, out var mark)) return;
            if (mark.Excluded)
            {
                ChangeLinePart(start, end, e => e.TextRunProperties.SetForegroundBrush(Dim));
                return;
            }
            var words = owner.Words;
            int left = 0, right = words.Count;
            while (left < right)
            {
                var mid = (left + right) / 2;
                if (words[mid].End <= start) left = mid + 1;
                else right = mid;
            }
            for (int i = left; i < words.Count && words[i].Start < end; i++)
            {
                int a = Math.Max(start, (int)words[i].Start), b = Math.Min(end, (int)words[i].End);
                if (a >= b) continue;
                var color = owner.BrushFor(DiffColors.Inline(mark.Kind, Dark));
                ChangeLinePart(a, b, e => e.TextRunProperties.SetBackgroundBrush(color));
            }
        }
    }
    sealed class LineBackground(CodeView owner) : IBackgroundRenderer
    {
        public KnownLayer Layer => KnownLayer.Background;
        public void Draw(TextView view, DrawingContext drawing)
        {
            if (!owner.Tint || !view.VisualLinesValid) return;
            foreach (var line in view.VisualLines)
            {
                int index = line.FirstDocumentLine.LineNumber - 1;
                if (owner.folds.TryGetValue(index, out var fold))
                {
                    owner.generator!.Draw(drawing, fold.Range.Count, line.VisualTop - view.ScrollOffset.Y, line.Height);
                    continue;
                }
                if (!owner.Marks.TryGetValue(index, out var mark)) continue;
                var color = mark.Conflict ? DiffColors.ConflictBlock(Dark) : DiffColors.Block(mark.Kind, Dark);
                var brush = owner.BrushFor(mark.Excluded ? Color.FromArgb(77, color.R, color.G, color.B) : color);
                drawing.FillRectangle(brush, new Rect(0, line.VisualTop - view.ScrollOffset.Y, view.Bounds.Width, line.Height));
            }
        }
    }

    sealed class MarginView : Control
    {
        readonly CodeView owner;
        readonly Dictionary<(string Label, bool Current), FormattedText> numbers = [];
        internal void ClearLabels() => numbers.Clear();

        internal MarginView(CodeView code)
        {
            owner = code;
            ClipToBounds = true;
            PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
                int index = Index(e.GetPosition(this).Y);
                if (index < 0 || index >= owner.Editor.LineCount) return;
                if (owner.TryExpand(index)) { e.Handled = true; return; }
                if (owner.ClickLine != null) owner.ClickLine(index);
                else owner.Reveal(index);
                e.Handled = true;
            };
            PointerMoved += (_, e) =>
            {
                int i = Index(e.GetPosition(this).Y);
                if (owner.Findings.TryGetValue(i, out var finding)) ToolTip.SetTip(this, finding.Title + "\n" + finding.Explanation);
                else if (owner.ShowBlame && owner.Annotation?.Invoke(i) is { } c)
                    ToolTip.SetTip(this, $"{ShortId(c.Hash)}   {c.AuthorName}\n{c.Summary}");
                else ToolTip.SetTip(this, null);
            };
        }
        int Index(double y) => (int)Math.Floor(owner.DocumentLineAt(owner.Offset + y));
        public override void Render(DrawingContext ctx)
        {
            ctx.FillRectangle(Base, new Rect(Bounds.Size));
            var view = owner.Editor.TextArea.TextView;
            if (!view.VisualLinesValid) return;
            var font = owner.Editor.FontFamily;
            double size = Math.Max(9, owner.Editor.FontSize - 1);
            foreach (var line in view.VisualLines)
            {
                var i = line.FirstDocumentLine.LineNumber - 1;
                double top = line.VisualTop - owner.Offset, height = line.Height;
                if (owner.ShowBlame && owner.Annotation?.Invoke(i) is { } c)
                {
                    string who = c.AuthorName.Length > 13 ? c.AuthorName[..13] + "…" : c.AuthorName;
                    var info = MeasureLine($"{ShortId(c.Hash)}  {who}", font, 11, Jade);
                    ctx.DrawText(info, new Point(5, top + (height - info.Height) / 2));
                }
                string label = owner.IsFolded(i) ? "…" : owner.Number?.Invoke(i) ?? (i + 1).ToString();
                bool current = i == owner.CurrentLine;
                if (!numbers.TryGetValue((label, current), out var number))
                {
                    if (numbers.Count >= 384) numbers.Clear();
                    numbers[(label, current)] = number = MeasureLine(label, font, size, current ? Ink : Dim);
                }
                ctx.DrawText(number, new Point(Bounds.Width - 12 - number.WidthIncludingTrailingWhitespace, top + (height - number.Height) / 2));
                if (owner.Marks.TryGetValue(i, out var mark))
                {
                    var brush = owner.BrushFor(mark.Conflict ? DiffColors.ConflictMarker(Dark) : DiffColors.Marker(mark.Kind, Dark));
                    ctx.FillRectangle(brush, new Rect(Bounds.Width - 6, top, 4, height));
                    if (owner.Checkable)
                    {
                        var y = top + (height - 12) * .5;
                        ctx.DrawRectangle(mark.Excluded ? Base : new SolidColorBrush(DiffColors.Accent), new Pen(Dim, .7),
                            new Rect(3, y, 12, 12));
                        if (!mark.Excluded)
                        {
                            var p = new Pen(OnAccent, 1.4);
                            ctx.DrawLine(p, new(5, y + 6), new(8, y + 9));
                            ctx.DrawLine(p, new(8, y + 9), new(13, y + 3));
                        }
                    }
                }
                if (owner.Findings.TryGetValue(i, out var marker))
                    ctx.DrawEllipse(marker.Severity == ReviewSeverity.Error ? Red : Yellow, null, new(8, top + height * .5), 4, 4);
            }
        }
    }
}
