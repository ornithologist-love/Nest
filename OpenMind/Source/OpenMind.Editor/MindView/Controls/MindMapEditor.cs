using global::Avalonia;
using global::Avalonia.Controls;
using global::Avalonia.Controls.Primitives;
using global::Avalonia.Data;
using global::Avalonia.Input;
using global::Avalonia.Interactivity;
using global::Avalonia.Media;
using System.Collections.ObjectModel;
using System.Collections.Specialized;

namespace OpenMind.MindView.Controls;

public partial class MindMapEditor : UserControl
{
    public static readonly StyledProperty<ObservableCollection<MindMapNode>?> RootsProperty =
        AvaloniaProperty.Register<MindMapEditor, ObservableCollection<MindMapNode>?>(nameof(Roots));

    public static readonly StyledProperty<MindMapNode?> SelectedNodeProperty =
        AvaloniaProperty.Register<MindMapEditor, MindMapNode?>(
            nameof(SelectedNode),
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<IReadOnlySet<MindMapNode>?> SelectedNodesProperty =
        AvaloniaProperty.Register<MindMapEditor, IReadOnlySet<MindMapNode>?>(nameof(SelectedNodes));

    public IReadOnlySet<MindMapNode>? SelectedNodes
    {
        get => GetValue(SelectedNodesProperty);
        set => SetValue(SelectedNodesProperty, value);
    }

    public static readonly StyledProperty<IMindMapEditorController?> ControllerProperty =
        AvaloniaProperty.Register<MindMapEditor, IMindMapEditorController?>(nameof(Controller));

    public static readonly StyledProperty<string> CenterTopicPlaceholderProperty =
        AvaloniaProperty.Register<MindMapEditor, string>(
            nameof(CenterTopicPlaceholder),
            Tr("defaults.center"));

    public static readonly StyledProperty<string> TopicPlaceholderProperty =
        AvaloniaProperty.Register<MindMapEditor, string>(
            nameof(TopicPlaceholder),
            Tr("defaults.topic"));

    public static readonly StyledProperty<string> NotePlaceholderProperty =
        AvaloniaProperty.Register<MindMapEditor, string>(
            nameof(NotePlaceholder),
            Tr("defaults.note"));

    public static readonly DirectProperty<MindMapEditor, string> ZoomTextProperty =
        AvaloniaProperty.RegisterDirect<MindMapEditor, string>(
            nameof(ZoomText),
            editor => editor.ZoomText);

    public static readonly DirectProperty<MindMapEditor, Rect> ViewportBoundsProperty =
        AvaloniaProperty.RegisterDirect<MindMapEditor, Rect>(
            nameof(ViewportBounds),
            editor => editor.ViewportBounds);

    private double MinCanvasWidth => GetResourceDouble(MindViewStyleKeys.MinCanvasWidthResource, 920);
    private double MinCanvasHeight => GetResourceDouble(MindViewStyleKeys.MinCanvasHeightResource, 620);
    private double MinCanvasHorizontalPadding => GetResourceDouble(MindViewStyleKeys.MinCanvasHorizontalPaddingResource, 560);
    private double MinCanvasVerticalPadding => GetResourceDouble(MindViewStyleKeys.MinCanvasVerticalPaddingResource, 180);
    private double MinZoom => GetResourceDouble(MindViewStyleKeys.MinZoomResource, 0.1);
    private double MaxZoom => GetResourceDouble(MindViewStyleKeys.MaxZoomResource, 2);
    private double ZoomFactor => GetResourceDouble(MindViewStyleKeys.ZoomFactorResource, 1.1);
    private double TouchPadMagnifySensitivity => GetResourceDouble(MindViewStyleKeys.TouchPadMagnifySensitivityResource, 16);
    private double TouchPadMagnifyMaxSteps => GetResourceDouble(MindViewStyleKeys.TouchPadMagnifyMaxStepsResource, 4);
    private double WheelPanStep => GetResourceDouble(MindViewStyleKeys.WheelPanStepResource, 72);
    private int RebuildConnectorBatchSize => GetResourceInt32(MindViewStyleKeys.RebuildConnectorBatchSizeResource, 160);
    private int RebuildNodeBatchSize => GetResourceInt32(MindViewStyleKeys.RebuildNodeBatchSizeResource, 48);
    private double DragStartDistance => GetResourceDouble(MindViewStyleKeys.DragStartDistanceResource, 6);
    private const double RootViewportInset = 72;

    private readonly Canvas _canvas = new()
    {
        Background = Brushes.Transparent,
        Cursor = Cursor.Default,
    };
    private readonly LayoutTransformControl _zoomHost;
    private readonly ScrollViewer _scrollViewer;
    private readonly Dictionary<MindMapNode, Border> _nodeFrames = [];
    private readonly Dictionary<MindMapNode, TextBox> _titleEditors = [];
    private readonly Dictionary<MindMapNode, TextBox> _noteEditors = [];
    private readonly Dictionary<MindMapNode, Border> _noteFrames = [];
    private readonly HashSet<MindMapNode> _editingNoteNodes = [];
    private readonly Canvas _connectorLayer = new() { IsHitTestVisible = false };
    private readonly List<Connector> _connectors = [];
    private readonly Dictionary<MindMapNode, (MindMapNode? Parent, int Level)> _observedNodes = [];
    private readonly List<INotifyCollectionChanged> _observedCollections = [];

    private int _rebuildVersion;
    private bool _isRebuildingVisuals;
    private MindMapNode? _dragNode;
    private Point _dragStartPointer;
    private bool _isDraggingNode;
    private bool _isPanningCanvas;
    private bool _isSpacePressed;
    private bool _isPinching;
    private bool _frameMapRequested;
    private double _pinchStartZoom = 1;
    private RoutedEventArgs? _lastHandledTouchPadMagnifyEvent;
    private RoutedEventArgs? _lastHandledPinchEvent;
    private MindMapNode? _hoverNode;
    private MindMapNode? _toolbarNode;
    private Point _panStartPointer;
    private Vector _panStartOffset;
    private double _zoomScale = 1;
    private string _zoomText = "100%";
    private Rect _viewportBounds;
    private TopLevel? _topLevel;
    private readonly Grid _viewport = new();
    private readonly CanvasGrid _canvasGrid = new() { IsHitTestVisible = false };
    private Border _nodeToolbar;
    private Button _nodeAddChildButton;

    public MindMapEditor()
    {
        Focusable = true;
        DetachedFromVisualTree += (_, _) => CancelInteraction();
        ActualThemeVariantChanged += (_, _) =>
        {
            ApplyTheme();
            RecreateNodeChrome();
        };
        // The canvas can zoom to any scale. Avoid color fringes from LCD subpixel rendering and jitter from rounding each character's position.
        TextOptions.SetTextRenderingMode(_canvas, TextRenderingMode.Antialias);
        TextOptions.SetTextHintingMode(_canvas, TextHintingMode.Light);
        TextOptions.SetBaselinePixelAlignment(_canvas, BaselinePixelAlignment.Unaligned);
        RenderOptions.SetBitmapInterpolationMode(_canvas, global::Avalonia.Media.Imaging.BitmapInterpolationMode.HighQuality);
        _connectorLayer.Bind(WidthProperty, _canvas.GetObservable(WidthProperty));
        _connectorLayer.Bind(HeightProperty, _canvas.GetObservable(HeightProperty));
        _zoomHost = new LayoutTransformControl
        {
            Child = _canvas,
            LayoutTransform = CreateZoomTransform(_zoomScale)
        };

        _scrollViewer = new ScrollViewer
        {
            Content = _zoomHost,
            BringIntoViewOnFocusChange = false,
            Background = _canvas.Background,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        _nodeToolbar = CreateNodeToolbar();
        _nodeAddChildButton = CreateNodeAddChildButton();

        _viewport.Children.Add(_canvasGrid);
        _viewport.Children.Add(_scrollViewer);
        _viewport.Children.Add(_formatBar);
        _viewport.SizeChanged += (_, _) => ArrangeFormatBar();
        _viewport.Children.Add(_nodeToolbar);
        BuildSelectionActions();
        _viewport.Children.Add(_selectionActions);
        Content = _viewport;
        ApplyTheme();
        BuildFormatBar();
        UpdateZoomText();
        _scrollViewer.PropertyChanged += HandleScrollViewerPropertyChanged;
        AddHandler(PointerPressedEvent, HandleCanvasPanStarted, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, HandleCanvasPanned, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, HandleCanvasPanCompleted, RoutingStrategies.Tunnel, handledEventsToo: true);
        _scrollViewer.PointerCaptureLost += (_, e) =>
        {
            if (ReferenceEquals(e.Source, _scrollViewer))
            {
                if (_isSelecting) EndMarquee(cancel: true);
                StopCanvasPan();
            }
        };
        _scrollViewer.GestureRecognizers.Add(new PinchGestureRecognizer());
        AddHandler(KeyDownEvent, HandleKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyUpEvent, HandleKeyUp, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerWheelChangedEvent, HandlePointerWheelChanged, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerTouchPadGestureMagnifyEvent, HandleTouchPadMagnify, RoutingStrategies.Tunnel, handledEventsToo: true);
        _scrollViewer.AddHandler(PointerTouchPadGestureMagnifyEvent, HandleTouchPadMagnify, RoutingStrategies.Direct | RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        _canvas.AddHandler(PointerTouchPadGestureMagnifyEvent, HandleTouchPadMagnify, RoutingStrategies.Direct | RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        _scrollViewer.AddHandler(PinchEvent, HandlePinch, RoutingStrategies.Direct | RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        _scrollViewer.AddHandler(PinchEndedEvent, HandlePinchEnded, RoutingStrategies.Direct | RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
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

    public string ZoomText
    {
        get => _zoomText;
        private set => SetAndRaise(ZoomTextProperty, ref _zoomText, value);
    }

    public Rect ViewportBounds
    {
        get => _viewportBounds;
        private set => SetAndRaise(ViewportBoundsProperty, ref _viewportBounds, value);
    }

    private IMindMapEditorController Commands => Controller ?? (IMindMapEditorController)DataContext!;

    private bool IsRootNode(MindMapNode node) => Roots?.Contains(node) == true;

    private int GetNodeLevel(MindMapNode node) => _observedNodes[node].Level;

    private MindMapNode? FindParent(MindMapNode node) => _observedNodes[node].Parent;

    private static bool IsTextProperty(AvaloniaProperty property)
    {
        return property == CenterTopicPlaceholderProperty
               || property == TopicPlaceholderProperty
               || property == NotePlaceholderProperty;
    }

    private void RecreateNodeChrome()
    {
        _viewport.Children.Remove(_nodeToolbar);
        _nodeToolbar = CreateNodeToolbar();
        _viewport.Children.Add(_nodeToolbar);
        _nodeAddChildButton = CreateNodeAddChildButton();
        BuildFormatBar();
        Rebuild();
    }
}
