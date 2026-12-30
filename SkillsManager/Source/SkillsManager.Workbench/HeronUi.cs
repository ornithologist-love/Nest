using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Heron.ClientControls.Buttons;
using Heron.ClientControls.Chrome;
using Heron.ClientControls.Icons;
using Heron.ClientControls.Text;
using Glyph = FluentIcons.Common.Icon;

namespace SkillsManager;

internal enum ButtonRole { Secondary, Primary, Success, Quiet, Danger, DangerSolid, Link, Flat, DangerIcon }
internal enum ButtonSize { Small, Medium, Large, Icon, CompactIcon }

internal static class HeronUi
{
    internal static FluentIcon Icon(Glyph glyph, double size = 15, string? brushKey = null, IconVariant variant = IconVariant.Regular)
    {
        var icon = new FluentIcon
        {
            Icon = glyph,
            IconVariant = variant,
            IconSize = size <= 18 ? IconSize.Size16 : IconSize.Size20,
            FontSize = size,
            Width = size,
            Height = size,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        if (brushKey is not null)
            icon.Bind(TemplatedControl.ForegroundProperty, new DynamicResourceExtension(brushKey));
        return icon;
    }

    /// <summary>
    /// Uniform sharp-corner button aligned with KsfSourceControl (28px standard, 26px compact toolbar, zero corner radius).
    /// </summary>
    internal static IconButton Button(
        string? text,
        Glyph? icon = null,
        ButtonRole role = ButtonRole.Secondary,
        ButtonSize size = ButtonSize.Medium,
        string? tooltip = null,
        double? iconSize = null)
    {
        var isIconOnly = string.IsNullOrEmpty(text) && icon is not null;
        var button = new IconButton
        {
            Text = text,
            Icon = icon is { } g ? new FluentIcon { Icon = g, IconSize = IconSize.Size16 } : null,
            IconSize = iconSize ?? (size is ButtonSize.Small or ButtonSize.CompactIcon ? 14 : 15),
            Spacing = 5,
            CornerRadius = new CornerRadius(0),
            VerticalAlignment = VerticalAlignment.Center
        };

        if (role == ButtonRole.Flat)
        {
            button.Classes.Add("deckFlat");
            if (isIconOnly || size is ButtonSize.Icon or ButtonSize.CompactIcon)
            {
                button.Classes.Add("deckIcon");
                if (size is ButtonSize.Small or ButtonSize.CompactIcon) button.Classes.Add("compact");
            }
            else
            {
                button.Classes.Add("deckBtn");
                if (size == ButtonSize.Small) button.Classes.Add("compact");
            }
        }
        else if (role == ButtonRole.DangerIcon)
        {
            button.Classes.Add("deckDangerIcon");
            button.Classes.Add("deckIcon");
            if (size is ButtonSize.Small or ButtonSize.CompactIcon) button.Classes.Add("compact");
        }
        else
        {
            button.Classes.Add("contentButton");
            button.Classes.Add(role switch
            {
                ButtonRole.Primary => "buttonPrimary",
                ButtonRole.Success => "buttonSuccess",
                ButtonRole.Quiet => "buttonQuiet",
                ButtonRole.Danger => "buttonDanger",
                ButtonRole.DangerSolid => "buttonDangerSolid",
                ButtonRole.Link => "buttonLink",
                _ => "buttonSecondary"
            });

            if (role != ButtonRole.Link)
            {
                if (isIconOnly || size is ButtonSize.Icon or ButtonSize.CompactIcon)
                {
                    button.Classes.Add("deckIcon");
                    if (size is ButtonSize.Small or ButtonSize.CompactIcon) button.Classes.Add("compact");
                }
                else
                {
                    button.Classes.Add("deckBtn");
                    if (size == ButtonSize.Small) button.Classes.Add("compact");
                }
            }
        }

        var tip = tooltip ?? text;
        if (!string.IsNullOrWhiteSpace(tip))
        {
            ToolTip.SetTip(button, tip);
            Avalonia.Automation.AutomationProperties.SetName(button, tip);
        }
        return button;
    }

    internal static TitleBarButton TitleAction(Glyph glyph, string? label, string tooltip, Action onClick, bool showWarningDot = false)
    {
        var button = new TitleBarButton { CornerRadius = new CornerRadius(0) };
        ToolTip.SetTip(button, tooltip);
        Avalonia.Automation.AutomationProperties.SetName(button, tooltip);
        if (string.IsNullOrEmpty(label))
        {
            button.Classes.Add("iconOnly");
            button.Width = 28;
            button.Height = 26;
            button.Content = Icon(glyph, 15, "FgDefaultBrush");
        }
        else
        {
            var stack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(Icon(glyph, 14, "FgDefaultBrush"));
            stack.Children.Add(new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            if (showWarningDot)
            {
                var dot = new Border { Width = 5, Height = 5, VerticalAlignment = VerticalAlignment.Center };
                dot.Bind(Border.BackgroundProperty, new DynamicResourceExtension("WarningIconBrush"));
                stack.Children.Add(dot);
            }
            button.Content = stack;
        }
        button.Click += (_, _) => onClick();
        return button;
    }

    internal static TextBlock Text(string content, string styleClass = "textBody", bool wrap = true, bool ellipsis = false)
    {
        var tb = new TextBlock
        {
            Text = content,
            TextWrapping = wrap && !ellipsis ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = ellipsis ? TextTrimming.CharacterEllipsis : TextTrimming.None,
            VerticalAlignment = VerticalAlignment.Center
        };
        tb.Classes.Add(styleClass);
        return tb;
    }

    internal static SelectableTextBlock SelectableText(string content, string styleClass = "textValue", bool wrap = false, bool ellipsis = true)
    {
        var tb = new SelectableTextBlock
        {
            Text = content,
            TextWrapping = wrap && !ellipsis ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = ellipsis ? TextTrimming.CharacterEllipsis : TextTrimming.None,
            VerticalAlignment = VerticalAlignment.Center
        };
        tb.Classes.Add(styleClass);
        return tb;
    }

    internal static Border HLine()
    {
        var border = new Border();
        border.Classes.Add("workbenchHLine");
        return border;
    }

    internal static Border VDivider(double height = 16)
    {
        var divider = new Border { Width = 1, Height = height, Margin = new Thickness(4, 0), VerticalAlignment = VerticalAlignment.Center };
        divider.Bind(Border.BackgroundProperty, new DynamicResourceExtension("DividerBrush"));
        return divider;
    }

    internal static StackPanel Row(double spacing = 6, params Control[] children)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing, VerticalAlignment = VerticalAlignment.Center };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    internal static void SetRow(Grid grid, Control control, int row)
    {
        Grid.SetRow(control, row);
        grid.Children.Add(control);
    }

    internal static void SetCol(Grid grid, Control control, int col)
    {
        Grid.SetColumn(control, col);
        grid.Children.Add(control);
    }

    internal static (string ClassName, Glyph Glyph) ClassifyStatus(string status) => status switch
    {
        "与源一致" => ("current", Glyph.CheckmarkCircle),
        "已纳管" => ("current", Glyph.ShieldCheckmark),
        "可更新" => ("updatable", Glyph.ArrowSync),
        _ when status.StartsWith("冲突") => ("conflict", Glyph.ErrorCircle),
        _ when status.Contains("本地修改") || status.Contains("不同") => ("attention", Glyph.Warning),
        "未纳管" => ("neutral", Glyph.Tag),
        "当前副本" => ("updatable", Glyph.Checkmark),
        "内容一致" => ("current", Glyph.CheckmarkCircle),
        _ => ("neutral", Glyph.Dismiss)
    };

    internal static Border StatusBadge(string status)
    {
        var (cls, glyph) = ClassifyStatus(status);
        var inner = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        inner.Children.Add(new FluentIcon
        {
            Icon = glyph,
            IconSize = IconSize.Size16,
            FontSize = 12.5,
            Width = 13,
            Height = 13,
            VerticalAlignment = VerticalAlignment.Center
        });
        var label = new TextBlock
        {
            Text = SkillLabels.Status(status),
            FontSize = 11.5,
            FontWeight = FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        inner.Children.Add(label);
        var badge = new Border
        {
            Child = inner,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        badge.Classes.Add("skillStatus");
        if (cls != "neutral") badge.Classes.Add(cls);
        return badge;
    }

    internal static Border CountPill(string text, string? variant = null)
    {
        var pill = new Border { Child = Text(text, "textMeta", wrap: false) };
        pill.Classes.Add("countPill");
        if (!string.IsNullOrEmpty(variant)) pill.Classes.Add(variant);
        return pill;
    }

    internal static Border FlatSection(string title, string hint, Glyph? glyph, Control body, bool expanded = false)
    {
        var heading = new Grid { ColumnDefinitions = new("*,Auto,16"), ColumnSpacing = 10 };
        var chevron = Icon(expanded ? Glyph.ChevronDown : Glyph.ChevronRight, 14, "FgSecondaryBrush");
        SetCol(heading, chevron, 2);

        var titleStack = Row(6);
        if (glyph is { } g) titleStack.Children.Add(Icon(g, 15, "FgSecondaryBrush"));
        var titleText = Text(title, "textBody", wrap: false);
        titleText.FontWeight = FontWeight.SemiBold;
        titleStack.Children.Add(titleText);
        heading.Children.Add(titleStack);

        if (!string.IsNullOrEmpty(hint))
            SetCol(heading, Text(hint, "textSecondary", wrap: false), 1);

        var toggle = new ToggleButton { Content = heading, IsChecked = expanded };
        Avalonia.Automation.AutomationProperties.SetName(toggle, title);
        toggle.Classes.Add("flatExpanderHeader");

        var content = new Border { Child = body, IsVisible = expanded };
        content.Classes.Add("flatExpanderBody");
        toggle.IsCheckedChanged += (_, _) =>
        {
            var isOpen = toggle.IsChecked == true;
            content.IsVisible = isOpen;
            chevron.Icon = isOpen ? Glyph.ChevronDown : Glyph.ChevronRight;
        };

        var section = new Border { Child = new StackPanel { Children = { toggle, content } } };
        section.Classes.Add("flatSection");
        return section;
    }

    /// <summary>
    /// Sharp-corner IDE underline tabs (zero outer rounded pill box).
    /// </summary>
    internal static (StackPanel Container, Dictionary<string, Button> Buttons, Action<string> Select) SharpTabs(
        string buttonClass,
        Action<string> onSelect,
        params (string Key, Glyph Glyph, string Label, string? Badge)[] tabs)
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
        var map = new Dictionary<string, Button>(StringComparer.Ordinal);
        string? current = null;

        void Select(string key)
        {
            if (current == key) return;
            current = key;
            foreach (var (k, btn) in map)
            {
                if (k == key) { if (!btn.Classes.Contains("selected")) btn.Classes.Add("selected"); }
                else btn.Classes.Remove("selected");
            }
            onSelect(key);
        }

        foreach (var (key, glyph, label, badge) in tabs)
        {
            var inner = Row(5, Icon(glyph, 14), new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            if (!string.IsNullOrEmpty(badge))
                inner.Children.Add(CountPill(badge));

            var btn = new Button { Content = inner };
            btn.Classes.Add(buttonClass);
            Avalonia.Automation.AutomationProperties.SetName(btn, label);
            var captured = key;
            btn.Click += (_, _) => Select(captured);
            map[key] = btn;
            bar.Children.Add(btn);
        }

        return (bar, map, Select);
    }

    internal static TextBox SearchInput(string placeholder, out IconButton clearButton)
    {
        var box = new TextBox
        {
            PlaceholderText = placeholder,
            Height = 28,
            MinHeight = 28,
            FontSize = 12,
            CornerRadius = new CornerRadius(0),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        var searchIcon = Icon(Glyph.Search, 13, "FgMetaBrush");
        searchIcon.Margin = new Thickness(7, 0, 2, 0);
        box.InnerLeftContent = searchIcon;

        var clear = Button(null, Glyph.Dismiss, ButtonRole.Flat, ButtonSize.CompactIcon, Tr("common.clearSearch"), iconSize: 12);
        clear.Width = 22;
        clear.Height = 22;
        clear.MinWidth = 22;
        clear.MinHeight = 22;
        clear.Margin = new Thickness(0, 0, 2, 0);
        clear.IsVisible = false;
        clear.Click += (_, _) => { box.Text = ""; box.Focus(); };
        box.InnerRightContent = clear;
        box.TextChanged += (_, _) => clear.IsVisible = !string.IsNullOrEmpty(box.Text);
        clearButton = clear;
        return box;
    }

    internal static Control DiffPanel(IReadOnlyList<DiffLine> lines)
    {
        var stack = new StackPanel { Spacing = 0 };
        if (lines.Count == 0)
        {
            var empty = Text(Tr("diff.noLineDiff"), "textSecondary");
            empty.Margin = new Thickness(12, 16);
            stack.Children.Add(empty);
        }
        else
        {
            foreach (var line in lines)
            {
                var row = new Border();
                row.Classes.Add("diffLine");
                if (line.Kind == DiffLineKind.Added) row.Classes.Add("added");
                else if (line.Kind == DiffLineKind.Removed) row.Classes.Add("removed");
                else if (line.Kind == DiffLineKind.Header) row.Classes.Add("header");

                if (line.Kind == DiffLineKind.Header)
                {
                    row.Child = Text(line.Text, "textMeta", wrap: false);
                }
                else
                {
                    var grid = new Grid { ColumnDefinitions = new("36,36,16,*"), ColumnSpacing = 4 };
                    var oldNum = new TextBlock
                    {
                        Text = line.OldLine?.ToString() ?? "",
                        FontFamily = CodeFonts.Mono,
                        FontSize = 11.5,
                        HorizontalAlignment = HorizontalAlignment.Right
                    };
                    oldNum.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("FgMetaBrush"));
                    var newNum = new TextBlock
                    {
                        Text = line.NewLine?.ToString() ?? "",
                        FontFamily = CodeFonts.Mono,
                        FontSize = 11.5,
                        HorizontalAlignment = HorizontalAlignment.Right
                    };
                    newNum.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("FgMetaBrush"));
                    var prefix = new TextBlock
                    {
                        Text = line.Kind == DiffLineKind.Added ? "+" : line.Kind == DiffLineKind.Removed ? "-" : " ",
                        FontFamily = CodeFonts.Mono,
                        FontSize = 12,
                        FontWeight = FontWeight.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Center
                    };
                    prefix.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(
                        line.Kind == DiffLineKind.Added ? "SuccessFgBrush" :
                        line.Kind == DiffLineKind.Removed ? "DangerFgBrush" : "FgMetaBrush"));

                    var content = new SelectableTextBlock
                    {
                        Text = line.Text,
                        FontFamily = CodeFonts.Mono,
                        FontSize = 12,
                        TextWrapping = TextWrapping.NoWrap
                    };
                    content.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(
                        line.Kind == DiffLineKind.Added ? "SuccessFgBrush" :
                        line.Kind == DiffLineKind.Removed ? "DangerFgBrush" : "FgDefaultBrush"));

                    SetCol(grid, oldNum, 0);
                    SetCol(grid, newNum, 1);
                    SetCol(grid, prefix, 2);
                    SetCol(grid, content, 3);
                    row.Child = grid;
                }
                stack.Children.Add(row);
            }
        }
        return new ScrollViewer
        {
            Content = stack,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
    }

    /// <summary>
    /// Renders a consistent AI tool icon from Heron's shared <see cref="AIToolIcons"/> atlas.
    /// Falls back to a FluentIcon only for unknown custom user-added tools.
    /// </summary>
    internal static Control AgentIconControl(string agentName, double size = 16, bool active = true)
    {
        try
        {
            var icon = TryCreateHeronAtlasIcon(agentName, size, active);
            if (icon is not null) return icon;
        }
        catch (TypeLoadException) { }
        catch (MissingMethodException) { }
        catch (MissingFieldException) { }
        return Icon(Glyph.PlugConnected, size, active ? "FgPrimaryBrush" : "FgMetaBrush");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Control? TryCreateHeronAtlasIcon(string agentName, double size, bool active)
    {
        var lower = agentName.ToLowerInvariant();
        AIToolGlyph? glyph =
            lower.Contains("antigravity") || lower.Contains("agy") ? AIToolIcons.AGY :
            lower.Contains("claude") ? AIToolIcons.ClaudeCode :
            lower.Contains("codex") ? AIToolIcons.Codex :
            lower.Contains("cursor") ? AIToolIcons.Cursor :
            lower.Contains("codebuddy") ? AIToolIcons.CodeBuddy :
            lower.Contains("ksfai") ? AIToolIcons.HeronFilled :
            lower.Contains("heron") ? (active ? AIToolIcons.HeronFilled : AIToolIcons.Heron) :
            lower.Contains("openai") ? AIToolIcons.OpenAI :
            lower.Contains("deepseek") ? AIToolIcons.DeepSeek :
            lower.Contains("agents") ? AIToolIcons.Agents :
            null;

        if (glyph is null) return null;
        var icon = new Border
        {
            Width = size,
            Height = size,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            OpacityMask = glyph.Mask
        };
        if (active && glyph.BrandColor is { } brand)
            icon.Background = new SolidColorBrush(brand);
        else
            icon.Bind(Border.BackgroundProperty, new DynamicResourceExtension(active ? "FgPrimaryBrush" : "FgMetaBrush"));
        return icon;
    }

    internal static Glyph FileIcon(SkillFileEntry entry)
    {
        if (entry.IsDirectory) return Glyph.Folder;
        var ext = Path.GetExtension(entry.RelativePath).ToLowerInvariant();
        return ext switch
        {
            ".md" => Glyph.DocumentText,
            ".cs" or ".ts" or ".tsx" or ".js" or ".jsx" or ".mjs" or ".py" or ".ps1" or ".sh" or ".go" or ".rs" or ".json" or ".yaml" or ".yml" or ".xml" => Glyph.CodeText,
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" => Glyph.Eye,
            _ => Glyph.Document
        };
    }
}
