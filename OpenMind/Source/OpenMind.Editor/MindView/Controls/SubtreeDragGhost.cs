using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace OpenMind.MindView.Controls;

/// <summary>A pointer-transparent copy of the branch, captured once when dragging starts.</summary>
internal sealed class SubtreeDragGhost : Control
{
    internal sealed record Topic(Rect Bounds, TextLayout Title, IBrush Fill, IBrush Accent, IImage? Picture = null);
    internal sealed record Edge(Geometry Path, IPen Pen);

    private IReadOnlyList<Topic> _topics = [];
    private IReadOnlyList<Edge> _edges = [];
    private Point _origin;
    private readonly TranslateTransform _translation = new();

    internal SubtreeDragGhost()
    {
        IsHitTestVisible = false;
        IsVisible = false;
        Opacity = 0.70;
        RenderTransform = _translation;
        ZIndex = 11;
    }

    internal void Begin(IReadOnlyList<Topic> topics, IReadOnlyList<Edge> edges, Point origin)
    {
        _topics = topics;
        _edges = edges;
        _origin = origin;
        IsVisible = topics.Count > 0;
        if (!IsVisible) return;
        // Canvas doesn't stretch its children; give the ghost real bounds for compositor culling.
        var bounds = topics.Select(t => t.Bounds).Aggregate((a, b) => a.Union(b));
        Width = Math.Max(1, bounds.Right - origin.X + 3);
        Height = Math.Max(1, bounds.Bottom - origin.Y + 3);
        InvalidateVisual();
    }

    internal void MoveTo(Point position)
    {
        _translation.X = position.X;
        _translation.Y = position.Y;
    }

    internal void Clear()
    {
        IsVisible = false;
        _topics = [];
        _edges = [];
    }

    internal static TextLayout Label(string label, Rect bounds, IBrush foreground, double fontSize, FontWeight weight)
    {
        var title = label.Length > 180 ? label[..180] + "…" : label;
        return new TextLayout(title, new Typeface(FontFamily.Default, weight: weight), fontSize, foreground,
            textWrapping: TextWrapping.Wrap, textTrimming: TextTrimming.CharacterEllipsis,
            maxWidth: Math.Max(1, bounds.Width - 14), maxHeight: Math.Max(fontSize, bounds.Height - 6), maxLines: 3);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        using var offset = context.PushTransform(Matrix.CreateTranslation(-_origin.X, -_origin.Y));
        foreach (var edge in _edges) context.DrawGeometry(null, edge.Pen, edge.Path);
        foreach (var topic in _topics)
        {
            var bounds = topic.Bounds;
            context.DrawRectangle(topic.Fill, new Pen(topic.Accent), bounds, 5, 5);
            if (bounds.Width <= 4 || bounds.Height <= 4) continue;
            using var clip = context.PushClip(bounds.Deflate(2));
            var titleY = bounds.Center.Y - topic.Title.Height / 2;
            if (topic.Picture is { Size.Width: > 0, Size.Height: > 0 } picture)
            {
                var scale = Math.Min(1, Math.Min((bounds.Width - 12) / picture.Size.Width,
                    (bounds.Height - topic.Title.Height - 12) / picture.Size.Height));
                if (scale > 0)
                {
                    var size = picture.Size * scale;
                    context.DrawImage(picture, new Rect(new Point(bounds.Center.X - size.Width / 2, bounds.Top + 5), size));
                    titleY = bounds.Bottom - topic.Title.Height - 4;
                }
            }
            topic.Title.Draw(context, new Point(bounds.X + 7, Math.Max(bounds.Y + 2, titleY)));
        }
    }
}
