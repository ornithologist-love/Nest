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
        [(TopicShape.Auto,Tr("format.auto")), (TopicShape.Rounded,Tr("format.rounded")), (TopicShape.Rectangle,Tr("format.rectangle")), (TopicShape.Capsule,Tr("format.capsule")),
         (TopicShape.Solid,Tr("format.solid")), (TopicShape.Underline,Tr("format.underline")), (TopicShape.Plain,Tr("format.plain")), (TopicShape.Circle,Tr("format.circle")),
         (TopicShape.Diamond,Tr("format.diamond")), (TopicShape.Hexagon,Tr("format.hexagon"))];
    private static readonly (string?, string)[] Patterns =
        [(null,Tr("format.auto")), ("solid",Tr("format.solidLine")), ("dash",Tr("map.line.dashed")), ("dot",Tr("format.dotted")), ("dash-dot",Tr("format.dashDot"))];
    private static readonly (string?, string)[] Strokes = [.. Patterns, ("handdrawn-solid",Tr("format.handDrawn"))];
    private static readonly (double?, string)[] Widths =
        [(null,Tr("format.auto")), (0,Tr("format.none")), (.75,"0.75 px"), (1,"1 px"), (1.5,"1.5 px"), (2,"2 px"), (3,"3 px"), (4,"4 px"), (6,"6 px")];
    private static readonly (string?, string)[] Routes =
        [(null,Tr("format.followMap")), ("curve",Tr("map.line.curve")), ("straight",Tr("map.line.straight")), ("elbow",Tr("map.line.elbow")), ("roundedelbow",Tr("map.line.roundedElbow")), ("roundedfold",Tr("map.line.roundedFold"))];
    private static readonly (string? Color, string Name)[] Swatches =
        [(null,Tr("format.auto")), ("transparent",Tr("format.transparent")), ("#F5F5F4",Tr("format.white")), ("#242625",Tr("format.ink")), ("#D6495C",Tr("format.red")),
         ("#DA7C3D",Tr("format.orange")), ("#BD912D",Tr("format.gold")), ("#36875C",Tr("format.green")), ("#148E92",Tr("format.teal")), ("#4B7DDA",Tr("format.blue")), ("#8463C8",Tr("format.purple")), ("#BA648A",Tr("format.pink"))];

    internal Control CreateTopicStyleFields()
    {
        var look = CurrentStyle.Visual ?? new TopicVisual();
        var sections = new StackPanel { Spacing = 13, Margin = new Thickness(0, 2, 0, 10) };
        sections.Children.Add(InspectorSection(Tr("format.preview"), CurrentAppearancePreview(look)));
        sections.Children.Add(InspectorSection(Tr("format.topicLook"), ShapeFields(look)));
        sections.Children.Add(InspectorSection(Tr("format.text"), TextFields(look)));
        sections.Children.Add(InspectorSection(Tr("format.branchLines"), BranchFields(look)));
        sections.Children.Add(InspectorSection(Tr("format.boundary"), BoundaryFields(look)));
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
        section.Children.Add(Label(Tr("format.shape"), 12));
        var shapes = new UniformGrid { Columns = 5 };
        foreach (var (shape, name) in Shapes)
        {
            var active = CurrentStyle.Shape == shape;
            var tile = PreviewButton(name, ShapeSample(shape, PreviewInk, sampleWidth: 42), active, () =>
                Commands.StyleSelection(s => s with { Shape = shape, Visual = s.Visual == null ? null : s.Visual with { Shape = null } }, Tr("history.topicShape")));
            tile.Height = 48;
            tile.Margin = new Thickness(0, 0, 4, 4);
            shapes.Children.Add(tile);
        }
        section.Children.Add(shapes);
        section.Children.Add(Label(Tr("format.branchColor"), 12));
        var tones = new UniformGrid { Columns = 5 };
        foreach (var (tone, name) in new[]
        {
            (TopicTone.Auto, Tr("format.followBranch")), (TopicTone.Red, Tr("format.red")), (TopicTone.Orange, Tr("format.orange")), (TopicTone.Gold, Tr("format.gold")),
            (TopicTone.Green, Tr("format.green")), (TopicTone.Teal, Tr("format.teal")), (TopicTone.Blue, Tr("format.blue")), (TopicTone.Purple, Tr("format.purple")),
            (TopicTone.Pink, Tr("format.pink")), (TopicTone.Gray, Tr("format.gray"))
        })
        {
            var color = tone == TopicTone.Auto ? PreviewInk.Line : PaletteColors.Tone(tone).Line;
            var tile = PreviewButton(name, ColorChip(color, tone == TopicTone.Auto ? "A" : null), CurrentStyle.Tone == tone,
                () => Commands.StyleSelection(s => s with { Tone = tone }, Tr("history.topicTone")), showLabel: false);
            tile.Height = 26;
            tile.Margin = new Thickness(0, 0, 4, 4);
            tones.Children.Add(tile);
        }
        section.Children.Add(tones);
        section.Children.Add(ColorField(Tr("format.fill"), look.Fill, value => EditVisual(v => v with { Fill = value }, Tr("history.fill"))));
        section.Children.Add(ColorField(Tr("format.borderColor"), look.Border, value => EditVisual(v => v with { Border = value }, Tr("history.borderColor"))));
        section.Children.Add(Setting(Tr("format.borderStyle"), Select(Tr("format.topicBorderStyle"), Strokes, look.BorderPattern, value => EditVisual(v => v with { BorderPattern = value }, Tr("history.borderStyle")), value => StrokeSample(value))));
        section.Children.Add(Setting(Tr("format.borderWidth"), Select(Tr("format.topicBorderWidth"), Widths, look.BorderWidth, value => EditVisual(v => v with { BorderWidth = value }, Tr("history.borderWidth")), value => StrokeSample(null, value))));
        section.Children.Add(ActionButton(Tr("format.resetTopic"), () =>
        {
            Commands.StyleSelection(s => s with
            {
                Shape = TopicShape.Auto, Tone = TopicTone.Auto, Visual = s.Visual is not { } v ? null : v with
                { Fill = null, Text = null, Border = null, BorderWidth = null, BorderPattern = null, Shape = null,
                  FontFamily = null, FontSize = null, FontWeight = null, FontStyle = null, Alignment = null }
            }, Tr("format.resetTopic"));

        }));
        return section;
    }

    private Control TextFields(TopicVisual look)
    {
        var section = Section();
        section.Children.Add(Setting(Tr("format.font"), Select(Tr("format.topicFont"), new (string?, string)[]
            { (null,Tr("format.default")), ("Microsoft YaHei UI",Tr("format.yahei")), ("Segoe UI","Segoe UI"), ("Consolas","Consolas") }, look.FontFamily,
            value => EditVisual(v => v with { FontFamily = value }, Tr("history.topicFont")))));
        section.Children.Add(Setting(Tr("format.size"), Select(Tr("format.topicSize"), new (double?, string)[]
            { (null,Tr("format.auto")), (11,"11"), (12,"12"), (14,"14"), (16,"16"), (18,"18"), (20,"20"), (24,"24"), (28,"28"), (32,"32") }, look.FontSize,
            value => EditVisual(v => v with { FontSize = value }, Tr("history.topicSize")))));
        section.Children.Add(Setting(Tr("format.weight"), Select(Tr("format.topicWeight"), new (string?, string)[]
            { (null,Tr("format.auto")), ("normal",Tr("format.regular")), ("600",Tr("format.semibold")), ("bold",Tr("format.bold")) }, look.FontWeight, value => EditVisual(v => v with { FontWeight = value }, Tr("history.topicWeight")))));
        section.Children.Add(Setting(Tr("format.style"), Select(Tr("format.topicStyle"), new (string?, string)[] { (null,Tr("format.normal")), ("italic",Tr("format.italic")) }, look.FontStyle,
            value => EditVisual(v => v with { FontStyle = value }, Tr("history.topicItalic")))));
        section.Children.Add(Setting(Tr("format.align"), Select(Tr("format.topicAlign"), new (string?, string)[]
            { (null,Tr("format.auto")), ("left",Tr("format.alignLeft")), ("center",Tr("format.alignCenter")), ("right",Tr("format.alignRight")) }, look.Alignment,
            value => EditVisual(v => v with { Alignment = value }, Tr("history.topicAlign")))));
        section.Children.Add(ColorField(Tr("format.textColor"), look.Text, value => EditVisual(v => v with { Text = value }, Tr("history.textColor"))));
        section.Children.Add(ActionButton(Tr("format.applySiblings"), () => Commands.CopyFormatting(false), Commands.SelectedNodes.Count == 1));
        section.Children.Add(ActionButton(Tr("format.applyChildren"), () => Commands.CopyFormatting(true), Commands.SelectedNodes.Count == 1));
        return section;
    }

    private Control BranchFields(TopicVisual look)
    {
        var section = Section();
        section.Children.Add(Label(Tr("format.outgoingLines"), 11));
        section.Children.Add(Setting(Tr("format.route"), Select(Tr("format.branchRoute"), Routes, look.LineClass?.Split('.').Last().ToLowerInvariant(),
            value => EditVisual(v => v with { LineClass = value }, Tr("history.branchRoute")), value => RouteSample(value))));
        section.Children.Add(Setting(Tr("format.lineStyle"), Select(Tr("format.branchLineStyle"), Patterns, look.LinePattern, value => EditVisual(v => v with { LinePattern = value }, Tr("history.branchLineStyle")), value => StrokeSample(value))));
        section.Children.Add(Setting(Tr("format.thickness"), Select(Tr("format.branchThickness"), Widths, look.LineWidth, value => EditVisual(v => v with { LineWidth = value }, Tr("history.branchThickness")), value => StrokeSample(null, value))));
        section.Children.Add(ColorField(Tr("format.branchLineColor"), look.LineColor, value => EditVisual(v => v with { LineColor = value }, Tr("history.branchLineColor"))));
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
            section.Children.Add(Label(Tr("format.needBoundary"), 11));
            return section;
        }
        var frame = look.Boundary ?? new BoundaryVisual(null, null, null, null);
        section.Children.Add(Setting(Tr("format.boundaryStyle"), Select(Tr("format.boundaryStyle"), Strokes, frame.Pattern, value => Commands.StyleBoundary(v => v with { Pattern = value }), value => StrokeSample(value))));
        section.Children.Add(Setting(Tr("format.boundaryWidth"), Select(Tr("format.boundaryWidth"), Widths, frame.Width, value => Commands.StyleBoundary(v => v with { Width = value }), value => StrokeSample(null, value))));
        section.Children.Add(ColorField(Tr("format.boundaryColor"), frame.Line, value => Commands.StyleBoundary(v => v with { Line = value })));
        section.Children.Add(ColorField(Tr("format.boundaryFill"), frame.Fill, value => Commands.StyleBoundary(v => v with { Fill = value })));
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
        row.Children.Add(ShapeSample(CurrentStyle.Shape, PreviewInk, Tr("defaults.topic"), sampleWidth: 85, visual: look));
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
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("96,*"), ColumnSpacing = 7 };
        row.Children.Add(Label(name, 12));
        Grid.SetColumn(field, 1);
        row.Children.Add(field);
        return row;
    }

    private static ComboBox Select<T>(string name, (T Value, string Name)[] choices, T current, Action<T> apply, Func<T, Control>? preview = null)
    {
        var index = Array.FindIndex(choices, item => EqualityComparer<T>.Default.Equals(item.Value, current));
        var names = choices.ToList();
        if (index < 0) { index = names.Count; names.Add((current, Tr("format.custom"))); }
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
        AutomationProperties.SetName(input, Tr("format.hexName", name));
        ToolTip.SetTip(input, Tr("format.hexHint"));
        input.KeyDown += (_, e) =>
        {
            if (e.Key != Avalonia.Input.Key.Enter) return;
            e.Handled = true;
            var value = input.Text?.Trim();
            if (string.IsNullOrEmpty(value)) change(null);
            else if (value is { Length: 7 or 9 } && value[0] == '#' && MindMapColors.Brush(value) != null) change(value);
            else Commands.ShowMessage(Tr("format.hexInvalid"));
        };
        row.Children.Add(colors);
        Grid.SetColumn(input, 1);
        row.Children.Add(input);
        return Setting(name, row);
    }
}
