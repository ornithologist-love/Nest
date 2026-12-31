using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Interactivity;

namespace OpenMind.MindView.Controls;

public partial class MindMapEditor
{
    private readonly Dictionary<MindMapNode, Button> _branchToggles = [];
    private readonly Dictionary<int, BoundaryControls> _boundaries = [];
    private sealed record BoundaryControls(Border Frame, BoundaryHeader Header, TextBlock Label);
    private sealed class BoundaryHeader : Border;
    private (int Id, MindMapTextBox Input, IMindMapEditorController Owner)? _boundaryEdit;
    private readonly StackPanel _selectionActions = new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 4, IsVisible = false
    };
    private readonly Button _boundaryAction = QuietButton(Tr("topic.addBoundary"));
    private readonly Button _deleteSelection = QuietButton(Tr("edit.delete"));
    private readonly Button _cutSelection = QuietButton(Tr("edit.cut"));

    private void BuildSelectionActions()
    {
        var copy = QuietButton(Tr("edit.copy"));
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
            FocusFrame(Commands.SelectedNodes.FirstOrDefault(), reveal: false);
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
        // Rotate only the short line connecting the node to the round button. Keep the minus sign horizontal.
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
        return BoundaryGeometry.WithToggle(bounds, center);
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
        var label = collapsed ? Tr("topic.expandBranchCount", node.Children.Count(c => !c.Layout.Floating)) : Tr("topic.collapseBranch");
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
        Rebuild(atomic: _mapOrigin != null);
    }

    private IBrush AccentTint(double opacity) => GetSelectionBrush() is ISolidColorBrush brush
        ? new SolidColorBrush(brush.Color, opacity)
        : Brushes.Transparent;

    private void UpdateDecorations()
    {
        var boundsByGroup = new Dictionary<int, (Rect Bounds, TopicInk? Ink)>();
        var comments = new Dictionary<int, string>();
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
            if (!string.IsNullOrWhiteSpace(node.Layout.BoundaryComment)) comments.TryAdd(id, node.Layout.BoundaryComment);
            if (BoundaryGeometry.IncludesDescendants(node))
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
            if (_boundaryEdit?.Id == stale) EndBoundaryEdit(commit: false);
            _canvas.Children.Remove(_boundaries[stale].Frame);
            _canvas.Children.Remove(_boundaries[stale].Header);
            _boundaries.Remove(stale);
        }
        foreach (var (id, (rect, ink)) in boundsByGroup)
        {
            var group = ink ?? PaletteColors.Center(Design.Palette);
            if (!_boundaries.TryGetValue(id, out var controls))
            {
                styles.TryGetValue(id, out var custom);
                var frame = new TopicFrame
                {
                    CornerRadius = new CornerRadius(10),
                    BorderThickness = new Thickness(custom == null ? 1.25 : 0),
                    Stroke = custom != null ? MindMapColors.Brush(custom.Line) ?? group.Edge : null, Pattern = custom?.Pattern,
                    StrokeWidth = Math.Clamp(custom?.Width ?? 1.25, 0, 12),
                    IsHitTestVisible = false,
                    ZIndex = -1
                };
                frame.SetContent();
                var label = new TextBlock { FontSize = 13, FontWeight = FontWeight.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                var header = new BoundaryHeader { Child = label, Padding = new Thickness(7, 0),
                    Background = Brushes.Transparent, ZIndex = 2 };
                header.PointerPressed += (_, e) =>
                {
                    if (e.ClickCount != 2 || !e.GetCurrentPoint(header).Properties.IsLeftButtonPressed || Commands.IsPreview) return;
                    e.Handled = true;
                    BeginBoundaryEdit(id);
                };
                controls = new BoundaryControls(frame, header, label);
                _boundaries.Add(id, controls);
                _canvas.Children.Add(frame);
                _canvas.Children.Add(header);
            }
            controls.Frame.BorderBrush = group.Edge;
            controls.Frame.Background = styles.TryGetValue(id, out var boundary) && MindMapColors.Brush(boundary.Fill) is { } fill
                ? fill : group.Boundary;
            var frameBounds = BoundaryGeometry.Frame(rect);
            var headerBounds = BoundaryGeometry.Header(frameBounds);
            PlaceRectangle(controls.Frame, frameBounds);
            PlaceRectangle(controls.Header, headerBounds);
            var comment = comments.GetValueOrDefault(id);
            controls.Header.IsHitTestVisible = !Commands.IsPreview;
            controls.Header.Cursor = Commands.IsPreview ? Cursor.Default : new Cursor(StandardCursorType.Ibeam);
            controls.Label.Text = comment ?? (Commands.IsPreview ? null : Tr("topic.addComment"));
            controls.Label.Foreground = comment == null ? GetSecondaryTextBrush() : GetPrimaryTextBrush();
            ToolTip.SetTip(controls.Header, comment ?? (Commands.IsPreview ? null : Tr("topic.editBoundaryComment")));
            if (_boundaryEdit is { } edit && edit.Id == id) PlaceRectangle(edit.Input, headerBounds);
        }
        UpdateBoundaryAction();
    }

    private void BeginBoundaryEdit(int id)
    {
        if (Commands.IsPreview || _boundaryEdit?.Id == id || !_boundaries.TryGetValue(id, out var controls)) return;
        EndBoundaryEdit(commit: true);
        var input = new MindMapTextBox
        {
            Text = _nodeFrames.Keys.FirstOrDefault(n => n.Layout.BoundaryId == id
                && !string.IsNullOrWhiteSpace(n.Layout.BoundaryComment))?.Layout.BoundaryComment,
            FontSize = 13, Padding = new Thickness(6, 0), MinWidth = 0, MinHeight = 0,
            VerticalContentAlignment = VerticalAlignment.Center, ZIndex = 4
        };
        global::Avalonia.Automation.AutomationProperties.SetName(input, Tr("topic.boundaryComment"));
        _boundaryEdit = (id, input, Commands);
        input.LostFocus += (_, _) =>
        {
            if (_boundaryEdit?.Input == input) EndBoundaryEdit(commit: true);
        };
        input.EditorKeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Enter or Key.Escape)) return;
            e.Handled = true;
            EndBoundaryEdit(commit: e.Key == Key.Enter);
            Focus();
        };
        _canvas.Children.Add(input);
        PlaceRectangle(input, new Rect(Canvas.GetLeft(controls.Header), Canvas.GetTop(controls.Header),
            controls.Header.Width, controls.Header.Height));
        input.ApplyTemplate();
        input.Focus();
        input.SelectAll();
    }

    internal bool IsEditingBoundary(object? source) => _boundaryEdit is { } edit && ReferenceEquals(edit.Input, source);

    internal void CommitBoundaryEdit() => EndBoundaryEdit(commit: true);

    private void EndBoundaryEdit(bool commit)
    {
        if (_boundaryEdit is not { } edit) return;
        _boundaryEdit = null;
        _canvas.Children.Remove(edit.Input);
        if (commit) edit.Owner.SetBoundaryComment(edit.Id, edit.Input.Text);
    }

    private Rect IncludeBoundaryFrames(Rect area)
    {
        foreach (var controls in _boundaries.Values)
        {
            var frame = controls.Frame;
            area = area.Union(new Rect(Canvas.GetLeft(frame), Canvas.GetTop(frame), frame.Width, frame.Height));
        }
        return area;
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
