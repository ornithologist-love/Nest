using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace OpenMind.MindView.Controls;

public partial class MindMapEditor
{
    private readonly Dictionary<MindMapNode, Button> _branchToggles = [];
    private readonly Dictionary<int, Border> _boundaries = [];
    private readonly StackPanel _selectionActions = new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 4, IsVisible = false
    };
    private readonly Button _boundaryAction = QuietButton("添加外框");
    private readonly Button _deleteSelection = QuietButton("删除");
    private readonly Button _cutSelection = QuietButton("剪切");

    private void BuildSelectionActions()
    {
        var copy = QuietButton("复制");
        _selectionActions.Children.Add(_cutSelection);
        _selectionActions.Children.Add(copy);
        _selectionActions.Children.Add(_boundaryAction);
        _selectionActions.Children.Add(_deleteSelection);
        ToolTip.SetTip(_cutSelection, "Ctrl+X");
        ToolTip.SetTip(copy, "Ctrl+C");
        ToolTip.SetTip(_boundaryAction, "Ctrl+Shift+B");
        ToolTip.SetTip(_deleteSelection, "Delete");
        copy.Click += async (_, _) => { await Commands.CopySelectedAsync(); Focus(); };
        _cutSelection.Click += async (_, _) =>
        {
            await Commands.CutSelectedAsync();
            FocusFrame(Commands.SelectedNodes.FirstOrDefault());
        };
        _boundaryAction.Click += (_, _) =>
        {
            Commands.ToggleBoundary();
            UpdateBoundaryAction();
            Focus();
        };
        _deleteSelection.Click += (_, _) =>
        {
            Commands.DeleteSelected();
            FocusFrame(Commands.SelectedNodes.FirstOrDefault());
        };
    }

    private Rect DisplayBounds(MindMapNode node) =>
        new(new Point(node.X, node.Y), GetRenderedNodeSize(node));

    private static BranchDirection DirectionOf(MindMapNode node) => node.Direction;

    private BranchDirection ToggleDirection(MindMapNode node)
    {
        if (node.VisibleChildren.FirstOrDefault(c => !c.Layout.Floating) is { } child) return DirectionOf(child);
        return DirectionOf(node);
    }

    private double LineWidth(MindMapNode parent) =>
        (parent.Layout.Style.Visual?.LineWidth ?? Design.Style.Visual?.LineWidth) is double width && width is >= 0 and <= 12
            ? width : IsRootNode(parent) ? 2.2 : 1.75;

    private void UpdateToggle(MindMapNode node, Button toggle)
    {
        var show = node.IsCollapsed || toggle.IsPointerOver || ReferenceEquals(node, _hoverNode)
            || SelectedNodes?.Contains(node) == true;
        ((Grid)toggle.Content!).Children[1].Opacity = show ? 1 : 0;
    }

    private Rect PlaceToggle(Button toggle, Rect bounds, BranchDirection direction)
    {
        var inset = _branchJunctions.GetValueOrDefault(((MindMapNode)toggle.DataContext!, direction), BranchGeometry.ToggleDistance);
        var center = direction.Anchor(bounds, inset);
        Canvas.SetLeft(toggle, center.X - toggle.Width / 2);
        Canvas.SetTop(toggle, center.Y - toggle.Height / 2);
        // 只转连接节点和圆钮的短线，减号保持水平。
        var stem = (Border)((Grid)toggle.Content!).Children[0];
        var thickness = LineWidth((MindMapNode)toggle.DataContext!);
        var collapsed = ((MindMapNode)toggle.DataContext!).IsCollapsed;
        stem.IsVisible = collapsed;
        stem.Width = direction.IsVertical() ? thickness : inset;
        stem.Height = direction.IsVertical() ? inset : thickness;
        stem.HorizontalAlignment = direction switch
        {
            BranchDirection.Right => HorizontalAlignment.Left,
            BranchDirection.Left => HorizontalAlignment.Right,
            _ => HorizontalAlignment.Center
        };
        stem.VerticalAlignment = direction switch
        {
            BranchDirection.Down => VerticalAlignment.Top,
            BranchDirection.Up => VerticalAlignment.Bottom,
            _ => VerticalAlignment.Center
        };
        return bounds.Union(new Rect(center.X - 7, center.Y - 7, 14, 14));
    }

    private Button CreateBranchToggle(MindMapNode node)
    {
        var collapsed = node.IsCollapsed;
        var accent = _inks[node].Line;
        var button = new Button
        {
            Classes = { "buttonQuiet", "buttonIcon" },
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            MinWidth = 0,
            MinHeight = 0,
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = new Cursor(StandardCursorType.Hand),
            Focusable = false,
            ZIndex = 3,
            DataContext = node,
            Template = new FuncControlTemplate<Button>((owner, _) => new ContentPresenter
            {
                Content = owner.Content, Background = Brushes.Transparent,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            }),
            Content = new Grid
            {
                Width = 20, Height = 20, Children =
                {
                    new Border
                    {
                        Height = 1.6, Width = 10, Background = accent, IsHitTestVisible = false,
                        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center
                    },
                    new Border
                    {
                        Width = 14, Height = 14,
                        Background = collapsed ? accent : _canvas.Background,
                        CornerRadius = new CornerRadius(7),
                        BorderThickness = new Thickness(1),
                        BorderBrush = accent,
                        Child = new PathIcon
                        {
                            Foreground = collapsed ? _canvas.Background : accent,
                            Width = 8,
                            Height = collapsed ? 8 : 1.5,
                            Data = Geometry.Parse(collapsed
                                ? "M0 3.25 H3.25 V0 H4.75 V3.25 H8 V4.75 H4.75 V8 H3.25 V4.75 H0 Z"
                                : "M0 0 H8 V1.5 H0 Z")
                        }
                    }
                }
            }
        };
        button.PointerEntered += (_, _) => UpdateToggle(node, button);
        button.PointerExited += (_, _) => UpdateToggle(node, button);
        UpdateToggle(node, button);
        var label = collapsed ? $"展开分支（{node.Children.Count(c => !c.Layout.Floating)} 个子主题）" : "折叠分支";
        ToolTip.SetTip(button, label);
        global::Avalonia.Automation.AutomationProperties.SetName(button, label);
        button.Click += (_, e) =>
        {
            e.Handled = true;
            Commands.ToggleCollapse(node);
            FocusFrame(node);
        };
        _canvas.Children.Add(button);
        return button;
    }

    private (MindMapNode Node, Point Center)? _foldAnchor;

    private void RebuildBranch(MindMapNode node)
    {
        _foldAnchor = (node, DisplayBounds(node).Center);
        Rebuild();
    }

    private IBrush AccentTint(double opacity) => GetSelectionBrush() is ISolidColorBrush brush
        ? new SolidColorBrush(brush.Color, opacity)
        : Brushes.Transparent;

    private void UpdateDecorations()
    {
        var boundsByGroup = new Dictionary<int, (Rect Bounds, TopicInk? Ink)>();
        var styles = new Dictionary<int, OpenMind.Formats.XMind.BoundaryVisual>();
        Rect IncludeDescendants(MindMapNode node, Rect rect)
        {
            foreach (var child in node.VisibleChildren)
                if (!child.Layout.Floating && _nodeFrames.ContainsKey(child)) rect = IncludeDescendants(child, rect.Union(DisplayBounds(child)));
            return rect;
        }
        foreach (var node in _nodeFrames.Keys)
        {
            var bounds = DisplayBounds(node);
            if (node.HasBranches)
            {
                if (!_branchToggles.TryGetValue(node, out var toggle))
                    _branchToggles[node] = toggle = CreateBranchToggle(node);
                bounds = PlaceToggle(toggle, bounds, ToggleDirection(node));
            }

            var id = node.Layout.BoundaryId;
            if (id == 0) continue;
            if (node.Layout.Style.Visual?.Boundary is { } style) styles[id] = style;
            if (node.Layout.Floating || node.Layout.Style.Visual?.Boundary != null)
            {
                bounds = IncludeDescendants(node, bounds);
            }
            var ink = _inks[node];
            boundsByGroup[id] = boundsByGroup.TryGetValue(id, out var previous)
                ? (previous.Bounds.Union(bounds), ReferenceEquals(previous.Ink, ink) ? ink : null)
                : (bounds, ink);
        }

        foreach (var stale in _boundaries.Keys.Where(id => !boundsByGroup.ContainsKey(id)).ToArray())
        {
            _canvas.Children.Remove(_boundaries[stale]);
            _boundaries.Remove(stale);
        }
        foreach (var (id, (rect, ink)) in boundsByGroup)
        {
            var group = ink ?? PaletteColors.Center(Design.Palette);
            if (!_boundaries.TryGetValue(id, out var frame))
            {
                styles.TryGetValue(id, out var custom);
                frame = new TopicFrame
                {
                    CornerRadius = new CornerRadius(10),
                    BorderThickness = new Thickness(custom == null ? 1.25 : 0),
                    Stroke = custom != null ? MindMapColors.Brush(custom.Line) ?? group.Edge : null, Pattern = custom?.Pattern,
                    StrokeWidth = Math.Clamp(custom?.Width ?? 1.25, 0, 12),
                    IsHitTestVisible = false,
                    ZIndex = -1
                };
                ((TopicFrame)frame).SetContent();
                _boundaries.Add(id, frame);
                _canvas.Children.Add(frame);
            }
            frame.BorderBrush = group.Edge;
            frame.Background = styles.TryGetValue(id, out var boundary) && MindMapColors.Brush(boundary.Fill) is { } fill
                ? fill : group.Boundary;
            PlaceRectangle(frame, rect.Inflate(new Thickness(10, 10)));
        }
        UpdateBoundaryAction();
    }

    private static void PlaceRectangle(Control control, Rect bounds)
    {
        Canvas.SetLeft(control, bounds.X);
        Canvas.SetTop(control, bounds.Y);
        control.Width = bounds.Width;
        control.Height = bounds.Height;
    }

    private void UpdateBoundaryAction()
    {
        var count = SelectedNodes?.Count ?? 0;
        _selectionActions.IsVisible = !_isDraggingNode && !_isSelecting && count > 0
            && (count > 1 || _showBoundaryAction);
        if (!_selectionActions.IsVisible) return;
        _nodeToolbar.IsVisible = false;
        _nodeAddChildButton.IsVisible = false;
        _boundaryAction.Content = Commands.BoundaryCommandText;
        _deleteSelection.IsEnabled = _cutSelection.IsEnabled = Commands.CanDeleteSelectedNode;
    }
}
