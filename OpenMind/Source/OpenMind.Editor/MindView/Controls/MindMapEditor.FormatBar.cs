using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace OpenMind.MindView.Controls;

public partial class MindMapEditor
{
    private readonly Border _formatBar = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
        Margin = new Thickness(0, 10, 0, 0), Padding = new Thickness(5, 4),
        CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1),
        BoxShadow = BoxShadows.Parse("0 3 13 0 #190D1930")
    };
    private readonly StackPanel _topicTools = Row(1);
    private ContentControl? _formatToolsHost;
    private Flyout? _activeToolsFlyout;
    internal event Action<bool>? TopicInspectorRequested;
    internal event Action? TopicSelectionReaffirmed;
    private readonly List<TextBlock> _formatLabels = [];

    private static StackPanel Row(double spacing) => new()
    {
        Orientation = Orientation.Horizontal, Spacing = spacing, VerticalAlignment = VerticalAlignment.Center
    };

    private static TextBlock Label(string text, double size = 13) =>
        new() { Text = text, FontSize = size, VerticalAlignment = VerticalAlignment.Center };

    private Border Divider() => new()
    {
        Width = 1, Height = 16, Margin = new Thickness(4, 0),
        Background = GetResourceBrush("DividerBrush"), VerticalAlignment = VerticalAlignment.Center
    };

    private void BuildFormatBar()
    {
        if ((_formatToolsHost?.Content ?? _formatBar.Child) is StackPanel previous) previous.Children.Clear();
        _formatBar.Child = null;
        _topicTools.Children.Clear();
        _formatLabels.Clear();
        var bar = Row(1);
        bar.Children.Add(FloatingTool(Tr("toolbar.templates"), Icon.Grid, TemplatePicker));
        bar.Children.Add(FloatingTool(Tr("toolbar.layout"), Icon.OrganizationHorizontal, DesignPicker));
        bar.Children.Add(Divider());
        _topicTools.Children.Add(FloatingTool(Tr("toolbar.format"), Icon.PaintBrush, () => TopicInspectorRequested?.Invoke(true)));
        _topicTools.Children.Add(FloatingTool(Tr("toolbar.more"), Icon.MoreHorizontal, ExtrasPicker, label: false, hint: Tr("toolbar.moreHint")));
        bar.Children.Add(_topicTools);
        _formatBar.Background = GetResourceBrush("BgSurfaceBrush");
        _formatBar.BorderBrush = GetResourceBrush("DividerBrush");
        if (_formatToolsHost is { } host) host.Content = bar;
        else _formatBar.Child = bar;
        ArrangeFormatBar();
        RefreshFormatBar();
        UpdateFormatLabels();
    }

    internal void HostFormatTools(ContentControl host)
    {
        _formatToolsHost = host;
        _viewport.Children.Remove(_formatBar);
        host.SizeChanged += (_, _) => UpdateFormatLabels();
        BuildFormatBar();
    }

    private void UpdateFormatLabels()
    {
        var show = _formatToolsHost == null || _formatToolsHost.MaxWidth >= 220;
        foreach (var label in _formatLabels) label.IsVisible = show;
    }

    private void ArrangeFormatBar()
    {
        var isHosted = _formatToolsHost is not null;
        var inline = isHosted || _viewport.Bounds.Width >= 890;
        foreach (var actions in new Control[] { _nodeToolbar, _selectionActions })
        {
            actions.VerticalAlignment = VerticalAlignment.Top;
            actions.HorizontalAlignment = inline ? HorizontalAlignment.Right : HorizontalAlignment.Center;
            actions.Margin = isHosted ? new Thickness(0, 51, 10, 0)
                : inline ? new Thickness(0, 14, 16, 0) : new Thickness(0, 60, 0, 0);
        }
    }

    private void RefreshFormatBar() => _topicTools.IsEnabled = SelectedNodes?.Count > 0;

    private Button CreateFloatingTool(string text, Icon icon, bool label, string? hint)
    {
        var face = Row(5);
        face.Children.Add(new FluentIcon { Icon = icon, IconSize = IconSize.Size16, Width = 16, Height = 16 });
        if (label)
        {
            var caption = Label(text, 12);
            face.Children.Add(caption);
            _formatLabels.Add(caption);
        }
        var button = new Button { Content = face, Classes = { "workbenchAction" } };
        ToolTip.SetTip(button, hint ?? text);
        AutomationProperties.SetName(button, hint ?? text);
        return button;
    }

    private Button FloatingTool(string text, Icon icon, Action action)
    {
        var button = CreateFloatingTool(text, icon, true, Tr("toolbar.topicStyle"));
        button.Click += (_, _) => { _activeToolsFlyout?.Hide(); action(); };
        return button;
    }

    private Button FloatingTool(string text, Icon icon, Func<Flyout, Control> picker, bool label = true, string? hint = null)
    {
        var button = CreateFloatingTool(text, icon, label, hint);
        Flyout? opened = null;
        button.Click += (_, e) =>
        {
            e.Handled = true;
            if (opened is { IsOpen: true }) { opened.Hide(); return; }
            _activeToolsFlyout?.Hide();
            var flyout = new Flyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
            flyout.FlyoutPresenterClasses.Add("workbenchPopup");
            flyout.Content = picker(flyout);
            opened = _activeToolsFlyout = flyout;
            button.Classes.Add("workbenchOpen");
            flyout.Closed += (_, _) =>
            {
                button.Classes.Remove("workbenchOpen");
                opened = null;
                if (ReferenceEquals(_activeToolsFlyout, flyout)) _activeToolsFlyout = null;
            };
            flyout.ShowAt(button);
        };
        return button;
    }

    private Control DesignPicker(Flyout flyout)
    {
        var tabs = new TabControl
        {
            MinWidth = 320, SelectedIndex = 0,
            Items = { InspectorTab(Tr("map.arrange"), ArrangementPicker(flyout)), InspectorTab(Tr("map.palette"), PalettePicker(flyout)), InspectorTab(Tr("map.lines"), LinePicker(flyout)) }
        };
        tabs.Classes.Add("workspaceTabs");
        return tabs;
    }

    private Control ExtrasPicker(Flyout flyout)
    {
        var tabs = new TabControl
        {
            SelectedIndex = 0,
            Items = { InspectorTab(Tr("topic.emoji"), EmojiPicker(flyout)), InspectorTab(Tr("topic.picture"), PicturePicker(flyout)), InspectorTab(Tr("topic.badge"), BadgePicker(flyout)) }
        };
        tabs.Classes.Add("workspaceTabs");
        return tabs;
    }

    private static Button QuietButton(object content) => new()
    {
        Classes = { "buttonQuiet", "buttonSmall" },
        MinHeight = 0, MinWidth = 0, Height = 30,
        BorderThickness = new Thickness(0), Margin = new Thickness(0), Padding = new Thickness(6, 0),
        CornerRadius = new CornerRadius(5), Content = content,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Center,
        VerticalContentAlignment = VerticalAlignment.Center,
        Cursor = new Cursor(StandardCursorType.Hand)
    };

    private static Button DesignButton(object content) => new()
    {
        Content = content, Classes = { "workbenchAction" }, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        HorizontalAlignment = HorizontalAlignment.Stretch
    };

    private Button Choice(Flyout menu, string name, Control preview, bool selected, Action pick)
    {
        var button = DesignButton(selected && preview is not Grid
            ? new Border { Child = preview, CornerRadius = new CornerRadius(4), Background = GetResourceBrush("BgSelectedBrush") }
            : preview);
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
        button.Click += (_, _) => { menu.Hide(); pick(); };
        return button;
    }

    private Control PalettePicker(Flyout menu)
    {
        var grid = new UniformGrid { Columns = 2 };
        string[] names = [Tr("map.palette.rainbow"), Tr("map.palette.ocean"), Tr("map.palette.forest"), Tr("map.palette.sunset"), Tr("map.palette.mono"), Tr("map.palette.pastel"), Tr("map.palette.indigo"), Tr("map.palette.clay")];
        foreach (var palette in Enum.GetValues<MapPalette>())
        {
            var name = names[(int)palette];
            var face = Row(4);
            for (var slot = 1; slot <= 4; slot++)
                face.Children.Add(new Border { Width = 9, Height = 9, CornerRadius = new CornerRadius(3),
                    Background = PaletteColors.Branch(palette, slot).Line });
            face.Children.Add(Label(name, 12));
            grid.Children.Add(Choice(menu, name, face, palette == Design.Palette, () => Commands.SetPalette(palette)));
        }
        return grid;
    }

    private Control LinePicker(Flyout menu)
    {
        var panel = Section();
        var grid = new UniformGrid { Columns = 3 };
        string[] names = [Tr("map.line.curve"), Tr("map.line.straight"), Tr("map.line.elbow"), Tr("map.line.dashed"), Tr("map.line.roundedElbow"), Tr("map.line.roundedFold")];
        foreach (var line in Enum.GetValues<BranchLine>())
        {
            var name = names[(int)line];
            var face = Row(5);
            face.Children.Add(new ShapePath { Width = 28, Height = 12, Stretch = Stretch.Fill,
                Stroke = GetSecondaryTextBrush(), StrokeThickness = 1.5,
                StrokeDashArray = line == BranchLine.Dashed ? [3, 2] : null,
                Data = BranchGeometry.Create(new Point(0, 11), new Point(25, 0), line) });
            face.Children.Add(Label(name, 12));
            grid.Children.Add(Choice(menu, name, face, line == Design.Line, () => Commands.SetLine(line)));
        }
        panel.Children.Add(grid);
        panel.Children.Add(Setting(Tr("map.defaultLine"), Select(Tr("map.defaultLineStyle"), Patterns, Design.Style.Visual?.LinePattern,
            value => Commands.StyleMap(v => v with { LinePattern = value }, Tr("history.mapLineStyle")))));
        panel.Children.Add(Setting(Tr("map.defaultWidth"), Select(Tr("map.defaultLineWidth"), Widths, Design.Style.Visual?.LineWidth,
            value => Commands.StyleMap(v => v with { LineWidth = value }, Tr("history.mapLineWidth")))));
        return panel;
    }
}
