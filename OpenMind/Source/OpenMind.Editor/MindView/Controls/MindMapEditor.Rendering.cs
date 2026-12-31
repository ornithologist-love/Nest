using global::Avalonia;
using global::Avalonia.Animation;
using global::Avalonia.Controls;
using global::Avalonia.Input;
using global::Avalonia.Interactivity;
using global::Avalonia.Layout;
using global::Avalonia.Media;
using global::Avalonia.Threading;
using System.Collections.Specialized;
using System.ComponentModel;

namespace OpenMind.MindView.Controls;

public partial class MindMapEditor
{
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == RootsProperty)
        {
            Rebuild();
        }
        else if (change.Property == SelectedNodesProperty)
        {
            ApplySelectionState();
            UpdateToolbarVisibility();
        }
        else if (change.Property == SelectedNodeProperty)
        {
            CollapseEmptyNoteEditorsExcept(SelectedNode);
            if (!ReferenceEquals(_toolbarNode, SelectedNode))
            {
                _toolbarNode = null;
            }

            ApplySelectionState();
            UpdateToolbarVisibility();
        }
        else if (IsTextProperty(change.Property))
        {
            RecreateNodeChrome();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachTopLevelKeyTracking();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachTopLevelKeyTracking();
        base.OnDetachedFromVisualTree(e);
    }

    private void AttachTopLevelKeyTracking()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (ReferenceEquals(_topLevel, topLevel))
        {
            return;
        }

        DetachTopLevelKeyTracking();
        _topLevel = topLevel;
        _topLevel?.AddHandler(KeyDownEvent, HandleKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        _topLevel?.AddHandler(KeyUpEvent, HandleKeyUp, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void DetachTopLevelKeyTracking()
    {
        if (_topLevel is null)
        {
            return;
        }

        _topLevel.RemoveHandler(KeyDownEvent, HandleKeyDown);
        _topLevel.RemoveHandler(KeyUpEvent, HandleKeyUp);
        _topLevel = null;
        _isSpacePressed = false;
        CancelInteraction();
        StopCanvasPan();
    }

    private void Rebuild(bool atomic = false)
    {
        EndBoundaryEdit(commit: false);
        CancelInteraction();
        _showBoundaryAction = false;
        _branchToggles.Clear();
        _boundaries.Clear();
        var version = ++_rebuildVersion;
        _isRebuildingVisuals = false;
        DetachTreeSubscriptions();

        _canvas.Children.Clear();
        _connectorLayer.Children.Clear();
        _branchStems.Clear();
        _branchJunctions.Clear();
        _connectorLayer.Clip = null;
        _canvas.Children.Add(_connectorLayer);
        _nodeFrames.Clear();
        ApplyTheme();
        _inks.Clear();
        _metrics.Clear();
        _titleEditors.Clear();
        _noteEditors.Clear();
        _noteFrames.Clear();
        _referenceActions.Clear();
        _connectors.Clear();
        _hoverNode = null;

        if (Roots is null)
        {
            return;
        }

        Roots.CollectionChanged += HandleTreeStructureChanged;
        _observedCollections.Add(Roots);

        var connectorWork = new List<ConnectorWorkItem>();
        var nodeWork = new List<MindMapNode>();
        foreach (var root in Roots)
        {
            WatchNode(root);
            CollectVisualWork(root, nodeWork, connectorWork);
        }

        _isRebuildingVisuals = true;
        RenderRebuildBatch(version, connectorWork, nodeWork, connectorIndex: 0, nodeIndex: 0, atomic);
    }

    private void CollectVisualWork(
        MindMapNode node,
        ICollection<MindMapNode> nodeWork,
        ICollection<ConnectorWorkItem> connectorWork)
    {
        nodeWork.Add(node);
        foreach (var child in node.VisibleChildren)
        {
            if (!child.Layout.Floating) connectorWork.Add(new ConnectorWorkItem(node, child));
            CollectVisualWork(child, nodeWork, connectorWork);
        }
    }

    private void RenderRebuildBatch(
        int version,
        IReadOnlyList<ConnectorWorkItem> connectorWork,
        IReadOnlyList<MindMapNode> nodeWork,
        int connectorIndex,
        int nodeIndex, bool atomic)
    {
        if (version != _rebuildVersion)
        {
            return;
        }

        var connectorLimit = atomic ? connectorWork.Count : Math.Min(connectorWork.Count, connectorIndex + RebuildConnectorBatchSize);
        for (var i = connectorIndex; i < connectorLimit; i++)
        {
            AddConnector(connectorWork[i].Parent, connectorWork[i].Child);
        }

        connectorIndex = connectorLimit;
        if (connectorIndex >= connectorWork.Count)
        {
            var nodeLimit = atomic ? nodeWork.Count : Math.Min(nodeWork.Count, nodeIndex + RebuildNodeBatchSize);
            for (var i = nodeIndex; i < nodeLimit; i++)
            {
                if (!_nodeFrames.ContainsKey(nodeWork[i])) AddNodeVisual(nodeWork[i]);
            }

            nodeIndex = nodeLimit;
        }

        if (connectorIndex < connectorWork.Count || nodeIndex < nodeWork.Count)
        {
            Dispatcher.UIThread.Post(
                () => RenderRebuildBatch(version, connectorWork, nodeWork, connectorIndex, nodeIndex, atomic),
                DispatcherPriority.Background);
            return;
        }

        AlignTopicColumns();
        _canvas.Children.Add(_marquee);
        _canvas.Children.Add(_treeDropIndicator);
        _canvas.Children.Add(_nodeDragGhost);
        _canvas.Children.Add(_nodeAddChildButton);
        _isRebuildingVisuals = false;
        ScheduleGeometryUpdate();
        UpdateToolbarVisibility();
        ApplySelectionState();
    }

    private void AlignTopicColumns()
    {
        var align = Design.Style.Visual?.AlignLevels == true;
        MindMapNode TreeRoot(MindMapNode node)
        {
            while (!node.Layout.Floating && FindParent(node) is { } parent) node = parent;
            return node;
        }
        foreach (var group in _nodeFrames.Keys.GroupBy(n => (TreeRoot(n), GetNodeLevel(n))))
        {
            if (!align && !group.Any(IsCircle)) continue;
            double widest = 0;
            foreach (var node in group)
            {
                var frame = _nodeFrames[node];
                frame.Measure(Size.Infinity);
                widest = Math.Max(widest, frame.DesiredSize.Width);
            }
            foreach (var node in group)
            {
                var frame = _nodeFrames[node];
                if (align) frame.MinWidth = Math.Min(widest, frame.MaxWidth);
                if (!IsCircle(node)) continue;
                var diameter = Math.Max(frame.MinWidth, Math.Max(frame.DesiredSize.Width, frame.DesiredSize.Height));
                frame.MinHeight = frame.MinWidth = Math.Min(frame.MaxWidth, diameter);
                frame.CornerRadius = new CornerRadius(diameter / 2);
                if (frame.Child is Control child) child.VerticalAlignment = VerticalAlignment.Center;
            }
        }

        static bool IsCircle(MindMapNode n) => n.Layout.Style.Shape == TopicShape.Circle || n.Layout.Style.Visual?.Shape is
            "org.xmind.topicShape.circle.compact" or "org.xmind.topicShape.circle";
    }

    private void DetachTreeSubscriptions()
    {
        foreach (var node in _observedNodes.Keys)
        {
            node.PropertyChanged -= HandleNodePropertyChanged;
        }

        foreach (var collection in _observedCollections)
        {
            collection.CollectionChanged -= HandleTreeStructureChanged;
        }

        _observedNodes.Clear();
        _observedCollections.Clear();
    }

    private void WatchNode(MindMapNode node, MindMapNode? parent = null)
    {
        var level = parent is null ? 1 : GetNodeLevel(parent) + 1;
        _observedNodes.Add(node, (parent, level));
        _inks.Add(node, PaletteColors.Resolve(node, parent is null ? null : _inks[parent], level, Design.Palette));
        node.PropertyChanged += HandleNodePropertyChanged;
        node.Children.CollectionChanged += HandleTreeStructureChanged;
        _observedCollections.Add(node.Children);

        foreach (var child in node.VisibleChildren)
        {
            WatchNode(child, node);
        }
    }

    private void AddConnector(MindMapNode parent, MindMapNode child)
    {
        var visual = parent.Layout.Style.Visual;
        var line = MindMapDocumentCodec.LineFor(visual, Design.Line);
        var pattern = visual?.LinePattern ?? Design.Style.Visual?.LinePattern ?? (line == BranchLine.Dashed ? "dash" : null);
        var path = new global::Avalonia.Controls.Shapes.Path
        {
            Stroke = MindMapColors.Brush(visual?.LineColor) ?? _inks[child].Line,
            StrokeThickness = LineWidth(parent),
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            StrokeDashArray = StrokeLayer.Dashes(pattern),
            IsHitTestVisible = false
        };

        _connectorLayer.Children.Add(path);
        _connectors.Add(new Connector(parent, child, path));
    }

    private void AddNodeVisual(MindMapNode node)
    {
        var nodeVisual = CreateNodeVisual(node);
        _nodeFrames[node] = nodeVisual;
        _canvas.Children.Insert(_nodeFrames.Count, nodeVisual);
        UpdateNodePosition(node);
    }

    private Border CreateNodeVisual(MindMapNode node)
    {
        var metrics = GetNodeMetrics(node);
        var pattern = node.Layout.Style.Visual?.BorderPattern;
        var custom = pattern is "dash" or "dashed" or "dot" or "dash-dot" or "handdrawn-solid";
        var polygon = node.Layout.Style.Shape is TopicShape.Diamond or TopicShape.Hexagon;
        var root = new TopicFrame
        {
            MinWidth = metrics.MinWidth,
            MaxWidth = metrics.MaxWidth,
            MinHeight = metrics.MinHeight,
            CornerRadius = metrics.CornerRadius,
            Background = polygon ? Brushes.Transparent : metrics.Background,
            BorderBrush = metrics.BorderBrush,
            BorderThickness = custom || polygon ? new Thickness(0) : metrics.BorderThickness,
            Stroke = custom || polygon ? metrics.BorderBrush : null, StrokeWidth = metrics.IsUnderline ? metrics.BorderThickness.Bottom : metrics.BorderThickness.Top,
            Underline = metrics.IsUnderline,
            Polygon = polygon ? node.Layout.Style.Shape : TopicShape.Auto, PolygonFill = metrics.Background,
            Pattern = pattern,
            Padding = metrics.Padding,
            BoxShadow = metrics.BoxShadow,
            DataContext = node,
            Focusable = true,
            FocusAdorner = null,
            Transitions = new Transitions
            {
                new BrushTransition { Property = Border.BackgroundProperty, Duration = TimeSpan.FromMilliseconds(80) },
                new BrushTransition { Property = Border.BorderBrushProperty, Duration = TimeSpan.FromMilliseconds(80) }
            }
        };

        var titleBox = new MindMapTextBox
        {
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = metrics.Foreground,
            CaretBrush = metrics.Foreground,
            FontSize = metrics.FontSize,
            FontWeight = metrics.FontWeight,
            LineHeight = Math.Ceiling(metrics.FontSize * 1.38),
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = false,
            PlaceholderText = metrics.Placeholder,
            PlaceholderForeground = metrics.IsSolid ? metrics.Foreground : GetResourceBrush(MindViewStyleKeys.PlaceholderForegroundBrushResource),
            FocusAdorner = null,
            TextAlignment = node.Layout.Style is { Picture: not null, Emoji: null, Badge: null }
                ? TextAlignment.Center : TextAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            MinWidth = Math.Max(12, metrics.MinWidth - metrics.Padding.Left - metrics.Padding.Right),
            MaxWidth = Math.Max(12, metrics.MaxWidth - metrics.Padding.Left - metrics.Padding.Right),
            MinHeight = metrics.MinHeight - metrics.Padding.Top - metrics.Padding.Bottom,
            Padding = new Thickness(0)
        };
        if (node.Layout.Style.Visual is { } visual)
        {
            if (visual.FontFamily is { Length: > 0 and < 144 } font) titleBox.FontFamily = new FontFamily(font);
            if (visual.FontStyle == "italic") titleBox.FontStyle = FontStyle.Italic;
            if (visual.Alignment == "center") titleBox.TextAlignment = TextAlignment.Center;
            if (visual.Alignment == "left") titleBox.TextAlignment = TextAlignment.Left;
            if (visual.Alignment == "right") titleBox.TextAlignment = TextAlignment.Right;
        }
        titleBox.IsReadOnly = Commands.IsPreview;
        titleBox.PastePicture = picture => Commands.PastePicture(node, picture);
        titleBox.PasteTopicReference = text => Commands.TryPasteTopicReference(node, text);
        titleBox.ReportPasteFailure = message => Commands.ShowMessage(message);
        titleBox.Classes.Add("mindMapTitleEditor");
        titleBox.Text = node.Title;
        titleBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty && !string.Equals(node.Title, titleBox.Text, StringComparison.Ordinal))
            {
                node.Title = titleBox.Text ?? string.Empty;
            }
        };
        titleBox.GotFocus += (_, _) =>
        {
            SelectNode(node);
            ShowNodeToolbar(node);
        };
        titleBox.EditorKeyDown += (_, e) => HandleTitleKeyDown(node, titleBox, e);
        _titleEditors[node] = titleBox;

        var noteBox = CreateNoteEditor(node, metrics);
        var noteFrame = new Border
        {
            Margin = new Thickness(0, MindMapLayoutMetrics.NoteVerticalSpacing, 0, 0),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Child = new TopicText(noteBox, message => Commands.ShowMessage(message))
        };

        var content = new StackPanel
        {
            Spacing = 0
        };
        if (node.Layout.Style.Picture is { } picture && TopicPictures.Preview(picture, node.Layout.Style.Visual) is { } image)
            content.Children.Add(new Border
            {
                Child = image, ClipToBounds = true, CornerRadius = new CornerRadius(4),
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 5)
            });
        var title = TopicLabels.TitleRow(node.Layout.Style, new TopicText(titleBox, message => Commands.ShowMessage(message)),
            titleBox.FontSize, PaletteColors);
        content.Children.Add(CreateTitleWithReferences(node, title, titleBox.LineHeight, titleBox.TextAlignment == TextAlignment.Center));
        content.Children.Add(noteFrame);
        root.SetContent(content);
        _noteEditors[node] = noteBox;
        _noteFrames[node] = noteFrame;
        UpdateNoteEditorVisibility(node);

        root.SizeChanged += (_, _) =>
        {
            if (_isRebuildingVisuals)
            {
                return;
            }

            ScheduleGeometryUpdate();
        };

        root.AddHandler(PointerPressedEvent, (_, e) => BeginNodePointer(node, root, noteFrame, e),
            RoutingStrategies.Tunnel, handledEventsToo: true);
        root.PointerCaptureLost += (_, e) =>
        {
            if (ReferenceEquals(e.Source, root) && ReferenceEquals(_dragNode, node)) EndNodeDrag();
        };
        root.PointerMoved += HandleNodeDragged;
        root.PointerReleased += HandleNodeDragCompleted;
        root.PointerEntered += (_, _) => SetHoveredNode(node);
        root.PointerExited += (_, _) =>
        {
            if (ReferenceEquals(_hoverNode, node))
            {
                SetHoveredNode(null);
            }
        };
        root.KeyDown += (_, e) => HandleFrameKeyDown(node, e);

        return root;
    }

    private MindMapTextBox CreateNoteEditor(MindMapNode node, NodeMetrics metrics)
    {
        var noteForeground = metrics.IsSolid ? metrics.Foreground : GetSecondaryTextBrush();
        var noteBox = new MindMapTextBox
        {
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = noteForeground,
            CaretBrush = noteForeground,
            FontSize = MindMapLayoutMetrics.NoteFontSize,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            PlaceholderText = NotePlaceholder,
            PlaceholderForeground = metrics.IsSolid ? metrics.Foreground : GetResourceBrush(MindViewStyleKeys.NotePlaceholderForegroundBrushResource),
            FocusAdorner = null,
            TextAlignment = TextAlignment.Left,
            MinWidth = Math.Max(12, metrics.MinWidth - metrics.Padding.Left - metrics.Padding.Right),
            MaxWidth = Math.Max(12, metrics.MaxWidth - metrics.Padding.Left - metrics.Padding.Right),
            MinHeight = MindMapLayoutMetrics.NoteMinHeight,
            MaxHeight = MindMapLayoutMetrics.NoteMaxHeight,
            Padding = new Thickness(0, 2, 0, 0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Top
        };
        noteBox.IsReadOnly = Commands.IsPreview;
        noteBox.PastePicture = picture => Commands.PastePicture(node, picture);
        noteBox.ReportPasteFailure = message => Commands.ShowMessage(message);
        noteBox.Classes.Add("mindMapTitleEditor");
        noteBox.Text = node.Note;
        noteBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty && !string.Equals(node.Note, noteBox.Text, StringComparison.Ordinal))
            {
                node.Note = noteBox.Text ?? string.Empty;
            }
        };
        noteBox.GotFocus += (_, _) =>
        {
            SelectNode(node);
            ShowNodeToolbar(node);
        };
        noteBox.LostFocus += (_, _) => CollapseEmptyNoteEditor(node);
        noteBox.EditorKeyDown += (_, e) => HandleNoteKeyDown(node, noteBox, e);
        return noteBox;
    }

    private bool _geometryPending;

    private bool _appearancePending;

    private void ScheduleAppearanceUpdate()
    {
        if (_appearancePending) return;
        _appearancePending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _appearancePending = false;
            var focused = IsKeyboardFocusWithin;
            var editing = MindMapTextBox.EditFocus.Capture(this);
            Rebuild();
            if (editing is { } edit && _observedNodes.ContainsKey(edit.Node))
            {
                if (!_nodeFrames.ContainsKey(edit.Node)) AddNodeVisual(edit.Node);
                if (edit.IsNote)
                {
                    _editingNoteNodes.Add(edit.Node);
                    UpdateNoteEditorVisibility(edit.Node);
                }
                var editor = (edit.IsNote ? _noteEditors : _titleEditors)[edit.Node];
                if (edit.Restore(editor)) return;
            }
            if (focused && SelectedNodes?.Count == 1) FocusFrame(SelectedNode);
        }, DispatcherPriority.Render);
    }

    private Point? _mapOrigin;
    private MapArrangement? _displayedArrangement;

    internal void ResetDocumentViewportOrigin()
    {
        _mapOrigin = null;
        _displayedArrangement = null;
        _foldAnchor = null;
    }

    private void ScheduleGeometryUpdate()
    {
        if (_geometryPending) return;
        _geometryPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (_isRebuildingVisuals || Roots is not { Count: > 0 })
            {
                _geometryPending = false;
                return;
            }

            var root = Roots[0];
            var arrangement = root.Layout.Arrangement;
            if (_displayedArrangement != null && _displayedArrangement != arrangement) _frameMapRequested = true;
            _displayedArrangement = arrangement;
            var previousOffset = _scrollViewer.Offset;
            MindMapTreeLayout.Arrange(Roots, MeasureFrameSize,
                new Size(GetCanvasHorizontalPadding(), GetCanvasVerticalPadding()));
            UpdateConnectors();
            EnsureCanvasSize();
            PositionNodeAddChildButton();
            RefreshFormatBar();

            // The size of subtrees on the left and top affects the canvas origin. Offset the canvas shift while preserving manual movement of the central topic.
            var origin = DisplayBounds(root).Center - new Vector(root.Layout.OffsetX, root.Layout.OffsetY);
            Vector shift = _mapOrigin is { } previous ? origin - previous : default;
            if (_foldAnchor is { } anchor && _nodeFrames.ContainsKey(anchor.Node))
                shift = DisplayBounds(anchor.Node).Center - anchor.Center;
            _mapOrigin = origin;
            _foldAnchor = null;
            if (!_frameMapRequested && (Math.Abs(shift.X) > 0.01 || Math.Abs(shift.Y) > 0.01))
            {
                // Update the scroll extent and compensate before the new geometry is displayed.
                _scrollViewer.UpdateLayout();
                _scrollViewer.Offset = ClampScrollOffset(previousOffset + shift * _zoomScale);
            }
            _geometryPending = false;
            if (_frameMapRequested) Dispatcher.UIThread.Post(TryFrameMap, DispatcherPriority.Loaded);
        }, DispatcherPriority.Normal);
    }

    private void HandleNodePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not MindMapNode node)
        {
            return;
        }

        if (e.PropertyName == nameof(MindMapNode.IsCollapsed))
        {
            RebuildBranch(node);
        }
        else if (e.PropertyName == nameof(MindMapNode.Appearance))
        {
            ScheduleAppearanceUpdate();
        }
        else if (e.PropertyName == nameof(MindMapNode.References))
        {
            UpdateReferenceActions(node);
            ScheduleGeometryUpdate();
        }
        else if (e.PropertyName == nameof(MindMapNode.Layout))
        {
            ScheduleGeometryUpdate();
        }
        else if (e.PropertyName is nameof(MindMapNode.X) or nameof(MindMapNode.Y))
        {
            // Positions are layout outputs. Don't feed them back into another layout pass.
            UpdateNodePosition(node);
        }
        else if (e.PropertyName == nameof(MindMapNode.Title))
        {
            UpdateEditorText(_titleEditors, node, node.Title);
            ScheduleGeometryUpdate();
        }
        else if (e.PropertyName == nameof(MindMapNode.Note))
        {
            UpdateEditorText(_noteEditors, node, node.Note);
            UpdateNoteEditorVisibility(node);
            ScheduleGeometryUpdate();
        }
    }

    private static void UpdateEditorText(Dictionary<MindMapNode, TextBox> editors, MindMapNode node, string text)
    {
        if (editors.TryGetValue(node, out var editor)
            && !string.Equals(editor.Text, text, StringComparison.Ordinal))
        {
            editor.Text = text;
        }
    }

    private void HandleTreeStructureChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!_isRebuildingVisuals && e.Action == NotifyCollectionChangedAction.Add
            && e.NewItems is [MindMapNode { Children.Count: 0 } node]
            && _observedNodes.Keys.FirstOrDefault(n => ReferenceEquals(n.Children, sender)) is { } parent)
        {
            WatchNode(node, parent);
            if (!node.Layout.Floating) AddConnector(parent, node);
            AddNodeVisual(node);
            if (Design.Style.Visual?.AlignLevels == true) AlignTopicColumns();
            ScheduleGeometryUpdate();
            return;
        }
        // Same-document edits must not draw a half rebuilt tree at estimated positions.
        Rebuild(atomic: _mapOrigin != null);
    }

    private void SelectNode(MindMapNode node)
    {
        _showBoundaryAction = false;
        Commands.SelectNodes([node]);
        UpdateBoundaryAction();
    }

    private void SetHoveredNode(MindMapNode? node)
    {
        if (ReferenceEquals(_hoverNode, node))
        {
            return;
        }

        _hoverNode = node;
        ApplySelectionState();
    }

    internal void ShowNoteEditor(MindMapNode node)
    {
        if (Commands.IsPreview) return;
        // Show the note field only when the user explicitly adds a note or it already has content. Remove empty fields on focus loss.
        _editingNoteNodes.Add(node);
        SelectNode(node);
        UpdateNoteEditorVisibility(node);
        Dispatcher.UIThread.Post(() =>
        {
            if (_noteEditors.TryGetValue(node, out var editor))
            {
                editor.Focus();
                editor.CaretIndex = editor.Text?.Length ?? 0;
            }
        });
    }

    private void CollapseEmptyNoteEditor(MindMapNode node)
    {
        if (!string.IsNullOrWhiteSpace(node.Note))
        {
            return;
        }

        _editingNoteNodes.Remove(node);
        UpdateNoteEditorVisibility(node);
        UpdateConnectors();
        EnsureCanvasSize();
    }

    private void CollapseEmptyNoteEditorsExcept(MindMapNode? nodeToKeep)
    {
        foreach (var node in _editingNoteNodes.ToList())
        {
            if (!ReferenceEquals(node, nodeToKeep) && string.IsNullOrWhiteSpace(node.Note))
            {
                _editingNoteNodes.Remove(node);
                UpdateNoteEditorVisibility(node);
            }
        }
    }

    private void UpdateNoteEditorVisibility(MindMapNode node)
    {
        if (!_noteFrames.TryGetValue(node, out var frame))
        {
            return;
        }

        var visible = _editingNoteNodes.Contains(node) || !string.IsNullOrWhiteSpace(node.Note);
        frame.IsVisible = visible;
    }

    private void ShowNodeToolbar(MindMapNode node)
    {
        _toolbarNode = node;
        UpdateToolbarVisibility();
    }

    private void UpdateToolbarVisibility()
    {
        UpdateBoundaryAction();
        if (Commands.IsPreview || _selectionActions.IsVisible || _isDraggingNode || _isSelecting
            || _toolbarNode is null || !_nodeFrames.ContainsKey(_toolbarNode))
        {
            _nodeToolbar.IsVisible = false;
            _nodeAddChildButton.IsVisible = false;
            return;
        }

        _nodeToolbar.Background = GetResourceBrush(MindViewStyleKeys.ToolbarBackgroundBrushResource);
        _nodeToolbar.BorderBrush = GetResourceBrush(MindViewStyleKeys.ToolbarBorderBrushResource);
        _nodeToolbar.IsVisible = true;
        _nodeAddChildButton.IsVisible = _toolbarNode.Children.Count == 0;
        PositionNodeAddChildButton();
    }

    private void PositionNodeAddChildButton()
    {
        if (_toolbarNode is null || !_nodeFrames.TryGetValue(_toolbarNode, out _))
        {
            return;
        }

        var direction = DirectionOf(_toolbarNode);
        var button = _nodeAddChildButton;
        var center = direction.Anchor(DisplayBounds(_toolbarNode), 10 + direction.Depth(new Size(button.Width, button.Height)) / 2);
        Canvas.SetLeft(button, center.X - button.Width / 2);
        Canvas.SetTop(button, center.Y - button.Height / 2);
    }

    internal void FocusNode(MindMapNode? node, bool reveal = true)
    {
        if (Commands.IsPreview) { FocusFrame(node, reveal); return; }
        if (node is null)
        {
            return;
        }

        SetCurrentValue(SelectedNodeProperty, node);
        if (_isRebuildingVisuals && !_nodeFrames.ContainsKey(node) && _observedNodes.ContainsKey(node))
            AddNodeVisual(node);
        if (!_titleEditors.TryGetValue(node, out var editor)) return;
        editor.ApplyTemplate();
        editor.Focus();
        editor.CaretIndex = editor.Text?.Length ?? 0;
        if (!reveal) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (editor.IsFocused) EnsureNodeVisible(node);
        }, DispatcherPriority.Loaded);
    }

    internal void FocusFrame(MindMapNode? node, bool reveal = true)
    {
        if (node is null)
        {
            return;
        }

        SetCurrentValue(SelectedNodeProperty, node);
        if (_isRebuildingVisuals && !_nodeFrames.ContainsKey(node) && _observedNodes.ContainsKey(node))
            AddNodeVisual(node);
        if (_nodeFrames.TryGetValue(node, out var frame))
        {
            frame.Focus();
            if (!reveal) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (frame.IsFocused && _nodeFrames.ContainsKey(node)) EnsureNodeVisible(node);
            }, DispatcherPriority.Loaded);
        }
    }

    private void ApplySelectionState()
    {
        foreach (var (node, frame) in _nodeFrames)
        {
            var metrics = GetNodeMetrics(node);
            var selected = SelectedNodes?.Contains(node) ?? ReferenceEquals(node, SelectedNode);
            var hovered = ReferenceEquals(node, _hoverNode);
            if (_branchToggles.TryGetValue(node, out var toggle)) UpdateToggle(node, toggle);

            var fill = selected ? metrics.SelectedBackground : hovered ? metrics.HoverBackground : metrics.Background;
            if (frame is TopicFrame { Polygon: not TopicShape.Auto } polygon) polygon.SetPolygonFill(fill);
            else frame.Background = fill;
            frame.BorderBrush = selected || hovered ? metrics.Ink.Line : metrics.BorderBrush;
            frame.BoxShadow = selected ? metrics.Ink.SelectionRing : metrics.BoxShadow;
            UpdateNoteEditorVisibility(node);

        }

        PositionNodeAddChildButton();
        UpdateBoundaryAction();
        RefreshFormatBar();
    }
}
