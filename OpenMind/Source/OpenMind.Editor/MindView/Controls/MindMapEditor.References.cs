using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;

namespace OpenMind.MindView.Controls;

public partial class MindMapEditor
{
    internal event Func<MindMapNode, TopicReference, Task>? ReferenceOpened;
    internal event Action<MindMapNode>? ReferenceEditorRequested;
    private readonly Dictionary<MindMapNode, ReferenceSlot> _referenceActions = [];

    private sealed class ReferenceAction : Button
    {
        protected override Type StyleKeyOverride => typeof(Button);
    }

    private sealed record ReferenceSlot(Border Pill, StackPanel Items, TitleReferencePanel Host);

    private Control CreateTitleWithReferences(MindMapNode node, Control title, double lineHeight, bool centered)
    {
        var items = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        var pill = new Border
        {
            Child = items,
            IsVisible = false,
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(0.75),
            Padding = new Thickness(3, 1),
            VerticalAlignment = VerticalAlignment.Top
        };
        var host = new TitleReferencePanel(title, pill, lineHeight, centered);
        _referenceActions[node] = new ReferenceSlot(pill, items, host);
        UpdateReferenceActions(node);
        return host;
    }

    private void UpdateReferenceActions(MindMapNode node)
    {
        if (!_referenceActions.TryGetValue(node, out var slot)) return;
        slot.Items.Children.Clear();
        slot.Pill.IsVisible = !node.References.IsDefaultOrEmpty;
        if (!slot.Pill.IsVisible)
        {
            slot.Host.InvalidateMeasure();
            return;
        }

        var metrics = GetNodeMetrics(node);
        var (iconBrush, pillBg, pillBorder, hoverBrush, pressedBrush) = ResolveReferenceColors(metrics);
        slot.Pill.Background = pillBg;
        slot.Pill.BorderBrush = pillBorder;

        var visible = node.References.Length > 3 ? 2 : node.References.Length;
        foreach (var item in node.References.Take(visible))
        {
            var button = MakeAction(ReferenceIcon(item), ReferenceName(item));
            ToolTip.SetTip(button, $"{ReferenceName(item)}\n{item.Target}");
            button.Click += async (_, _) => { if (ReferenceOpened is { } open) await open(node, item); };
            slot.Items.Children.Add(button);
        }
        if (visible < node.References.Length)
        {
            var remaining = node.References.Skip(visible).ToArray();
            var more = MakeAction(Icon.MoreHorizontal, Tr("refs.more", remaining.Length));
            var menu = new MenuFlyout();
            foreach (var item in remaining)
            {
                var entry = new MenuItem { Header = ReferenceName(item), Icon = MakeIcon(ReferenceIcon(item), GetPrimaryTextBrush()), MaxWidth = 340 };
                ToolTip.SetTip(entry, item.Target);
                entry.Click += async (_, _) => { if (ReferenceOpened is { } open) await open(node, item); };
                menu.Items.Add(entry);
            }
            more.Flyout = menu;
            slot.Items.Children.Add(more);
        }

        slot.Host.InvalidateMeasure();

        ReferenceAction MakeAction(Icon icon, string label)
        {
            var button = new ReferenceAction
            {
                Content = MakeIcon(icon, iconBrush),
                Classes = { "mindMapRefAction" },
                Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
                Foreground = iconBrush,
                Resources =
                {
                    ["RefHoverBrush"] = hoverBrush,
                    ["RefPressedBrush"] = pressedBrush
                }
            };
            AutomationProperties.SetName(button, label);
            ToolTip.SetTip(button, label);
            return button;
        }

        static FluentIcon MakeIcon(Icon icon, IBrush foreground) => new()
        {
            Icon = icon,
            IconSize = IconSize.Size16,
            Width = 13,
            Height = 13,
            FontSize = 13,
            Foreground = foreground,
            IsHitTestVisible = false
        };
    }

    private static (IBrush Icon, IBrush PillBg, IBrush PillBorder, IBrush Hover, IBrush Pressed) ResolveReferenceColors(NodeMetrics metrics)
    {
        if (metrics.IsSolid)
        {
            var fg = metrics.Foreground is ISolidColorBrush solidFg ? solidFg.Color : Colors.White;
            var lightInk = (0.299 * fg.R + 0.587 * fg.G + 0.114 * fg.B) / 255.0 >= 0.5;
            var tint = lightInk ? Colors.White : Colors.Black;
            return (
                new SolidColorBrush(Color.FromArgb(242, fg.R, fg.G, fg.B)),
                new SolidColorBrush(Color.FromArgb((byte)(lightInk ? 34 : 20), tint.R, tint.G, tint.B)),
                new SolidColorBrush(Color.FromArgb((byte)(lightInk ? 42 : 30), tint.R, tint.G, tint.B)),
                new SolidColorBrush(Color.FromArgb((byte)(lightInk ? 56 : 36), tint.R, tint.G, tint.B)),
                new SolidColorBrush(Color.FromArgb((byte)(lightInk ? 84 : 56), tint.R, tint.G, tint.B))
            );
        }

        var line = metrics.Ink.Line is ISolidColorBrush solidLine ? solidLine.Color : Color.Parse("#64748B");
        var icon = metrics.Foreground;
        return (
            icon,
            new SolidColorBrush(Color.FromArgb(26, line.R, line.G, line.B)),
            new SolidColorBrush(Color.FromArgb(58, line.R, line.G, line.B)),
            new SolidColorBrush(Color.FromArgb(54, line.R, line.G, line.B)),
            new SolidColorBrush(Color.FromArgb(84, line.R, line.G, line.B))
        );
    }

    private static string ReferenceName(TopicReference item) => $"{item.Category} · {item.Label}";
    internal static Icon ReferenceIcon(TopicReference item) => item.Kind switch
    {
        TopicReferenceKind.MindMap => Icon.Flowchart,
        TopicReferenceKind.Markdown => Icon.DocumentText,
        _ => Icon.Link
    };

    // Keep the reference pill at the end of the title line so wide notes below don't push it to the top right. Reserve its width to keep the title clear of the icon.
    private sealed class TitleReferencePanel : Panel
    {
        private const double Gap = 8;
        private readonly Control _title;
        private readonly Border _pill;
        private readonly double _lineHeight;
        private readonly bool _centered;

        public TitleReferencePanel(Control title, Border pill, double lineHeight, bool centered)
        {
            _title = title;
            _pill = pill;
            _lineHeight = lineHeight;
            _centered = centered;
            Children.Add(title);
            Children.Add(pill);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var pillWidth = 0d;
            var pillHeight = 0d;
            if (_pill.IsVisible)
            {
                _pill.Measure(new Size(double.PositiveInfinity, availableSize.Height));
                pillWidth = _pill.DesiredSize.Width + Gap;
                pillHeight = _pill.DesiredSize.Height;
            }
            var titleLimit = double.IsInfinity(availableSize.Width)
                ? availableSize.Width
                : Math.Max(24, availableSize.Width - pillWidth);
            _title.Measure(new Size(titleLimit, availableSize.Height));
            var totalWidth = _title.DesiredSize.Width + pillWidth;
            var totalHeight = Math.Max(_title.DesiredSize.Height, pillHeight);
            return new Size(totalWidth, totalHeight);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            if (!_pill.IsVisible)
            {
                _title.Arrange(new Rect(0, 0, finalSize.Width, finalSize.Height));
                return finalSize;
            }

            var pillSize = _pill.DesiredSize;
            var maxTitleWidth = Math.Max(24, finalSize.Width - pillSize.Width - Gap);
            var titleWidth = Math.Min(_title.DesiredSize.Width, maxTitleWidth);
            var contentWidth = titleWidth + Gap + pillSize.Width;
            var startX = _centered ? Math.Max(0, (finalSize.Width - contentWidth) / 2) : 0;
            var titleHeight = Math.Max(_title.DesiredSize.Height, Math.Min(finalSize.Height, _lineHeight));
            var titleY = Math.Max(0, (finalSize.Height - titleHeight) / 2);
            var firstLineHeight = Math.Min(titleHeight, Math.Max(_lineHeight, pillSize.Height));
            var pillY = titleY + Math.Max(0, (firstLineHeight - pillSize.Height) / 2);

            _title.Arrange(new Rect(startX, titleY, titleWidth, titleHeight));
            _pill.Arrange(new Rect(startX + titleWidth + Gap, pillY, pillSize.Width, pillSize.Height));
            return finalSize;
        }
    }
}
