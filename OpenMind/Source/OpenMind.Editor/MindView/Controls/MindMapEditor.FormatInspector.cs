using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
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
        sections.Children.Add(InspectorSection("主题外观", ShapeFields(look)));
        sections.Children.Add(InspectorSection("文字", TextFields(look)));
        sections.Children.Add(InspectorSection("分支连线", BranchFields(look)));
        sections.Children.Add(InspectorSection("外框", BoundaryFields(look)));
        return sections;
    }

    private Border InspectorSection(string caption, Control content) => new()
    {
        BorderBrush = GetResourceBrush("BorderDefaultBrush"), BorderThickness = new Thickness(0, 0, 0, 1),
        Padding = new Thickness(0, 0, 0, 8), Child = new StackPanel
        {
            Spacing = 1, Children = { new TextBlock { Text = caption, Classes = { "textSectionTitle" } }, content }
        }
    };

    private Control ShapeFields(TopicVisual look)
    {
        var section = Section();
        section.Children.Add(Setting("形状", Select("主题形状", Shapes, CurrentStyle.Shape, value =>
            Commands.StyleSelection(s => s with { Shape = value, Visual = s.Visual == null ? null : s.Visual with { Shape = null } }, "修改主题形状"))));
        section.Children.Add(Setting("分支配色", Select("主题配色", new[]
        {
            (TopicTone.Auto, "跟随分支"), (TopicTone.Red, "红"), (TopicTone.Orange, "橙"), (TopicTone.Gold, "金"),
            (TopicTone.Green, "绿"), (TopicTone.Teal, "青"), (TopicTone.Blue, "蓝"), (TopicTone.Purple, "紫"),
            (TopicTone.Pink, "粉"), (TopicTone.Gray, "灰")
        }, CurrentStyle.Tone, value => Commands.StyleSelection(s => s with { Tone = value }, "修改主题配色"))));
        section.Children.Add(ColorField("填充", look.Fill, value => EditVisual(v => v with { Fill = value }, "修改填充色")));
        section.Children.Add(ColorField("边框颜色", look.Border, value => EditVisual(v => v with { Border = value }, "修改边框颜色")));
        section.Children.Add(Setting("边框线型", Select("主题边框线型", Strokes, look.BorderPattern, value => EditVisual(v => v with { BorderPattern = value }, "修改边框线型"))));
        section.Children.Add(Setting("边框宽度", Select("主题边框宽度", Widths, look.BorderWidth, value => EditVisual(v => v with { BorderWidth = value }, "修改边框宽度"))));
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
            value => EditVisual(v => v with { LineClass = value }, "修改分支走线"))));
        section.Children.Add(Setting("线型", Select("分支线型", Patterns, look.LinePattern, value => EditVisual(v => v with { LinePattern = value }, "修改分支线型"))));
        section.Children.Add(Setting("粗细", Select("分支粗细", Widths, look.LineWidth, value => EditVisual(v => v with { LineWidth = value }, "修改分支粗细"))));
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
        section.Children.Add(Setting("外框线型", Select("外框线型", Strokes, frame.Pattern, value => Commands.StyleBoundary(v => v with { Pattern = value }))));
        section.Children.Add(Setting("外框宽度", Select("外框宽度", Widths, frame.Width, value => Commands.StyleBoundary(v => v with { Width = value }))));
        section.Children.Add(ColorField("外框颜色", frame.Line, value => Commands.StyleBoundary(v => v with { Line = value })));
        section.Children.Add(ColorField("外框填充", frame.Fill, value => Commands.StyleBoundary(v => v with { Fill = value })));
        return section;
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

    private static ComboBox Select<T>(string name, (T Value, string Name)[] choices, T current, Action<T> apply)
    {
        var index = Array.FindIndex(choices, item => EqualityComparer<T>.Default.Equals(item.Value, current));
        var names = choices.Select(x => x.Name).ToList();
        if (index < 0) { index = names.Count; names.Add("当前自定义值"); }
        var combo = new ComboBox { Classes = { "workbenchField" }, ItemsSource = names, SelectedIndex = index,
            MinHeight = 28, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(combo, name);
        combo.SelectionChanged += (_, _) => { if (combo.SelectedIndex >= 0 && combo.SelectedIndex < choices.Length) apply(choices[combo.SelectedIndex].Value); };
        return combo;
    }

    private Button ActionButton(string text, Action action, bool enabled = true)
    {
        var button = new Button { Content = text, Classes = { "workbenchAction" } };
        button.IsEnabled = enabled;
        button.HorizontalContentAlignment = HorizontalAlignment.Left;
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
        });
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
