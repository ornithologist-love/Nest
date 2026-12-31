using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace OpenMind.MindView.Controls;

internal static class TopicLabels
{
    private static readonly FontFamily EmojiFont = new("Segoe UI Emoji");

    public static TextBlock Emoji(string symbol, double size) => new()
    {
        Text = symbol, FontFamily = EmojiFont, FontSize = size,
        VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center,
        IsHitTestVisible = false
    };

    public static Border Badge(string label, MindMapColors colors)
    {
        var ink = colors.Tone(label switch
        {
            _ when label is "P1" || DefaultTitles.BadgeEquals(label, "紧急", "Urgent") => TopicTone.Red,
            _ when label is "P2" || DefaultTitles.BadgeEquals(label, "待确认", "Pending") => TopicTone.Orange,
            _ when label is "P3" || DefaultTitles.BadgeEquals(label, "进行中", "Doing") => TopicTone.Blue,
            _ when DefaultTitles.BadgeEquals(label, "已完成", "Done") => TopicTone.Green,
            _ when DefaultTitles.BadgeEquals(label, "重点", "Key") => TopicTone.Purple,
            _ when DefaultTitles.BadgeEquals(label, "待办", "To-do") || DefaultTitles.BadgeEquals(label, "搁置", "Parked") => TopicTone.Gray,
            _ => TopicTone.Teal
        });
        return new Border
        {
            Padding = new Thickness(6, 1), CornerRadius = new CornerRadius(5),
            VerticalAlignment = VerticalAlignment.Center, Background = ink.Fill,
            BorderBrush = ink.Edge, BorderThickness = new Thickness(1),
            IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = label, FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = ink.Text,
                MaxWidth = 150, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center
            }
        };
    }

    public static Control TitleRow(TopicStyle style, Control title, double fontSize, MindMapColors colors, bool outline = false)
    {
        var ids = style.Visual?.Markers?.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(id => id.StartsWith("tag-") || id.StartsWith("task-")).Take(8).ToArray() ?? [];
        if (style.Emoji is null && style.Badge is null && ids.Length == 0) return title;
        var emoji = style.Emoji is { } symbol ? Emoji(symbol, outline ? 14 : 17) : null;
        var badge = style.Badge is { } label ? Badge(label, colors) : null;
        if (ids.Length == 0) return new TitlePanel(title, emoji, badge);
        var icons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3,
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        var size = outline ? 13 : Math.Clamp(fontSize + 1, 12, 22);
        foreach (var id in ids) icons.Children.Add(new TopicMarker(id) { Width = size, Height = size });
        if (emoji != null) icons.Children.Add(emoji);
        return new TitlePanel(title, icons, badge);
    }

    // Give the title the full line width first, then check whether the badge fits on the same line. Use the same measurement for narrow outlines and long titles.
    private sealed class TitlePanel : Panel
    {
        private readonly Control _title;
        private readonly Control? _emoji;
        private readonly Border? _badge;
        private double _iconWidth;
        private double _lineHeight;
        private bool _wrapBadge;

        public TitlePanel(Control title, Control? emoji, Border? badge)
        {
            _title = title;
            _emoji = emoji;
            _badge = badge;
            if (emoji != null) Children.Add(emoji);
            Children.Add(title);
            if (badge != null) Children.Add(badge);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            _emoji?.Measure(availableSize);
            _iconWidth = _emoji == null ? 0 : _emoji.DesiredSize.Width + 4;
            var space = new Size(Math.Max(0, availableSize.Width - _iconWidth), availableSize.Height);
            _title.Measure(space);
            _badge?.Measure(space);
            var text = _title.DesiredSize;
            var tag = _badge?.DesiredSize ?? default;
            var gap = _badge == null ? 0 : 6;
            _wrapBadge = _badge != null && text.Width + gap + tag.Width > space.Width + 0.5;
            var lineWidth = _wrapBadge ? Math.Max(text.Width, tag.Width) : text.Width + gap + tag.Width;
            _lineHeight = Math.Max(text.Height, _emoji?.DesiredSize.Height ?? 0);
            if (!_wrapBadge) _lineHeight = Math.Max(_lineHeight, tag.Height);
            return new Size(_iconWidth + lineWidth, _lineHeight + (_wrapBadge ? tag.Height + 2 : 0));
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var tag = _badge?.DesiredSize ?? default;
            var beside = _badge != null && !_wrapBadge;
            var titleWidth = Math.Max(0, finalSize.Width - _iconWidth - (beside ? tag.Width + 6 : 0));
            _emoji?.Arrange(new Rect(0, 0, _iconWidth - 4, Math.Min(24, _lineHeight)));
            _title.Arrange(new Rect(_iconWidth, 0, titleWidth, _lineHeight));
            if (_badge != null)
            {
                var x = beside ? _iconWidth + titleWidth + 6 : _iconWidth;
                var y = beside ? (_lineHeight - tag.Height) / 2 : _lineHeight + 2;
                _badge.Arrange(new Rect(x, y, tag.Width, tag.Height));
            }
            return finalSize;
        }
    }
}
