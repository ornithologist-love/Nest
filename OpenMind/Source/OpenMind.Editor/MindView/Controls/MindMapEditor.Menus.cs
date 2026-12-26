using global::Avalonia;
using global::Avalonia.Controls;
using global::Avalonia.Layout;
using global::Avalonia.Media;

namespace OpenMind.MindView.Controls;

public partial class MindMapEditor
{
    private Border CreateNodeToolbar()
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = GetResourceDouble(MindViewStyleKeys.ToolbarButtonSpacingResource, 4)
        };
        panel.Children.Add(CreateToolbarButton(
            MindMapNodeMenu.AddChildText,
            Geometry.Parse("M5 5h7v7H5zM12 8h5v4M17 12h2v7h-7v-7h5"),
            AddToolbarChildNode));
        panel.Children.Add(CreateToolbarButton(
            MindMapNodeMenu.AddSiblingText,
            Geometry.Parse("M4 7h6v6H4zM14 7h6v6h-6zM10 10h4M7 13v4h10v-4"),
            AddToolbarSiblingNode));
        panel.Children.Add(CreateToolbarButton(
            MindMapNodeMenu.PromoteText,
            Geometry.Parse("M5 7h14M5 12h9M5 17h5M15 13l4-4-4-4"),
            PromoteToolbarNode));
        panel.Children.Add(CreateToolbarButton(
            MindMapNodeMenu.DemoteText,
            Geometry.Parse("M5 7h14M10 12h9M14 17h5M9 13l-4-4 4-4"),
            DemoteToolbarNode));
        panel.Children.Add(CreateToolbarButton(
            MindMapNodeMenu.MoveUpText,
            Geometry.Parse("M12 19V5M6 11l6-6 6 6"),
            MoveToolbarNodeUp));
        panel.Children.Add(CreateToolbarButton(
            MindMapNodeMenu.MoveDownText,
            Geometry.Parse("M12 5v14M6 13l6 6 6-6"),
            MoveToolbarNodeDown));
        panel.Children.Add(CreateToolbarButton(
            MindMapNodeMenu.AddNoteText,
            Geometry.Parse("M21 15a2 2 0 0 1-2 2H7l-4 4V5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2z"),
            () =>
            {
                if (_toolbarNode is not null)
                {
                    ShowNoteEditor(_toolbarNode);
                }
            }));
        panel.Children.Add(CreateToolbarButton(
            MindMapNodeMenu.DeleteNodeText,
            Geometry.Parse("M3 6h18M8 6V4a2 2 0 0 1 2-2h4a2 2 0 0 1 2 2v2M19 6l-1 14a2 2 0 0 1-2 2H8a2 2 0 0 1-2-2L5 6M10 11v6M14 11v6"),
            DeleteToolbarNode));

        return new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 10, 0, 0),
            Width = GetResourceDouble(MindViewStyleKeys.ToolbarWidthResource, 272),
            Height = GetResourceDouble(MindViewStyleKeys.ToolbarHeightResource, 32),
            Padding = GetResourceThickness(MindViewStyleKeys.ToolbarPaddingResource, new Thickness(8, 3)),
            CornerRadius = GetResourceCornerRadius(MindViewStyleKeys.ToolbarCornerRadiusResource, new CornerRadius(6)),
            Background = GetResourceBrush(MindViewStyleKeys.ToolbarBackgroundBrushResource),
            BorderBrush = GetResourceBrush(MindViewStyleKeys.ToolbarBorderBrushResource),
            BorderThickness = GetResourceThickness(MindViewStyleKeys.ToolbarBorderThicknessResource, new Thickness(1)),
            BoxShadow = GetResourceBoxShadows(MindViewStyleKeys.ToolbarBoxShadowResource, "0 6 18 0 #22000000"),
            Child = panel,
            IsVisible = false
        };
    }

    private Control CreateToolbarButton(string tooltip, Geometry icon, Action action)
    {
        var iconSize = GetResourceDouble(MindViewStyleKeys.ToolbarIconSizeResource, 15);
        var path = new global::Avalonia.Controls.Shapes.Path
        {
            Data = icon,
            Stroke = GetSecondaryTextBrush(),
            StrokeThickness = 1.6,
            Fill = Brushes.Transparent,
            Stretch = Stretch.Uniform,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round
        };
        var button = new Button
        {
            Classes = { "buttonQuiet", "buttonIcon" },
            Background = Brushes.Transparent,
            Width = GetResourceDouble(MindViewStyleKeys.ToolbarButtonWidthResource, 28),
            Height = GetResourceDouble(MindViewStyleKeys.ToolbarButtonHeightResource, 24),
            MinWidth = GetResourceDouble(MindViewStyleKeys.ToolbarButtonWidthResource, 28),
            MinHeight = GetResourceDouble(MindViewStyleKeys.ToolbarButtonHeightResource, 24),
            Padding = new Thickness(0),
            Content = new Viewbox
            {
                Width = iconSize,
                Height = iconSize,
                Child = path
            }
        };
        ToolTip.SetTip(button, tooltip);
        button.Click += (_, e) =>
        {
            action();
            e.Handled = true;
        };
        return button;
    }

    private Button CreateNodeAddChildButton()
    {
        var icon = new global::Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse("M12 5v14M5 12h14"),
            Stroke = GetPrimaryTextBrush(),
            StrokeThickness = 1.8,
            Fill = Brushes.Transparent,
            Stretch = Stretch.Uniform,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round
        };
        var button = new Button
        {
            Classes = { "buttonQuiet", "buttonIcon" },
            Width = 28,
            Height = 28,
            MinWidth = 28,
            MinHeight = 28,
            Padding = new Thickness(0),
            Content = new Viewbox
            {
                Width = 14,
                Height = 14,
                Child = icon
            },
            IsVisible = false
        };
        ToolTip.SetTip(button, MindMapNodeMenu.AddChildText);
        button.Click += (_, e) =>
        {
            AddToolbarChildNode();
            e.Handled = true;
        };
        return button;
    }

    private void AddToolbarChildNode()
    {
        if (_toolbarNode is null)
        {
            return;
        }

        AddChildFromMenu(_toolbarNode);
    }

    private void AddToolbarSiblingNode()
    {
        if (_toolbarNode is null || IsRootNode(_toolbarNode))
        {
            return;
        }

        AddSiblingFromMenu(_toolbarNode);
    }

    private void PromoteToolbarNode()
    {
        if (_toolbarNode is not null)
        {
            PromoteNodeFromMenu(_toolbarNode);
        }
    }

    private void DemoteToolbarNode()
    {
        if (_toolbarNode is not null)
        {
            DemoteNodeFromMenu(_toolbarNode);
        }
    }

    private void MoveToolbarNodeUp()
    {
        if (_toolbarNode is not null)
        {
            MoveNodeUpFromMenu(_toolbarNode);
        }
    }

    private void MoveToolbarNodeDown()
    {
        if (_toolbarNode is not null)
        {
            MoveNodeDownFromMenu(_toolbarNode);
        }
    }

    private void AddChildFromMenu(MindMapNode node)
    {
        var child = Commands.AddChild(node);
        _toolbarNode = child;
        FocusNode(child);
    }

    private void AddSiblingFromMenu(MindMapNode node)
    {
        if (IsRootNode(node))
        {
            return;
        }

        var sibling = Commands.AddSibling(node);
        _toolbarNode = sibling;
        FocusNode(sibling);
    }

    private void PromoteNodeFromMenu(MindMapNode node)
    {
        if (Commands.PromoteNode(node))
        {
            _toolbarNode = node;
            FocusFrame(node);
        }
    }

    private void DemoteNodeFromMenu(MindMapNode node)
    {
        if (Commands.DemoteNode(node))
        {
            _toolbarNode = node;
            FocusFrame(node);
        }
    }

    private void MoveNodeUpFromMenu(MindMapNode node)
    {
        if (Commands.MoveNodeUp(node))
        {
            _toolbarNode = node;
            FocusFrame(node);
        }
    }

    private void MoveNodeDownFromMenu(MindMapNode node)
    {
        if (Commands.MoveNodeDown(node))
        {
            _toolbarNode = node;
            FocusFrame(node);
        }
    }

    private void DeleteNodeFromMenu(MindMapNode node)
    {
        if (IsRootNode(node))
        {
            return;
        }

        if (!Commands.SelectedNodes.Contains(node)) return;
        Commands.DeleteSelected();
        _toolbarNode = null;
        UpdateToolbarVisibility();
        FocusFrame(Commands.SelectedNodes.FirstOrDefault(), reveal: false);
    }

    private void DeleteToolbarNode()
    {
        if (_toolbarNode is null)
        {
            return;
        }

        DeleteNodeFromMenu(_toolbarNode);
    }
}
