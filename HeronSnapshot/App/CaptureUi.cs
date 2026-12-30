using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Heron.ClientControls.Buttons;

namespace Snap;

internal enum ButtonTone { Default, Accent, Danger }

/// <summary>
/// HeronSnapshot 全部控件的唯一样式入口。尺寸与圆角只在 <see cref="Metrics"/> 定义，
/// 调用方选按钮「种类」，不传宽高、圆角或字号——这样整套界面只有一种密度。
/// </summary>
internal static class CaptureUi
{
    /// <summary>
    /// 紧凑、克制的度量：控件 28 高、圆角 4；浮层圆角 6。
    /// 参照 VS Code / Windows 11 工具栏密度，避免 Semi/Heron 默认的 8px 圆角与 40px 高按钮。
    /// </summary>
    internal static class Metrics
    {
        internal const double ControlHeight = 28;
        internal const double ControlRadius = 4;
        internal const double PanelRadius = 6;
        internal const double BadgeRadius = 3;
        internal const double IconSize = 16;
        internal const double InlineIconSize = 14;
        internal const double FontSize = 12.5;
        internal const double TextPadding = 10;
        internal const double PanelPadding = 4;
        internal const double DividerHeight = 16;
        internal const double WindowPadding = 12;
    }

    internal static readonly IBrush Surface = Tone(18, 28, 33);
    internal static readonly IBrush PanelSurface = Tone(18, 28, 33, 244);
    internal static readonly IBrush Field = Tone(28, 42, 49);
    internal static readonly IBrush Edge = Tone(66, 88, 96);
    internal static readonly IBrush PanelEdge = Tone(255, 255, 255, 34);
    internal static readonly IBrush Text = Tone(238, 246, 246);
    internal static readonly IBrush Muted = Tone(154, 179, 187);
    internal static readonly IBrush Accent = Tone(104, 223, 192);
    internal static readonly IBrush RecAction = Tone(229, 72, 87);
    internal static readonly IBrush Annotation = Tone(255, 172, 84);
    internal static readonly IBrush Shade = Tone(10, 18, 25, 146);
    internal static readonly IBrush LiveShade = Tone(10, 16, 22, 128);
    private static readonly IBrush BadgeSurface = Tone(15, 23, 28, 226);

    internal static readonly (string Id, IBrush Ink)[] Palette =
    [
        ("orange", Annotation), ("red", Tone(255, 93, 102)), ("yellow", Tone(255, 218, 87)),
        ("green", Accent), ("blue", Tone(118, 176, 255)), ("purple", Tone(193, 152, 255)),
        ("white", Brushes.White), ("black", Brushes.Black)
    ];

    internal static string ColorLabel(string id) => Tr("overlay.color." + id);

    internal static BoxShadows PanelShadow() => BoxShadows.Parse("0 2 8 0 #55000000");

    /// <summary>浮层容器（工具条、弹出面板、提示）。</summary>
    internal static Border Panel(Control content, Thickness? padding = null, bool shadow = true) => new()
    {
        Child = content, Background = PanelSurface, BorderBrush = PanelEdge, BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(Metrics.PanelRadius), Padding = padding ?? new Thickness(Metrics.PanelPadding),
        BoxShadow = shadow ? PanelShadow() : default
    };

    internal static Border Badge(Control content) => new()
    {
        Child = content, Background = BadgeSurface, BorderBrush = PanelEdge, BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(Metrics.BadgeRadius), Padding = new Thickness(6, 2), IsHitTestVisible = false
    };

    internal static Border Divider() => new()
    {
        Width = 1, Height = Metrics.DividerHeight, Background = PanelEdge, VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(4, 0), IsHitTestVisible = false
    };

    /// <summary>分段选择的轨道：无阴影、内边距 2，内部按钮圆角比轨道小一级。</summary>
    internal static Border SegmentedTrack(Control content) => new()
    {
        Child = content, Background = Field, BorderBrush = PanelEdge, BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(Metrics.ControlRadius + 1), Padding = new Thickness(1)
    };

    /// <summary>方形图标按钮。</summary>
    internal static Button IconButton(CaptureIconKind icon, string label, string? shortcut = null,
        ButtonTone tone = ButtonTone.Default) =>
        Create(CaptureIcons.Create(icon, Metrics.IconSize), label, shortcut, square: true, tone);

    /// <summary>方形按钮，承载自定义内容（如色块）。</summary>
    internal static Button SquareButton(object content, string label, string? shortcut = null,
        ButtonTone tone = ButtonTone.Default) => Create(content, label, shortcut, square: true, tone);

    /// <summary>文字按钮，可带前置图标。工具条、对话框与弹出面板统一用它。</summary>
    internal static Button TextButton(string label, CaptureIconKind? icon = null, string? shortcut = null,
        ButtonTone tone = ButtonTone.Default) =>
        Create(icon.HasValue ? IconLabel(icon.Value, label) : label, label, shortcut, square: false, tone);

    internal static Control IconLabel(CaptureIconKind icon, string label)
    {
        var stack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        stack.Children.Add(CaptureIcons.Create(icon, Metrics.InlineIconSize));
        stack.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        return stack;
    }

    private static Button Create(object content, string label, string? shortcut, bool square, ButtonTone tone)
    {
        var button = new IconButton
        {
            Content = content,
            Height = Metrics.ControlHeight,
            MinHeight = 0,
            MinWidth = 0,
            Width = square ? Metrics.ControlHeight : double.NaN,
            Padding = square ? new Thickness(0) : new Thickness(Metrics.TextPadding, 0),
            CornerRadius = new CornerRadius(Metrics.ControlRadius),
            FontSize = Metrics.FontSize,
            FontWeight = FontWeight.Normal,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        SetToolTip(button, label, shortcut);
        AutomationProperties.SetName(button, label);
        Highlight(button, false, tone: tone);
        return button;
    }

    internal static void SetToolTip(Control element, string title, string? shortcut = null) =>
        ToolTip.SetTip(element, shortcut == null ? title : $"{title}  {shortcut}");

    internal static void Highlight(Button button, bool active, bool primary = false, ButtonTone? tone = null)
    {
        button.Classes.Set("primary", primary);
        button.Classes.Set("quiet", !active && !primary);
        button.Classes.Set("secondary", active && !primary && tone != ButtonTone.Danger);
        button.Classes.Set("danger", tone == ButtonTone.Danger && (active || primary));
    }

    internal static ContextMenu DarkContextMenu() => new();

    internal static MenuItem DarkMenuItem(string header, KeyGesture? shortcut = null, CaptureIconKind? icon = null) =>
        new() { Header = header, InputGesture = shortcut,
            Icon = icon is null ? null : CaptureIcons.Create(icon.Value, 13) };

    private static IBrush Tone(byte r, byte g, byte b, byte a = 255) => new SolidColorBrush(Color.FromArgb(a, r, g, b)).ToImmutable();
}
