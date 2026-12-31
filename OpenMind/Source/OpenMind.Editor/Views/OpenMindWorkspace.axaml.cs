using global::Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Markup.Xaml.Styling;
using OpenMind.Services;
using Avalonia;
using global::Avalonia.Data;
using global::Avalonia.Input;
using global::Avalonia.Interactivity;
using global::Avalonia.VisualTree;
using System.ComponentModel;
using OpenMind.ViewModels;
using Heron.ClientControls.Text;
using OpenMind.MindView.Controls;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using FluentGlyph = FluentIcons.Common.Icon;

namespace OpenMind.Views;

public partial class OpenMindWorkspace : UserControl
{
    private const double DefaultOutlinePaneWidth = 244;
    private const double OutlinePaneMinWidth = 188;
    private const double OutlinePaneMaxWidth = 420;
    private const double SplitterWidth = 5;

    private readonly TitleBarLeftAddOn _titleBarLeftAddOn;
    public Control Header => _titleBarLeftAddOn;
    private MainWindowViewModel? _viewModel;
    private global::Avalonia.Controls.GridLength _lastOutlinePaneWidth = new(DefaultOutlinePaneWidth);
    private bool _opened;
    private readonly Avalonia.Threading.DispatcherTimer _workspaceSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private readonly HashSet<MainWindowViewModel.DocumentTab> _sessionTabs = [];

    public Heron.ClientControls.Notifications.ToastManager Toasts { get; } = new();

    public OpenMindWorkspace()
    {
        InitializeComponent();
        InstallEditorStyles(Styles);
        _titleBarLeftAddOn = new TitleBarLeftAddOn();
        InstallEditorStyles(_titleBarLeftAddOn.Styles);
        NotificationHost.Manager = Toasts;
        MindMap.HostFormatTools(FormatToolsHost);
        MindMap.SizeChanged += (_, _) => UpdateViewportToolsWidth();
        UpdateViewportToolsWidth();
        ConfigureTitleBar();
        ConfigureTopicInspector();
        _workspaceSaveTimer.Tick += (_, _) => SaveWorkspaceState();
        MindMap.PropertyChanged += (_, e) =>
        {
            if (e.Property == MindMapEditor.ViewportBoundsProperty || e.Property == MindMapEditor.ZoomTextProperty)
                ScheduleWorkspaceSave();
        };
        _statusTimer.Tick += (_, _) =>
        {
            _statusTimer.Stop();
            StatusNotice.IsVisible = false;
            SelectionStatus.IsVisible = true;
        };
        DetachedFromVisualTree += (_, _) =>
        {
            CommitPendingMarkdownEdits();
            SaveWorkspaceState();
            _statusTimer.Stop(); EndFind(); MindMap.DismissDocumentTools();
        };
        FindBox.TextChanged += (_, _) => FindTopic(0);

        Loaded += (_, _) =>
        {
            if (_opened) return;
            _opened = true;
            ResetEditorViewport();
        };
        MiniMapPopup.PlacementTarget = MiniMapButton;
        MiniMap.MapPointRequested += (_, point) =>
        {
            MiniMapPopup.IsOpen = false;
            MindMap.CenterViewportAt(point);
            SetStatus(Tr("status.minimap"));
        };
        AddHandler(KeyDownEvent, HandleWindowKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        DataContextChanged += (_, _) => WireViewModel(DataContext as MainWindowViewModel);
    }

    private void ConfigureTitleBar()
    {
        _titleBarLeftAddOn.FindRequested += (_, _) =>
            Avalonia.Threading.Dispatcher.UIThread.Post(OpenFind);
        _titleBarLeftAddOn.CenterRootRequested += (_, _) => CenterRootTopic();
        _titleBarLeftAddOn.ZoomOutRequested += (_, _) => MindMap.ZoomOut();
        _titleBarLeftAddOn.ZoomInRequested += (_, _) => MindMap.ZoomIn();
        _titleBarLeftAddOn.ResetZoomRequested += (_, _) => MindMap.ResetZoom();
        ConfigureDocumentTabStrip(_titleBarLeftAddOn);
    }

    private void WireViewModel(MainWindowViewModel? viewModel)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= HandleViewModelPropertyChanged;
            _viewModel.DocumentTabLeaving -= OnDocumentTabLeaving;
            _viewModel.PendingMarkdownEditsRequested -= CommitPendingMarkdownEdits;
            _viewModel.WorkspaceSessionChanged -= ScheduleWorkspaceSave;
            foreach (var tab in _sessionTabs) tab.PropertyChanged -= HandleSessionTabChanged;
            _sessionTabs.Clear();
            ((System.Collections.Specialized.INotifyCollectionChanged)_viewModel.DocumentTabs).CollectionChanged -= OnDocumentTabsChanged;
        }

        ResetTopicInspector();
        _viewModel = viewModel;
        _titleBarLeftAddOn.DataContext = viewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += HandleViewModelPropertyChanged;
            _viewModel.DocumentTabLeaving += OnDocumentTabLeaving;
            _viewModel.PendingMarkdownEditsRequested += CommitPendingMarkdownEdits;
            _viewModel.WorkspaceSessionChanged += ScheduleWorkspaceSave;
            ((System.Collections.Specialized.INotifyCollectionChanged)_viewModel.DocumentTabs).CollectionChanged += OnDocumentTabsChanged;
        }

        WorkspaceOutlineView.Controller = viewModel;
        UpdateWorkspacePaneColumns(_viewModel?.IsWorkspacePaneVisible ?? true);
        RefreshDocumentTabHeaders();
        WatchSessionTabs();
        if (_opened) MindMap.RestoreDocumentViewport(viewModel?.ActiveDocumentTab.Viewport);
        SyncInspectorSelection();
    }

    private void WatchSessionTabs()
    {
        var tabs = _viewModel?.DocumentTabs;
        foreach (var previous in _sessionTabs.Where(tab => tabs?.Contains(tab) != true).ToArray())
        {
            previous.PropertyChanged -= HandleSessionTabChanged;
            _sessionTabs.Remove(previous);
        }
        if (tabs == null) return;
        foreach (var tab in tabs)
            if (_sessionTabs.Add(tab)) tab.PropertyChanged += HandleSessionTabChanged;
    }

    private void HandleSessionTabChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(MainWindowViewModel.DocumentTab.FilePath) || sender is not MainWindowViewModel.DocumentTab tab) return;
        _viewModel?.RememberViewportForNewPath(tab);
        ScheduleWorkspaceSave();
    }

    private void ScheduleWorkspaceSave()
    {
        if (_viewModel != null && !_workspaceSaveTimer.IsEnabled) _workspaceSaveTimer.Start();
    }

    public void SaveWorkspaceState()
    {
        _workspaceSaveTimer.Stop();
        if (_viewModel is not { } vm) return;
        if (ReferenceEquals(MindMap.Roots, vm.Roots) && MindMap.CaptureDocumentViewport() is { } view)
            vm.RememberViewport(vm.ActiveDocumentTab, view);
        vm.SaveWorkspaceSession();
    }

    private readonly Avalonia.Threading.DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(4) };

    private void HandleViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.SelectedNodes) or nameof(MainWindowViewModel.ActiveDocumentTab))
            SyncInspectorSelection();
        else if (e.PropertyName is nameof(MainWindowViewModel.IsPreview) or nameof(MainWindowViewModel.HasSelectedBoundary) or nameof(MainWindowViewModel.NodeCount))
            ScheduleInspectorRefresh();
        if (e.PropertyName == nameof(MainWindowViewModel.StatusText))
        {
            _statusTimer.Stop();
            StatusNotice.IsVisible = !string.IsNullOrWhiteSpace(_viewModel?.StatusText);
            SelectionStatus.IsVisible = !StatusNotice.IsVisible;
            if (StatusNotice.IsVisible) _statusTimer.Start();
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.IsWorkspacePaneVisible)
            && sender is MainWindowViewModel viewModel)
        {
            UpdateWorkspacePaneColumns(viewModel.IsWorkspacePaneVisible);
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.ActiveDocumentTab) && _viewModel is { } vm)
        {
            UpdateActiveDocumentTab();
            MindMap.RestoreDocumentViewport(vm.ActiveDocumentTab.Viewport);
            ScheduleWorkspaceSave();
        }
    }

    private void ResetEditorViewport()
    {
        MindMap.RestoreDocumentViewport(_viewModel?.ActiveDocumentTab.Viewport);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_viewModel is not { IsBlankDocument: true, IsMarkdownMode: false } vm) return;
            if (vm.IsWorkspacePaneVisible && vm.WorkspaceTabIndex == 1) WorkspaceOutlineView.FocusNode(vm.Root);
            else MindMap.FocusNode(vm.Root);
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void UpdateWorkspacePaneColumns(bool isVisible)
    {
        var outlinePaneColumn = PaneGrid.ColumnDefinitions[0];
        var splitterColumn = PaneGrid.ColumnDefinitions[1];

        if (isVisible)
        {
            outlinePaneColumn.MinWidth = OutlinePaneMinWidth;
            outlinePaneColumn.MaxWidth = OutlinePaneMaxWidth;
            outlinePaneColumn.Width = _lastOutlinePaneWidth.Value <= 0
                ? new global::Avalonia.Controls.GridLength(DefaultOutlinePaneWidth)
                : _lastOutlinePaneWidth;
            splitterColumn.Width = new global::Avalonia.Controls.GridLength(SplitterWidth);
            return;
        }

        if (outlinePaneColumn.Width.Value > 0)
        {
            _lastOutlinePaneWidth = outlinePaneColumn.Width;
        }

        outlinePaneColumn.MinWidth = 0;
        outlinePaneColumn.MaxWidth = 0;
        outlinePaneColumn.Width = new global::Avalonia.Controls.GridLength(0);
        splitterColumn.Width = new global::Avalonia.Controls.GridLength(0);
    }

    private void UpdateViewportToolsWidth()
    {
        if (MindMap.Bounds.Width <= 0) return;
        FormatToolsHost.MaxWidth = Math.Max(0, MindMap.Bounds.Width - 212);
        var showFindOnNextRow = MindMap.Bounds.Width < 900;
        FindBar.Margin = new Thickness(8, showFindOnNextRow ? 54 : 10, 10, 0);
    }

    private void OpenFindClicked(object? sender, RoutedEventArgs e) => OpenFind();

    private void FrameMapClicked(object? sender, RoutedEventArgs e) => MindMap.FrameMap();

    private void ShowInsertActions(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button anchor || _viewModel is not { } vm) return;
        var menu = new MenuFlyout();
        menu.Items.Add(Item(Tr("topic.child"), FluentGlyph.Add, vm.HasSingleSelection, () => MindMap.FocusNode(vm.AddChild(vm.SelectedNode))));
        menu.Items.Add(Item(Tr("topic.sibling"), FluentGlyph.Branch, vm.CanAddSiblingToSelectedNode, () => MindMap.FocusNode(vm.AddSibling(vm.SelectedNode))));
        menu.Items.Add(Item(Tr("topic.free"), FluentGlyph.WindowNew, true, () =>
        {
            var viewport = MindMap.ViewportBounds;
            MindMap.FocusNode(vm.AddFloating(viewport.Center.X + 32, viewport.Center.Y + 56));
        }));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item(Tr("topic.editNote"), FluentGlyph.Note, vm.HasSingleSelection, () =>
        {
            if (vm.SelectedNode is { } node) MindMap.ShowNoteEditor(node);
        }));
        menu.Items.Add(Item(vm.BoundaryCommandText, FluentGlyph.Square, vm.HasSelection, vm.ToggleBoundary));
        menu.ShowAt(anchor);

        static MenuItem Item(string label, FluentGlyph icon, bool enabled, Action execute)
        {
            var item = new MenuItem { Header = label, IsEnabled = enabled,
                Icon = new FluentIcon { Icon = icon, IconSize = IconSize.Size16, Width = 16, Height = 16 } };
            item.Click += (_, _) => execute();
            return item;
        }
    }

    private void ToggleMiniMapClicked(object? sender, RoutedEventArgs e)
    {
        MiniMapPopup.IsOpen = !MiniMapPopup.IsOpen;
    }

    private void CenterRootClicked(object? sender, RoutedEventArgs e)
    {
        CenterRootTopic();
    }

    private void ZoomOutClicked(object? sender, RoutedEventArgs e)
    {
        MindMap.ZoomOut();
    }

    private void ZoomInClicked(object? sender, RoutedEventArgs e)
    {
        MindMap.ZoomIn();
    }

    private void ResetZoomClicked(object? sender, RoutedEventArgs e)
    {
        MindMap.ResetZoom();
    }

    private async void HandleWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Source is MindMapTextBox { IsComposing: true })
            return;

        if (_viewModel is { } tabs)
        {
            if (tabs.OpenInHost == null && e.Key == Key.Tab && e.KeyModifiers is KeyModifiers.Control or (KeyModifiers.Control | KeyModifiers.Shift))
            {
                e.Handled = true;
                tabs.CycleDocumentTab(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
                return;
            }
            if (e.Key == Key.W && HasCommandModifier(e.KeyModifiers))
            {
                e.Handled = true;
                if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) tabs.Close();
                else await tabs.CloseActiveTabAsync();
                return;
            }
        }

        if (HandleFindKey(e)) return;

        if (DataContext is MainWindowViewModel current && !IsTextInputSource(e)
            && !MindMap.HasActiveGesture && e.Source is not MenuItem
            && await HandleTopicShortcutAsync(current, e))
            return;

        if (DataContext is MainWindowViewModel viewModel
            && HasCommandModifier(e.KeyModifiers))
        {
            if (e.Key == Key.I && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                e.Handled = true;
                ToggleTopicInspector();
                return;
            }

            if (e.Key == Key.N && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                e.Handled = true;
                viewModel.NewWindow();
                return;
            }

            if (e.Key == Key.N)
            {
                e.Handled = true;
                await viewModel.NewDocumentAsync();
                return;
            }

            if (e.Key == Key.O)
            {
                e.Handled = true;
                await viewModel.OpenDocumentAsync();
                return;
            }

            if (e.Key == Key.I && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                e.Handled = true;
                await viewModel.ImportDocumentAsync();
                return;
            }

            if (e.Key == Key.K)
            {
                e.Handled = true;
                await viewModel.OpenFolderAsync();
                return;
            }

            if (e.Key == Key.B)
            {
                e.Handled = true;
                if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) viewModel.ToggleBoundary();
                else viewModel.ToggleWorkspacePane();
                return;
            }

            if (IsZoomOutKey(e.Key))
            {
                e.Handled = true;
                MindMap.ZoomOut();
                return;
            }

            if (IsZoomInKey(e.Key))
            {
                e.Handled = true;
                MindMap.ZoomIn();
                return;
            }

            if (IsResetZoomKey(e.Key))
            {
                e.Handled = true;
                MindMap.ResetZoom();
                return;
            }

            if (e.Key == Key.S && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                e.Handled = true;
                await viewModel.SaveAsAsync();
                return;
            }

            if (e.Key == Key.S)
            {
                e.Handled = true;
                await viewModel.SaveAsync();
                return;
            }

            if (e.Key is Key.Z or Key.Y && e.Source is Visual visual
                && (visual.FindAncestorOfType<RenderAsEdit>() is not null || MindMap.IsEditingBoundary(e.Source))) return;

            if (e.Key is Key.Z or Key.Y)
            {
                e.Handled = true;
                var editor = e.Source as MindMapTextBox;
                var outline = (e.Source as Visual)?.FindAncestorOfType<OutlineEditor>();
                if (e.Key == Key.Y || e.KeyModifiers.HasFlag(KeyModifiers.Shift)) viewModel.Redo();
                else viewModel.Undo();
                if (editor is not null && viewModel.SelectedNode is { } node)
                {
                    if (editor.IsFocused && editor.DataContext == node)
                        editor.CaretIndex = editor.Text?.Length ?? 0;
                    else if (outline is not null) outline.FocusNode(node);
                    else MindMap.FocusNode(node, reveal: false);
                }
                else if (!IsTextInputSource(e))
                {
                    FocusTopics(viewModel, outline, reveal: false);
                }
                return;
            }

            if (e.Key == Key.C && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                e.Handled = true;
                await viewModel.CopyAsMarkdownAsync();
                return;
            }

        }

        if (e.Key == Key.L && HasCommandModifier(e.KeyModifiers))
        {
            CenterRootTopic();
            e.Handled = true;
            return;
        }

    }

    private void CommitPendingMarkdownEdits()
    {
        MindMap.CommitBoundaryEdit();
        WorkspaceOutlineView.CommitPendingMarkdownEdit();
        _topicNoteEditor?.CommitPendingEdit();
    }

    private static bool HasCommandModifier(KeyModifiers modifiers)
    {
        if (OperatingSystem.IsMacOS())
        {
            return modifiers.HasFlag(KeyModifiers.Meta);
        }

        return modifiers.HasFlag(KeyModifiers.Control);
    }

    private static bool IsZoomInKey(Key key)
    {
        return key is Key.OemPlus or Key.Add;
    }

    private static bool IsZoomOutKey(Key key)
    {
        return key is Key.OemMinus or Key.Subtract;
    }

    private static bool IsResetZoomKey(Key key)
    {
        return key is Key.D0 or Key.NumPad0;
    }

    private void CenterRootTopic()
    {
        MindMap.CenterRoot();
        SetStatus(Tr("status.centered"));
    }

    private static bool IsTextInputSource(KeyEventArgs e)
    {
        if (e.Source is not Visual source)
        {
            return false;
        }

        for (var current = source; current is not null; current = current.GetVisualParent())
        {
            if (current is global::Avalonia.Controls.TextBox or RenderAsEdit)
            {
                return true;
            }
        }

        return false;
    }

    internal static void InstallEditorStyles(Styles styles)
    {
        var root = new Uri($"avares://{typeof(OpenMindWorkspace).Assembly.GetName().Name}/");
        foreach (var path in new[] { "MindView/Themes/Common.axaml", "Views/WorkbenchStyles.axaml" })
            styles.Add(new StyleInclude(root) { Source = new Uri(root, path) });
    }

    public void InitializeSession(string dataDirectory, Action openNewWindow, Action close,
        IReadOnlyList<string>? paths = null, bool rememberWorkspace = true, bool restoreWorkspace = true)
    {
        DataContext = new MainWindowViewModel(new AvaloniaMindMapFileService(this),
            new ApplicationActions(this, openNewWindow, close), dataDirectory, paths, rememberWorkspace, restoreWorkspace);
    }

    public void InitializeDocument(string dataDirectory, string? path, Action<string?> openDocument,
        Action<string?, string, bool> documentChanged, Action close, Func<string, bool>? isPathOpen = null)
    {
        _titleBarLeftAddOn.UseHostTabs();
        var vm = new MainWindowViewModel(new AvaloniaMindMapFileService(this),
            new ApplicationActions(this, () => openDocument(null), close), dataDirectory,
            path is null ? null : [path], rememberWorkspace: false, restoreWorkspace: false)
        {
            OpenInHost = openDocument,
            IsPathOpenInHost = isPathOpen
        };
        DataContext = vm;
        void PublishDocument() => documentChanged(vm.CurrentFilePath, vm.ActiveDocumentTab.Name, vm.IsDirty);
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(vm.CurrentFilePath) or nameof(vm.IsDirty)) PublishDocument();
        };
        // Preserve the host's saved path until the asynchronous load replaces the placeholder.
        if (path is null || vm.CurrentFilePath != null) PublishDocument();
    }

    public async Task ShowTopicInspectorWhenReadyAsync()
    {
        if (_viewModel is not { } vm) return;
        await vm.StartupDocuments;
        if (ReferenceEquals(vm, _viewModel))
            Avalonia.Threading.Dispatcher.UIThread.Post(() => OpenTopicInspector(style: false), Avalonia.Threading.DispatcherPriority.Loaded);
    }

    public Task OpenDocumentAsync() => _viewModel?.OpenDocumentAsync() ?? Task.CompletedTask;

    public bool TryPrepareRelease()
    {
        if (_viewModel is not { } vm) return true;
        if (vm.HasPendingDocumentWork) return false;
        CommitPendingMarkdownEdits();
        SaveWorkspaceState();
        if (vm.DocumentTabs.Any(tab => tab.IsDirty))
        {
            _ = vm.FlushAutomaticSavesAsync();
            return false;
        }
        return true;
    }

    public async Task FlushPendingEditsAsync()
    {
        CommitPendingMarkdownEdits();
        if (_viewModel is { } vm) await vm.FlushPendingEditsAsync();
        SaveWorkspaceState();
    }

    public async Task<bool> ConfirmCloseAsync()
    {
        if (_viewModel is { } vm && !await vm.ConfirmCloseAsync()) return false;
        SaveWorkspaceState();
        return true;
    }

    // Standalone headers live in a shell slot outside this control's routed input tree.
    public void RouteStandaloneHeaderKey(object? sender, KeyEventArgs e)
    {
        if (e.Source is Visual visual && (ReferenceEquals(visual, Header) || visual.FindAncestorOfType<TitleBarLeftAddOn>() == Header))
            HandleWindowKeyDown(sender, e);
    }

    private void SetStatus(string status)
    {
        if (DataContext is MainWindowViewModel viewModel)
        {
            viewModel.StatusText = status;
        }
    }
}
