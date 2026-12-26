using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using OpenMind.Formats.XMind;

namespace OpenMind.MindView.Controls;

public partial class MindMapEditor
{
    private static readonly (TopicShape, string)[] Shapes =
        [(TopicShape.Auto,"自动"), (TopicShape.Rounded,"圆角"), (TopicShape.Rectangle,"矩形"), (TopicShape.Capsule,"胶囊"),
         (TopicShape.Solid,"实色"), (TopicShape.Underline,"下划线"), (TopicShape.Plain,"纯文字"), (TopicShape.Circle,"圆形"),
         (TopicShape.Diamond,"菱形"), (TopicShape.Hexagon,"六边形")];
    private static readonly (string?, string)[] Patterns =
        [(null,"自动"), ("solid","实线"), ("dash","虚线"), ("dot","点线"), ("dash-dot","点划线")];
    private static readonly (string?, string)[] Strokes = [.. Patterns, ("handdrawn-solid","手绘")];
    private static readonly (double?, string)[] Widths =
        [(null,"自动"), (0,"无"), (.75,"0.75 px"), (1,"1 px"), (1.5,"1.5 px"), (2,"2 px"), (3,"3 px"), (4,"4 px"), (6,"6 px")];
    private static readonly (string?, string)[] Routes =
        [(null,"跟随整图"), ("curve","曲线"), ("straight","直线"), ("elbow","折线"), ("roundedelbow","圆角折线"), ("roundedfold","圆角分支")];
    private static readonly (string? Color, string Name)[] Swatches =
        [(null,"自动"), ("transparent","透明"), ("#F5F5F4","白"), ("#242625","墨"), ("#D6495C","红"),
         ("#DA7C3D","橙"), ("#BD912D","金"), ("#36875C","绿"), ("#148E92","青"), ("#4B7DDA","蓝"), ("#8463C8","紫"), ("#BA648A","粉")];

    internal Control CreateTopicStyleFields()
    {
        var look = CurrentStyle.Visual ?? new TopicVisual();
        var sections = new StackPanel { Spacing = 13, Margin = new Thickness(0, 2, 0, 10) };
        sections.Children.Add(InspectorSection("当前效果", CurrentAppearancePreview(look)));
        sections.Children.Add(InspectorSection("主题外观", ShapeFields(look)));
        sections.Children.Add(InspectorSection("文字", TextFields(look)));
        sections.Children.Add(InspectorSection("分支连线", BranchFields(look)));
        sections.Children.Add(InspectorSection("外框", BoundaryFields(look)));
        return sections;
    }

    private Border InspectorSection(string caption, Control content) => new()
    {
        BorderBrush = GetResourceBrush("DividerBrush"), BorderThickness = new Thickness(0, 0, 0, 1),
        Padding = new Thickness(0, 0, 0, 10), Child = new StackPanel
        {
            Spacing = 2, Children = { new TextBlock { Text = caption, Classes = { "textSectionTitle" } }, content }
        }
    };

    private Control ShapeFields(TopicVisual look)
    {
        var section = Section();
        section.Children.Add(Label("形状", 12));
        var shapes = new UniformGrid { Columns = 5 };
        foreach (var (shape, name) in Shapes)
        {
            var active = CurrentStyle.Shape == shape;
            var tile = PreviewButton(name, ShapeSample(shape, PreviewInk, sampleWidth: 42), active, () =>
                Commands.StyleSelection(s => s with { Shape = shape, Visual = s.Visual == null ? null : s.Visual with { Shape = null } }, "修改主题形状"));
            tile.Height = 48;
            tile.Margin = new Thickness(0, 0, 4, 4);
            shapes.Children.Add(tile);
        }
        section.Children.Add(shapes);
        section.Children.Add(Label("分支配色", 12));
        var tones = new UniformGrid { Columns = 5 };
        foreach (var (tone, name) in new[]
        {
            (TopicTone.Auto, "跟随分支"), (TopicTone.Red, "红"), (TopicTone.Orange, "橙"), (TopicTone.Gold, "金"),
            (TopicTone.Green, "绿"), (TopicTone.Teal, "青"), (TopicTone.Blue, "蓝"), (TopicTone.Purple, "紫"),
            (TopicTone.Pink, "粉"), (TopicTone.Gray, "灰")
        })
        {
            var color = tone == TopicTone.Auto ? PreviewInk.Line : PaletteColors.Tone(tone).Line;
            var tile = PreviewButton(name, ColorChip(color, tone == TopicTone.Auto ? "A" : null), CurrentStyle.Tone == tone,
                () => Commands.StyleSelection(s => s with { Tone = tone }, "修改主题配色"), showLabel: false);
            tile.Height = 26;
            tile.Margin = new Thickness(0, 0, 4, 4);
            tones.Children.Add(tile);
        }
        section.Children.Add(tones);
        section.Children.Add(ColorField("填充", look.Fill, value => EditVisual(v => v with { Fill = value }, "修改填充色")));
        section.Children.Add(ColorField("边框颜色", look.Border, value => EditVisual(v => v with { Border = value }, "修改边框颜色")));
        section.Children.Add(Setting("边框线型", Select("主题边框线型", Strokes, look.BorderPattern, value => EditVisual(v => v with { BorderPattern = value }, "修改边框线型"), value => StrokeSample(value))));
        section.Children.Add(Setting("边框宽度", Select("主题边框宽度", Widths, look.BorderWidth, value => EditVisual(v => v with { BorderWidth = value }, "修改边框宽度"), value => StrokeSample(null, value))));
        section.Children.Add(ActionButton("恢复主题默认格式", () =>
        {
            Commands.StyleSelection(s => s with
            {
                Shape = TopicShape.Auto, Tone = TopicTone.Auto, Visual = s.Visual is not { } v ? null : v with
                { Fill = null, Text = null, Border = null, BorderWidth = null, BorderPattern = null, Shape = null,
                  FontFamily = null, FontSize = null, FontWeight = null, FontStyle = null, Alignment = null }
            }, "恢复主题默认格式");

        }));
        return section;
    }

    private Control TextFields(TopicVisual look)
    {
        var section = Section();
        section.Children.Add(Setting("字体", Select("主题字体", new (string?, string)[]
            { (null,"默认"), ("Microsoft YaHei UI","微软雅黑"), ("Segoe UI","Segoe UI"), ("Consolas","Consolas") }, look.FontFamily,
            value => EditVisual(v => v with { FontFamily = value }, "修改主题字体"))));
        section.Children.Add(Setting("字号", Select("主题字号", new (double?, string)[]
            { (null,"自动"), (11,"11"), (12,"12"), (14,"14"), (16,"16"), (18,"18"), (20,"20"), (24,"24"), (28,"28"), (32,"32") }, look.FontSize,
            value => EditVisual(v => v with { FontSize = value }, "修改主题字号"))));
        section.Children.Add(Setting("字重", Select("主题字重", new (string?, string)[]
            { (null,"自动"), ("normal","常规"), ("600","半粗"), ("bold","加粗") }, look.FontWeight, value => EditVisual(v => v with { FontWeight = value }, "修改主题字重"))));
        section.Children.Add(Setting("字形", Select("主题字形", new (string?, string)[] { (null,"正常"), ("italic","斜体") }, look.FontStyle,
            value => EditVisual(v => v with { FontStyle = value }, "修改主题字形"))));
        section.Children.Add(Setting("对齐", Select("主题文本对齐", new (string?, string)[]
            { (null,"自动"), ("left","左对齐"), ("center","居中"), ("right","右对齐") }, look.Alignment,
            value => EditVisual(v => v with { Alignment = value }, "修改文本对齐"))));
        section.Children.Add(ColorField("文字颜色", look.Text, value => EditVisual(v => v with { Text = value }, "修改文字颜色")));
        section.Children.Add(ActionButton("格式应用到同级", () => Commands.CopyFormatting(false), Commands.SelectedNodes.Count == 1));
        section.Children.Add(ActionButton("格式应用到子主题", () => Commands.CopyFormatting(true), Commands.SelectedNodes.Count == 1));
        return section;
    }

    private Control BranchFields(TopicVisual look)
    {
        var section = Section();
        section.Children.Add(Label("修改选中主题向外延伸的连线", 11));
        section.Children.Add(Setting("走线", Select("分支走线", Routes, look.LineClass?.Split('.').Last().ToLowerInvariant(),
            value => EditVisual(v => v with { LineClass = value }, "修改分支走线"), value => RouteSample(value))));
        section.Children.Add(Setting("线型", Select("分支线型", Patterns, look.LinePattern, value => EditVisual(v => v with { LinePattern = value }, "修改分支线型"), value => StrokeSample(value))));
        section.Children.Add(Setting("粗细", Select("分支粗细", Widths, look.LineWidth, value => EditVisual(v => v with { LineWidth = value }, "修改分支粗细"), value => StrokeSample(null, value))));
        section.Children.Add(ColorField("分支颜色", look.LineColor, value => EditVisual(v => v with { LineColor = value }, "修改分支颜色")));
        return section;
    }

    private Control BoundaryFields(TopicVisual look)
    {
        var section = Section();
        section.Children.Add(ActionButton(Commands.BoundaryCommandText, () =>
        {
            Commands.ToggleBoundary();

        }));
        if (!Commands.HasSelectedBoundary)
        {
            section.Children.Add(Label("先给所选主题添加外框，再调整外框样式。", 11));
            return section;
        }
        var frame = look.Boundary ?? new BoundaryVisual(null, null, null, null);
        section.Children.Add(Setting("外框线型", Select("外框线型", Strokes, frame.Pattern, value => Commands.StyleBoundary(v => v with { Pattern = value }), value => StrokeSample(value))));
        section.Children.Add(Setting("外框宽度", Select("外框宽度", Widths, frame.Width, value => Commands.StyleBoundary(v => v with { Width = value }), value => StrokeSample(null, value))));
        section.Children.Add(ColorField("外框颜色", frame.Line, value => Commands.StyleBoundary(v => v with { Line = value })));
        section.Children.Add(ColorField("外框填充", frame.Fill, value => Commands.StyleBoundary(v => v with { Fill = value })));
        return section;
    }

    private TopicInk PreviewInk => SelectedNode is { } node
        ? PaletteColors.Resolve(node, FindParent(node) is { } parent ? _inks.GetValueOrDefault(parent) : null,
            Commands.GetLevel(node), Design.Palette)
        : PaletteColors.Center(Design.Palette);

    private Control CurrentAppearancePreview(TopicVisual look)
    {
        var route = look.LineClass?.Split('.').Last().ToLowerInvariant();
        var row = Row(2);
        row.HorizontalAlignment = HorizontalAlignment.Center;
        row.Children.Add(ShapeSample(CurrentStyle.Shape, PreviewInk, "主题", sampleWidth: 85, visual: look));
        var line = MindMapDocumentCodec.LineFor(new TopicVisual { LineClass = route }, Design.Line);
        var wire = new global::Avalonia.Controls.Shapes.Path { Width = 42, Height = 22, Stroke = PreviewInk.Line,
            StrokeThickness = look.LineWidth ?? 1.75, StrokeDashArray = StrokeLayer.Dashes(look.LinePattern),
            Data = BranchGeometry.Create(new Point(1, 11), new Point(41, 11), line) };
        row.Children.Add(wire);
        row.Children.Add(new Border { Width = 7, Height = 7, Background = PreviewInk.Line, CornerRadius = new CornerRadius(4) });
        return new Border { Child = row, MinHeight = 59, Background = GetCanvasBackgroundBrush(),
            CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1), BorderBrush = GetPanelBorderBrush() };
    }

    private Button PreviewButton(string name, Control sample, bool selected, Action pick, bool showLabel = true)
    {
        var face = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Center, Children = { sample } };
        if (showLabel) face.Children.Add(new TextBlock { Text = name, FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center });
        var button = new Button
        {
            Classes = { "workbenchAction" },
            Content = face,
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(2, 2),
            MinWidth = 0,
            MinHeight = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            BorderThickness = new Thickness(1),
            Background = selected ? AccentTint(.16) : GetResourceBrush("BgSurfaceBrush"),
            BorderBrush = selected ? GetSelectionBrush() : GetResourceBrush("BorderDefaultBrush")
        };
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
        button.Click += (_, _) => pick();
        return button;
    }

    private Control ShapeSample(TopicShape shape, TopicInk ink, string? text = null, double sampleWidth = 50, TopicVisual? visual = null)
    {
        if (shape == TopicShape.Auto) shape = GetNodeLevelForPreview() switch { 1 => TopicShape.Solid, 2 => TopicShape.Rounded, _ => TopicShape.Plain };
        var height = text == null ? 20 : 36;
        var solid = shape == TopicShape.Solid;
        var plain = shape is TopicShape.Plain or TopicShape.Underline;
        var polygon = shape is TopicShape.Diamond or TopicShape.Hexagon;
        var underline = shape == TopicShape.Underline;
        var fill = plain ? Brushes.Transparent : solid ? ink.Solid : ink.Fill;
        var width = shape == TopicShape.Circle ? height : sampleWidth;
        var thickness = visual?.BorderWidth ?? (underline ? 2 : solid || shape == TopicShape.Plain ? 0 : 1.2);
        var radius = shape switch { TopicShape.Rounded or TopicShape.Solid => 6, TopicShape.Capsule or TopicShape.Circle => height / 2d, _ => 0 };
        var custom = polygon || underline || visual?.BorderPattern != null;
        var sample = new TopicFrame { Width = width, Height = height, HorizontalAlignment = HorizontalAlignment.Center,
            CornerRadius = new CornerRadius(radius), Background = polygon ? Brushes.Transparent : fill,
            BorderBrush = ink.Edge, BorderThickness = new Thickness(custom ? 0 : thickness),
            Stroke = custom ? ink.Edge : null, StrokeWidth = thickness, Pattern = visual?.BorderPattern,
            Polygon = polygon ? shape : TopicShape.Auto, PolygonFill = fill, Underline = underline };
        sample.SetContent(new TextBlock { Text = text ?? "Aa", Foreground = solid ? ink.OnSolid : plain ?
                MindMapColors.Brush(visual?.Text) ?? ink.Text : ink.Text,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = Math.Max(15, width - (polygon && text != null ? 25 : 4)),
            FontSize = text == null ? 10 : Math.Clamp(visual?.FontSize ?? 14, 9, 22),
            FontFamily = visual?.FontFamily is { Length: > 0 and < 144 } f ? new FontFamily(f) : FontFamily.Default,
            FontWeight = visual?.FontWeight == "bold" ? FontWeight.Bold : visual?.FontWeight == "600" ? FontWeight.SemiBold : FontWeight.Normal,
            FontStyle = visual?.FontStyle == "italic" ? FontStyle.Italic : FontStyle.Normal,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        return sample;
    }

    private int GetNodeLevelForPreview() => SelectedNode is { } node ? Commands.GetLevel(node) : 2;

    private Control ColorChip(IBrush? brush, string? mark = null) => new Border
    {
        Width = 18, Height = 17, CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1),
        BorderBrush = GetPanelBorderBrush(), Background = brush ?? GetCanvasBackgroundBrush(),
        Child = mark == null || (mark != "A" && brush is ISolidColorBrush { Color.A: > 0 }) ? null : new TextBlock
        { Text = mark, FontSize = 10, Foreground = mark == "A" ? Brushes.Black : GetPrimaryTextBrush(), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
    };

    private Control StrokeSample(string? pattern, double? width = null)
    {
        var sample = new TopicFrame { Width = 39, Height = 12, Stroke = PreviewInk.Line, StrokeWidth = width ?? 1.5,
            Underline = true, Pattern = pattern, Margin = new Thickness(0, 0, 0, 8) };
        sample.SetContent();
        return sample;
    }

    private Control RouteSample(string? route, IBrush? stroke = null, double width = 1.5, string? pattern = null)
    {
        var line = MindMapDocumentCodec.LineFor(new TopicVisual { LineClass = route }, Design.Line);
        var path = new global::Avalonia.Controls.Shapes.Path { Width = 42, Height = 22, Stroke = stroke ?? PreviewInk.Line,
            StrokeThickness = width, StrokeDashArray = StrokeLayer.Dashes(pattern),
            Data = BranchGeometry.Create(new Point(2, 5), new Point(39, 17), line) };
        return path;
    }

    private static StackPanel Section() => new() { Spacing = 7, Margin = new Thickness(3, 7, 3, 3) };
    private static TabItem InspectorTab(string name, Control content)
    {
        var tab = new TabItem { Header = name, Content = new ScrollViewer { Content = content, MaxHeight = 340 } };
        AutomationProperties.SetName(tab, name);
        return tab;
    }

    private void EditVisual(Func<TopicVisual, TopicVisual> update, string label) =>
        Commands.StyleSelection(s => s with { Visual = update(s.Visual ?? new TopicVisual()) }, label);

    private Control Setting(string name, Control field)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("72,*"), ColumnSpacing = 7 };
        row.Children.Add(Label(name, 12));
        Grid.SetColumn(field, 1);
        row.Children.Add(field);
        return row;
    }

    private static ComboBox Select<T>(string name, (T Value, string Name)[] choices, T current, Action<T> apply, Func<T, Control>? preview = null)
    {
        var index = Array.FindIndex(choices, item => EqualityComparer<T>.Default.Equals(item.Value, current));
        var names = choices.ToList();
        if (index < 0) { index = names.Count; names.Add((current, "自定义")); }
        var combo = new ComboBox { Classes = { "workbenchField" }, ItemsSource = names, SelectedIndex = index,
            MinHeight = 28, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Stretch };
        combo.ItemTemplate = new FuncDataTemplate<(T Value, string Name)>((item, _) =>
        {
            var row = Row(7);
            if (preview != null) row.Children.Add(preview(item.Value));
            row.Children.Add(Label(item.Name, 12));
            return row;
        });
        AutomationProperties.SetName(combo, name);
        combo.SelectionChanged += (_, _) => { if (combo.SelectedIndex >= 0 && combo.SelectedIndex < choices.Length) apply(choices[combo.SelectedIndex].Value); };
        return combo;
    }

    private Button ActionButton(string text, Action action, bool enabled = true)
    {
        var button = new Button { Content = text, Classes = { "workbenchAction", "inspectorAction", "inspectorOutline" } };
        button.IsEnabled = enabled;
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        AutomationProperties.SetName(button, text);
        button.Click += (_, _) => action();
        return button;
    }

    private Control ColorField(string name, string? current, Action<string?> change)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,74"), ColumnSpacing = 5 };
        var input = new TextBox { Classes = { "workbenchField" }, Text = current ?? "", PlaceholderText = "#RRGGBB", FontSize = 11, MinHeight = 28,
            MinWidth = 0, Padding = new Thickness(4, 0), MaxLength = 9 };
        var colors = Select(name, Swatches, current, value =>
        {
            input.Text = value is "transparent" ? "#00000000" : value;
            change(value);
        }, value => ColorChip(MindMapColors.Brush(value), value == "transparent" ? "╱" : "·"));
        AutomationProperties.SetName(input, name + "十六进制");
        ToolTip.SetTip(input, "输入 #RRGGBB 后按 Enter 应用，清空后按 Enter 恢复自动");
        input.KeyDown += (_, e) =>
        {
            if (e.Key != Avalonia.Input.Key.Enter) return;
            e.Handled = true;
            var value = input.Text?.Trim();
            if (string.IsNullOrEmpty(value)) change(null);
            else if (value is { Length: 7 or 9 } && value[0] == '#' && MindMapColors.Brush(value) != null) change(value);
            else Commands.ShowMessage("颜色格式为 #RRGGBB 或 #AARRGGBB");
        };
        row.Children.Add(colors);
        Grid.SetColumn(input, 1);
        row.Children.Add(input);
        return Setting(name, row);
    }
}
