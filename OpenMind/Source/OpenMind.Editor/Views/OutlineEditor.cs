using Avalonia;
using global::Avalonia.Controls;
using global::Avalonia.Controls.Shapes;
using global::Avalonia.Data;
using global::Avalonia.Input;
using global::Avalonia.Interactivity;
using global::Avalonia.Layout;
using global::Avalonia.Media;
using global::Avalonia.Threading;
using global::Avalonia.VisualTree;
using OpenMind.MindView;
using OpenMind.MindView.Controls;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using OpenMind.ViewModels;
using OutlineTextBox = global::Avalonia.Controls.TextBox;
using OutlineToolTip = global::Avalonia.Controls.ToolTip;

namespace OpenMind.Views;

public partial class OutlineEditor : UserControl
{
    private static string DefaultCenterTopicPlaceholder => Tr("defaults.center");
    private static string DefaultTopicPlaceholder => Tr("defaults.topic");
    private static string DefaultNotePlaceholder => Tr("defaults.note");

    private const double IndentSize = 14;
    private const double BranchHandleColumnWidth = 18;
    private const double OutlineDotSize = 5;
    private const double OutlinePanelSpacing = 0;
    private const double OutlinePanelMarginX = 4;
    private const double OutlinePanelMarginY = 4;
    private const double RowFrameCornerRadius = 2;
    private const double RowFrameBorderThickness = 1;
    private const double RowFramePaddingX = 2;
    private const double RowFramePaddingY = 0;
    private const double RowFrameMinHeight = 25;
    private const double TitleEditorMarginRight = 2;
    private const double TitleEditorMarginY = 0;
    private const double TitleEditorMinHeight = 23;
    private const double NoteEditorMinHeight = 21;
    private const double NoteEditorMaxHeight = 94;
    private const double NoteEditorPaddingBottom = 3;
    private const double NoteFrameMarginRight = 4;
    private const double NoteFrameMarginBottom = 4;
    private const int RebuildRowBatchSize = 80;


    public static readonly StyledProperty<ObservableCollection<MindMapNode>?> RootsProperty =
        AvaloniaProperty.Register<OutlineEditor, ObservableCollection<MindMapNode>?>(nameof(Roots));

    public static readonly StyledProperty<MindMapNode?> SelectedNodeProperty =
        AvaloniaProperty.Register<OutlineEditor, MindMapNode?>(
            nameof(SelectedNode),
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<IReadOnlySet<MindMapNode>?> SelectedNodesProperty =
        AvaloniaProperty.Register<OutlineEditor, IReadOnlySet<MindMapNode>?>(nameof(SelectedNodes));

    public IReadOnlySet<MindMapNode>? SelectedNodes
    {
        get => GetValue(SelectedNodesProperty);
        set => SetValue(SelectedNodesProperty, value);
    }

    public static readonly StyledProperty<IMindMapEditorController?> ControllerProperty =
        AvaloniaProperty.Register<OutlineEditor, IMindMapEditorController?>(nameof(Controller));

    public static readonly StyledProperty<string> CenterTopicPlaceholderProperty =
        AvaloniaProperty.Register<OutlineEditor, string>(nameof(CenterTopicPlaceholder), DefaultCenterTopicPlaceholder);

    public static readonly StyledProperty<string> TopicPlaceholderProperty =
        AvaloniaProperty.Register<OutlineEditor, string>(nameof(TopicPlaceholder), DefaultTopicPlaceholder);

    public static readonly StyledProperty<string> NotePlaceholderProperty =
        AvaloniaProperty.Register<OutlineEditor, string>(nameof(NotePlaceholder), DefaultNotePlaceholder);

    private readonly StackPanel _itemsPanel = new()
    {
        Spacing = OutlinePanelSpacing,
        Margin = new Thickness(OutlinePanelMarginX, OutlinePanelMarginY)
    };

    private readonly ScrollViewer _scrollViewer;
    private readonly Dictionary<MindMapNode, Border> _rowFrames = [];
    private readonly Dictionary<MindMapNode, OutlineTextBox> _titleEditors = [];
    private readonly Dictionary<MindMapNode, OutlineTextBox> _noteEditors = [];
    private readonly Dictionary<MindMapNode, Border> _noteFrames = [];
    private readonly HashSet<MindMapNode> _editingNoteNodes = [];
    private readonly Dictionary<MindMapNode, Border> _branchHandles = [];
    private readonly List<MindMapNode> _observedNodes = [];
    private readonly List<INotifyCollectionChanged> _observedCollections = [];

    private int _rebuildVersion;
    private bool _isRebuildQueued;
    private MindMapNode? _pendingFocusNode;
    private MindMapTextBox.EditFocus? _pendingEditFocus;

    public OutlineEditor()
    {
        ActualThemeVariantChanged += (_, _) => Rebuild();
        _scrollViewer = new ScrollViewer
        {
            Content = _itemsPanel,
            HorizontalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };
        Content = new Grid { ClipToBounds = true, Children = { _scrollViewer, _outlineDragLayer } };
        _outlineDragLayer.Children.Add(_outlineDragGhost);
        DetachedFromVisualTree += (_, _) => { if (_dragRow != null) EndRowDrag(); };
    }

    public ObservableCollection<MindMapNode>? Roots
    {
        get => GetValue(RootsProperty);
        set => SetValue(RootsProperty, value);
    }

    public MindMapNode? SelectedNode
    {
        get => GetValue(SelectedNodeProperty);
        set => SetValue(SelectedNodeProperty, value);
    }

    public IMindMapEditorController? Controller
    {
        get => GetValue(ControllerProperty);
        set => SetValue(ControllerProperty, value);
    }

    public string CenterTopicPlaceholder
    {
        get => GetValue(CenterTopicPlaceholderProperty);
        set => SetValue(CenterTopicPlaceholderProperty, value);
    }

    public string TopicPlaceholder
    {
        get => GetValue(TopicPlaceholderProperty);
        set => SetValue(TopicPlaceholderProperty, value);
    }

    public string NotePlaceholder
    {
        get => GetValue(NotePlaceholderProperty);
        set => SetValue(NotePlaceholderProperty, value);
    }

    private IMindMapEditorController? ViewModel =>
        Controller
        ?? DataContext as IMindMapEditorController
        ?? this.FindAncestorOfType<Window>()?.DataContext as IMindMapEditorController;

    private sealed record OutlineRowWorkItem(MindMapNode Node, int Level);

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
        }
        else if (change.Property == SelectedNodeProperty)
        {
            CollapseEmptyNoteEditorsExcept(SelectedNode);
            ApplySelectionState();
        }
        else if (IsTextResourceProperty(change.Property))
        {
            Rebuild();
        }
    }

    private void Rebuild()
    {
        if (_dragRow != null) EndRowDrag();
        _isRebuildQueued = false;
        var version = ++_rebuildVersion;
        DetachSubscriptions();
        _itemsPanel.Children.Clear();
        _rowFrames.Clear();
        _titleEditors.Clear();
        _noteEditors.Clear();
        _noteFrames.Clear();
        _branchHandles.Clear();
        _labelColors = null;

        if (Roots is null)
        {
            return;
        }

        Roots.CollectionChanged += HandleTreeChanged;
        _observedCollections.Add(Roots);

        var rowWork = new List<OutlineRowWorkItem>();
        foreach (var root in Roots)
        {
            WatchNode(root);
            CollectRowWork(root, 1, rowWork);
        }

        if (_pendingEditFocus is { } edit && !rowWork.Any(item => ReferenceEquals(item.Node, edit.Node)))
        {
            _pendingEditFocus = null;
            _pendingFocusNode = null;
        }
        RenderRowBatch(version, rowWork, rowIndex: 0);
    }

    private static void CollectRowWork(MindMapNode node, int level, ICollection<OutlineRowWorkItem> rowWork)
    {
        rowWork.Add(new OutlineRowWorkItem(node, level));
        foreach (var child in node.VisibleChildren)
        {
            CollectRowWork(child, child.Layout.Floating ? 1 : level + 1, rowWork);
        }
    }

    private void RenderRowBatch(int version, IReadOnlyList<OutlineRowWorkItem> rowWork, int rowIndex)
    {
        if (version != _rebuildVersion)
        {
            return;
        }

        var rowLimit = Math.Min(rowWork.Count, rowIndex + RebuildRowBatchSize);
        // After a keyboard move or promotion, the target row must be editable before the next keystroke.
        if (_pendingFocusNode != null && !_titleEditors.ContainsKey(_pendingFocusNode))
        {
            for (var i = rowIndex; i < rowWork.Count; i++)
            {
                if (!ReferenceEquals(rowWork[i].Node, _pendingFocusNode)) continue;
                rowLimit = Math.Max(rowLimit, i + 1);
                break;
            }
        }
        for (var i = rowIndex; i < rowLimit; i++)
        {
            AddNodeRow(rowWork[i].Node, rowWork[i].Level);
        }

        TryFocusPendingNode();

        if (rowLimit < rowWork.Count)
        {
            Dispatcher.UIThread.Post(
                () => RenderRowBatch(version, rowWork, rowLimit),
                DispatcherPriority.Background);
            return;
        }

        ApplySelectionState();
        TryFocusPendingNode();
    }

    private void DetachSubscriptions()
    {
        foreach (var node in _observedNodes)
        {
            node.PropertyChanged -= HandleNodePropertyChanged;
        }

        foreach (var collection in _observedCollections)
        {
            collection.CollectionChanged -= HandleTreeChanged;
        }

        _observedNodes.Clear();
        _observedCollections.Clear();
    }

    private void WatchNode(MindMapNode node)
    {
        _observedNodes.Add(node);
        node.PropertyChanged += HandleNodePropertyChanged;
        node.Children.CollectionChanged += HandleTreeChanged;
        _observedCollections.Add(node.Children);

        foreach (var child in node.VisibleChildren)
        {
            WatchNode(child);
        }
    }

    private MindMapColors? _labelColors;

    private void AddNodeRow(MindMapNode node, int level, int? index = null)
    {
        var isRoot = ViewModel?.IsRoot(node) == true;
        var frame = CreateRowFrame(node, level);
        var grid = CreateRowGrid();
        var branchHandle = CreateBranchHandle(node);
        var titleBox = CreateTitleEditor(node, isRoot);
        var noteBox = CreateNoteEditor(node);
        var noteFrame = CreateNoteFrame(new TopicText(noteBox, message => ViewModel?.ShowMessage(message)));
        var contentPanel = new StackPanel { Spacing = 1 };

        contentPanel.Children.Add(TopicLabels.TitleRow(node.Layout.Style, new TopicText(titleBox, message => ViewModel?.ShowMessage(message)), titleBox.FontSize,
            _labelColors ??= new MindMapColors(this), outline: true));
        contentPanel.Children.Add(noteFrame);
        Grid.SetColumn(contentPanel, 1);

        grid.Children.Add(branchHandle);
        grid.Children.Add(contentPanel);
        frame.Child = grid;

        frame.AddHandler(
            PointerPressedEvent,
            (_, e) => HandleRowPointerPressed(node, frame, e),
            RoutingStrategies.Tunnel,
            handledEventsToo: true);

        frame.PointerMoved += HandleRowPointerMoved;
        frame.PointerReleased += HandleRowPointerReleased;
        frame.PointerCaptureLost += (_, e) =>
        {
            if (ReferenceEquals(e.Source, frame) && ReferenceEquals(_dragRow, node)) EndRowDrag();
        };
        frame.KeyDown += (_, e) => HandleRowKeyDown(node, e);
        _rowFrames[node] = frame;
        _titleEditors[node] = titleBox;
        _noteEditors[node] = noteBox;
        _noteFrames[node] = noteFrame;
        _branchHandles[node] = branchHandle;
        _itemsPanel.Children.Insert(index ?? _itemsPanel.Children.Count, frame);
        UpdateNoteVisibility(node);
    }

    private Border CreateRowFrame(MindMapNode node, int level)
    {
        return new Border
        {
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(RowFrameBorderThickness),
            CornerRadius = new CornerRadius(RowFrameCornerRadius),
            Background = Brushes.Transparent,
            Margin = new Thickness((level - 1) * IndentSize, 0, 0, 0),
            Padding = new Thickness(RowFramePaddingX, RowFramePaddingY),
            MinHeight = RowFrameMinHeight,
            DataContext = node,
            Focusable = true,
            FocusAdorner = null
        };
    }

    private static Grid CreateRowGrid()
    {
        return new Grid
        {
            ColumnDefinitions = new ColumnDefinitions($"{BranchHandleColumnWidth},*")
        };
    }

    private Border CreateBranchHandle(MindMapNode node)
    {
        var handle = new Border
        {
            Width = BranchHandleColumnWidth,
            Height = TitleEditorMinHeight,
            VerticalAlignment = VerticalAlignment.Top,
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(RowFrameBorderThickness),
            CornerRadius = new CornerRadius(RowFrameCornerRadius),
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        RefreshHandle(node, handle);
        return handle;
    }

    private void RefreshHandle(MindMapNode node, Border handle)
    {
        if (!node.HasBranches)
        {
            handle.Child = ViewModel?.IsRoot(node) == true ? null : CreateOutlineDot(node);
            handle.Cursor = Cursor.Default;
            OutlineToolTip.SetTip(handle, null);
            return;
        }

        handle.Cursor = new Cursor(StandardCursorType.Hand);
        handle.Child = new PathIcon
        {
            Width = 10,
            Height = 10,
            Foreground = Token(node.IsCollapsed ? "AccentBrush" : "TextSecondaryBrush"),
            Data = Geometry.Parse(node.IsCollapsed
                ? "M3 0 L8 5 3 10 1.8 8.8 5.6 5 1.8 1.2Z"
                : "M0 3 L1.2 1.8 5 5.6 8.8 1.8 10 3 5 8Z")
        };
        OutlineToolTip.SetTip(handle, node.IsCollapsed ? Tr("topic.expandBranch") : Tr("topic.collapseBranch"));
    }

    private Control CreateOutlineDot(MindMapNode node)
    {
        var dot = new Border
        {
            Width = OutlineDotSize,
            Height = OutlineDotSize,
            CornerRadius = new CornerRadius(OutlineDotSize / 2),
            Background = GetDragDotBrush(),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        return dot;
    }

    private MindMapTextBox CreateTitleEditor(MindMapNode node, bool isRoot)
    {
        var editor = new MindMapTextBox
        {
            Margin = new Thickness(0, TitleEditorMarginY, TitleEditorMarginRight, TitleEditorMarginY),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = GetPrimaryTextBrush(),
            PlaceholderForeground = GetPlaceholderTextBrush(),
            FontSize = isRoot ? 14 : 13,
            Padding = new Thickness(2, 0),
            FocusAdorner = null,
            FontWeight = isRoot ? FontWeight.SemiBold : FontWeight.Regular,
            PlaceholderText = isRoot ? CenterTopicPlaceholder : TopicPlaceholder,
            AcceptsReturn = false,
            TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Center,
            MinHeight = TitleEditorMinHeight
        };
        editor.IsReadOnly = ViewModel?.IsPreview == true;
        editor.PastePicture = picture => ViewModel?.PastePicture(node, picture);
        editor.PasteTopicReference = text => ViewModel?.TryPasteTopicReference(node, text) == true;
        editor.ReportPasteFailure = message => ViewModel?.ShowMessage(message);
        editor.Classes.Add("mindMapTitleEditor");
        editor.Text = node.Title;
        editor.PropertyChanged += (_, e) =>
        {
            if (e.Property == OutlineTextBox.TextProperty && !string.Equals(node.Title, editor.Text, StringComparison.Ordinal))
            {
                node.Title = editor.Text ?? string.Empty;
            }
        };
        editor.GotFocus += (_, _) => SelectNode(node);
        editor.EditorKeyDown += (_, e) => HandleTitleKeyDown(node, editor, e);
        return editor;
    }

    private MindMapTextBox CreateNoteEditor(MindMapNode node)
    {
        var editor = new MindMapTextBox
        {
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = GetSecondaryTextBrush(),
            PlaceholderForeground = GetPlaceholderTextBrush(),
            FontSize = MindMapLayoutMetrics.NoteFontSize,
            PlaceholderText = NotePlaceholder,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = NoteEditorMinHeight,
            MaxHeight = NoteEditorMaxHeight,
            Padding = new Thickness(0, TitleEditorMarginY, 0, NoteEditorPaddingBottom),
            VerticalContentAlignment = VerticalAlignment.Top
        };
        editor.IsReadOnly = ViewModel?.IsPreview == true;
        editor.PastePicture = picture => ViewModel?.PastePicture(node, picture);
        editor.ReportPasteFailure = message => ViewModel?.ShowMessage(message);
        editor.Classes.Add("mindMapTitleEditor");
        editor.Text = node.Note;
        editor.PropertyChanged += (_, e) =>
        {
            if (e.Property == OutlineTextBox.TextProperty && !string.Equals(node.Note, editor.Text, StringComparison.Ordinal))
            {
                node.Note = editor.Text ?? string.Empty;
            }
        };
        editor.GotFocus += (_, _) => SelectNode(node);
        editor.LostFocus += (_, _) => CollapseEmptyNoteEditor(node);
        editor.EditorKeyDown += (_, e) => HandleNoteKeyDown(node, editor, e);
        return editor;
    }

    private static Border CreateNoteFrame(Control noteContent)
    {
        return new Border
        {
            Margin = new Thickness(0, 0, NoteFrameMarginRight, NoteFrameMarginBottom),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Child = noteContent
        };
    }

    private IBrush GetPrimaryTextBrush() => Token("TextPrimaryBrush");
    private IBrush GetSecondaryTextBrush() => Token("TextSecondaryBrush");
    private IBrush GetPlaceholderTextBrush() => Token("FgMetaBrush");
    private IBrush GetDragDotBrush() => Token("FgMetaBrush");
    private IBrush Token(string key) => MindViewThemeResources.GetBrush(this, key);

    private void HandleNodePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not MindMapNode node)
        {
            return;
        }

        if (e.PropertyName is nameof(MindMapNode.IsCollapsed) or nameof(MindMapNode.Appearance))
        {
            ScheduleRebuild();
        }
        else if (e.PropertyName == nameof(MindMapNode.Title))
        {
            UpdateEditorText(_titleEditors, node, node.Title);
        }
        else if (e.PropertyName == nameof(MindMapNode.Note))
        {
            UpdateEditorText(_noteEditors, node, node.Note);
            UpdateNoteVisibility(node);
        }
    }

    private static void UpdateEditorText(Dictionary<MindMapNode, OutlineTextBox> editors, MindMapNode node, string text)
    {
        if (editors.TryGetValue(node, out var editor)
            && !string.Equals(editor.Text, text, StringComparison.Ordinal))
        {
            editor.Text = text;
        }
    }

    private void ScheduleRebuild()
    {
        if (_isRebuildQueued)
        {
            return;
        }

        _isRebuildQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isRebuildQueued) return;
            _pendingEditFocus = MindMapTextBox.EditFocus.Capture(this);
            if (_pendingEditFocus is { } edit) _pendingFocusNode = edit.Node;
            Rebuild();
        }, DispatcherPriority.Normal);
    }

    private void TryFocusPendingNode()
    {
        if (_pendingFocusNode is null)
        {
            return;
        }

        if (_isRebuildQueued)
        {
            return;
        }

        if (!_titleEditors.TryGetValue(_pendingFocusNode, out var editor))
        {
            return;
        }

        _pendingFocusNode = null;
        var pendingEdit = _pendingEditFocus;
        _pendingEditFocus = null;
        if (pendingEdit is { } edit && ReferenceEquals(editor.DataContext, edit.Node))
        {
            if (edit.IsNote)
            {
                _editingNoteNodes.Add(edit.Node);
                UpdateNoteVisibility(edit.Node);
                editor = _noteEditors[edit.Node];
            }
            edit.Restore(editor);
            editor.BringIntoView();
            return;
        }
        editor.ApplyTemplate();
        editor.Focus();
        editor.CaretIndex = editor.Text?.Length ?? 0;
        editor.BringIntoView();
    }

    private void HandleTreeChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!_isRebuildQueued && _rowFrames.Count == _observedNodes.Count
            && e.Action == NotifyCollectionChangedAction.Add
            && e.NewItems is [MindMapNode { Children.Count: 0 } node]
            && ViewModel is { } controller && !ReferenceEquals(sender, Roots))
        {
            var index = GetOutlineNodes().IndexOf(node);
            if (index >= 0 && index <= _itemsPanel.Children.Count)
            {
                if (_observedNodes.FirstOrDefault(p => ReferenceEquals(p.Children, sender)) is { } parent
                    && parent.Children.Count == 1 && _branchHandles.TryGetValue(parent, out var handle))
                    RefreshHandle(parent, handle);
                WatchNode(node);
                AddNodeRow(node, controller.GetLevel(node), index);
                return;
            }
        }
        ScheduleRebuild();
    }

    private static bool IsTextResourceProperty(AvaloniaProperty property)
    {
        return property == CenterTopicPlaceholderProperty
               || property == TopicPlaceholderProperty
               || property == NotePlaceholderProperty;
    }
}
