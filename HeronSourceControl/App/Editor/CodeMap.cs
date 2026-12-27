namespace GitDeck.Desktop;

internal sealed partial class CodeView
{
    internal Action<int>? NavigateMark;

    // The map is in source lines, including hidden context. Only the viewport
    // overlay moves on scroll. The sampled text and change marks stay retained.
    sealed class MapView : Grid
    {
        readonly CodeView owner;
        readonly bool full;
        readonly Surface marks, thumb;
        public (int Start, int Length)[] Samples = [];
        int[] markerLines = [];
        double grab, pressed, dragY;
        bool captured, dragging, frameQueued;

        sealed class Surface(Action<DrawingContext> paint) : Control
        {
            public override void Render(DrawingContext context) => paint(context);
        }

        internal MapView(CodeView code, bool mini)
        {
            owner = code;
            full = mini;
            ClipToBounds = true;
            Background = Brushes.Transparent;
            Cursor = new Cursor(StandardCursorType.Hand);
            Children.Add(marks = new Surface(DrawMarks));
            Children.Add(thumb = new Surface(DrawViewport));
            Tip(this, T("改动分布 · 蓝色修改，绿色新增，灰色删除\n点击跳转，拖动查看",
                "Blue: modified, green: added, gray: deleted\nClick to jump or drag to scroll"));
            PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || Scale <= 0) return;
                pressed = e.GetPosition(this).Y;
                var viewport = WindowRect();
                grab = pressed >= viewport.Top && pressed < viewport.Bottom ? pressed - viewport.Top : viewport.Height / 2;
                captured = true;
                dragging = false;
                e.Pointer.Capture(this);
                e.Handled = true;
            };
            PointerMoved += (_, e) =>
            {
                if (!captured || Scale <= 0) return;
                double y = e.GetPosition(this).Y;
                if (!dragging && Math.Abs(y - pressed) < 2) return;
                dragging = true;
                dragY = y;
                if (!frameQueued && TopLevel.GetTopLevel(this) is { } root)
                {
                    frameQueued = true;
                    root.RequestAnimationFrame(_ =>
                    {
                        frameQueued = false;
                        if (captured && dragging && Scale > 0) owner.ScrollLine((dragY - grab) / Scale);
                    });
                }
                e.Handled = true;
            };
            PointerReleased += (_, e) =>
            {
                if (!captured) return;
                captured = false;
                e.Pointer.Capture(null);
                if (Scale > 0)
                {
                    if (dragging) owner.ScrollLine((e.GetPosition(this).Y - grab) / Scale);
                    else Navigate(pressed);
                }
                e.Handled = true;
            };
            PointerCaptureLost += (_, _) => captured = false;
            SizeChanged += (_, _) => RedrawMarks();
        }

        public void RedrawMarks()
        {
            marks.InvalidateVisual();
            UpdateViewport();
        }
        public void UpdateViewport() => thumb.InvalidateVisual();

        double Scale => Math.Min(full ? 2 : 8, Bounds.Height / Math.Max(1, owner.Editor.LineCount));
        Rect WindowRect()
        {
            double scale = Scale, h = Bounds.Height;
            var start = owner.FirstLine;
            var end = owner.DocumentLineAt(owner.Offset + owner.Viewport);
            var height = Math.Clamp((end - start) * scale, Math.Min(6, h), h);
            return new(0, Math.Clamp(start * scale, 0, h - height), Bounds.Width, height);
        }

        void Navigate(double y)
        {
            // A thin mark is still easy to hit. Jump using its actual line
            // so folded context and sub-pixel marks do not skew the target.
            if (owner.NavigateMark is { } jump)
            {
                int pixel = (int)y;
                for (int d = 0; d <= 3; d++)
                {
                    if (pixel - d >= 0 && pixel - d < markerLines.Length && markerLines[pixel - d] >= 0)
                    { jump(markerLines[pixel - d]); return; }
                    if (pixel + d >= 0 && pixel + d < markerLines.Length && markerLines[pixel + d] >= 0)
                    { jump(markerLines[pixel + d]); return; }
                }
            }
            owner.ScrollTo(owner.VisualTop(y / Scale) - owner.Viewport / 2);
        }

        void DrawViewport(DrawingContext ctx)
        {
            if (Bounds.Height < 1 || Bounds.Width < 1 || owner.Viewport <= 0) return;
            var rect = WindowRect();
            if (owner.View.DocumentHeight <= owner.Viewport) return;
            var color = Tone("FgSecondaryBrush").Color;
            ctx.DrawRectangle(owner.BrushFor(Color.FromArgb(28, color.R, color.G, color.B)),
                new Pen(owner.BrushFor(Color.FromArgb(128, color.R, color.G, color.B)), 1), rect.Deflate(.5));
        }

        public static (int Start, int Length)[] Sample(string text)
        {
            var lines = new List<(int, int)>();
            foreach (var range in TextLineRanges.SplitLines(text))
            {
                var line = text.AsSpan()[range];
                var trim = line.TrimStart();
                lines.Add((line.Length - trim.Length, trim.TrimEnd().Length));
            }
            return lines.ToArray();
        }

        void DrawMarks(DrawingContext ctx)
        {
            var h = Bounds.Height;
            var w = Bounds.Width;
            ctx.FillRectangle(Base, new Rect(Bounds.Size));
            if (h < 1 || w < 1 || Scale <= 0) return;
            double scale = Scale;
            if (full)
            {
                int stride = Math.Max(1, (int)(1 / scale));
                var color = Tone("BorderStrongBrush");
                for (int i = 0; i < Samples.Length; i += stride)
                {
                    var (indent, length) = Samples[i];
                    if (length > 0) ctx.FillRectangle(color, new Rect(3 + indent * .62, i * scale, Math.Max(1, length * .64), Math.Max(.6, scale * .62)));
                }
            }

            // At most one band per display pixel, even on a generated file with
            // tens of thousands of changed lines. Give conflicts priority.
            var bands = new Mark?[(int)Math.Ceiling(h)];
            markerLines = new int[bands.Length];
            Array.Fill(markerLines, -1);
            foreach (var (index, mark) in owner.Marks)
            {
                int from = Math.Clamp((int)(index * scale), 0, bands.Length - 1);
                int to = Math.Min(bands.Length, Math.Max(from + 2, (int)Math.Ceiling((index + 1) * scale)));
                for (int i = from; i < to; i++)
                {
                    if (bands[i] is { Conflict: true }) continue;
                    bands[i] = mark with { Excluded = false };
                    markerLines[i] = index;
                }
            }
            for (int i = 0; i < bands.Length; i++)
            {
                if (bands[i] is not { } mark) continue;
                int start = i;
                while (i + 1 < bands.Length && bands[i + 1] == mark) i++;
                var color = mark.Conflict ? DiffColors.ConflictMarker(Dark) : DiffColors.Marker(mark.Kind, Dark);
                ctx.FillRectangle(owner.BrushFor(color), new Rect(0, start, full ? 3 : w, i - start + 1));
            }
            foreach (var index in owner.Findings.Keys) ctx.FillRectangle(Yellow, new Rect(0, index * scale, w, 2));
        }
    }
}
