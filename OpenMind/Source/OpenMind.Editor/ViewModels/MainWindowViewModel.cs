using Avalonia;
using OpenMind.MindView;
using System.Collections.ObjectModel;
using OpenMind.Services;

namespace OpenMind.ViewModels;

public partial class MainWindowViewModel : CommunityToolkit.Mvvm.ComponentModel.ObservableObject, IMindMapEditorController
{
    private static readonly int MaxHistorySteps = 80;
    private static readonly int MaxRecentFiles = 12;
    private static readonly string RecentFilesName = "recent-files.json";

    private readonly IMindMapFileService _fileService;
    private readonly ApplicationActions _applicationActionService;
    private readonly RecentFileStore _recentFileStore;
    private readonly string _dataDirectory;
    internal string DataDirectory => _dataDirectory;
    private readonly HashSet<MindMapNode> _observedNodes = [];
    private bool _isApplyingMarkdown;
    private bool _isSyncingMarkdownFromTree;
    private bool _isRestoringHistory;
    private bool _isDocumentBusy;
    private int _documentBusyDepth;
    private bool _saving;

    private MindMapNode? _selectedNode;
    private bool _isMarkdownMode;
    private string _markdownText = string.Empty;
    private string _statusText = string.Empty;
    private string _documentBusyText = string.Empty;
    private int _workspaceTabIndex = 1;
    private MindMapFileItem? _selectedFolderFile;
    private bool _isWorkspacePaneVisible = true;

    public MainWindowViewModel(
        IMindMapFileService fileService,
        ApplicationActions applicationActionService,
        string dataDirectory,
        IReadOnlyList<string>? startupFilePaths = null, bool rememberWorkspace = false, bool restoreWorkspace = true)
    {
        _fileService = fileService;
        _applicationActionService = applicationActionService;
        _dataDirectory = dataDirectory;
        _sessionStore = new(dataDirectory);
        _rememberWorkspace = rememberWorkspace;
        var session = _sessionStore.Read().Tabs;
        _lastOpenDirectory = session?.LastDirectory;
        if (_fileService is AvaloniaMindMapFileService dialog) dialog.LastOpenDirectory = _lastOpenDirectory;
        _autosaveTimer.Tick += OnAutosaveTick;
        _recentFileStore = new RecentFileStore(Path.Combine(dataDirectory, RecentFilesName), MaxRecentFiles);
        DocumentTabs = new(_documentTabs);
        _activeDocumentTab = NewTab(CreateBlankRoot(), placeholder: true);
        _documentTabs.Add(_activeDocumentTab);
        Roots = new ObservableCollection<MindMapNode> { ActiveDocumentTab.Root };
        FolderFiles = [];
        RecentFiles = [];

        WatchTree();
        StatusText = Tr("status.ready");
        SelectedNode = Root;
        AutoLayout();
        SyncMarkdownFromTree();
        RecordHistoryStep(Tr("defaults.blankMap"), initializing: true);
        MarkDocumentClean();
        _ = LoadRecentFilesAsync();
        var explicitFiles = startupFilePaths is { Count: > 0 };
        var reopen = !explicitFiles && rememberWorkspace && restoreWorkspace && session != null;
        var paths = explicitFiles ? startupFilePaths! : reopen ? session!.Paths ?? [] : [];
        StartupDocuments = RunFileOperationAsync(() => RestoreWorkspaceAsync(paths, reopen ? session!.ActivePath : null, reopen));
    }

    public ObservableCollection<MindMapNode> Roots { get; }

    public ObservableCollection<MindMapFileItem> FolderFiles { get; }

    public ObservableCollection<RecentFileItem> RecentFiles { get; }

    public MindMapNode? SelectedNode
    {
        get => _selectedNode;
        set
        {
            if (SetProperty(ref _selectedNode, value))
            {
                OnSelectedNodeChanged(value);
            }
        }
    }

    public bool IsMarkdownMode
    {
        get => _isMarkdownMode;
        set
        {
            if (SetProperty(ref _isMarkdownMode, value))
            {
                OnIsMarkdownModeChanged(value);
            }
        }
    }

    public string MarkdownText
    {
        get => _markdownText;
        set
        {
            if (SetProperty(ref _markdownText, value))
            {
                OnMarkdownTextChanged(value);
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public bool IsDocumentBusy
    {
        get => _isDocumentBusy;
        private set => SetProperty(ref _isDocumentBusy, value);
    }

    public string DocumentBusyText
    {
        get => _documentBusyText;
        private set => SetProperty(ref _documentBusyText, value);
    }

    public string? CurrentFilePath
    {
        get => ActiveDocumentTab.FilePath;
        set
        {
            if (ActiveDocumentTab.FilePath != value)
            {
                ActiveDocumentTab.FilePath = value;
                OnPropertyChanged();
                OnCurrentFilePathChanged(value);
            }
        }
    }

    public bool IsDirty
    {
        get => ActiveDocumentTab.IsDirty;
        set
        {
            if (ActiveDocumentTab.IsDirty != value)
            {
                ActiveDocumentTab.IsDirty = value;
                OnPropertyChanged();
                OnIsDirtyChanged(value);
            }
        }
    }

    public int WorkspaceTabIndex
    {
        get => _workspaceTabIndex;
        set => SetProperty(ref _workspaceTabIndex, value);
    }

    public MindMapFileItem? SelectedFolderFile
    {
        get => _selectedFolderFile;
        set
        {
            if (SetProperty(ref _selectedFolderFile, value))
            {
                OnSelectedFolderFileChanged(value);
            }
        }
    }

    public bool IsWorkspacePaneVisible
    {
        get => _isWorkspacePaneVisible;
        set
        {
            if (SetProperty(ref _isWorkspacePaneVisible, value))
            {
                OnIsWorkspacePaneVisibleChanged(value);
            }
        }
    }

    public bool IsWorkspacePaneHidden => !IsWorkspacePaneVisible;

    public MindMapNode Root => Roots[0];

    public bool IsOutlineMode => !IsMarkdownMode;

    public string EditorPaneTitle => IsMarkdownMode ? MarkdownStatsSummary : Tr("outline.title");

    public string MarkdownOutlineStatus => Tr("markdown.outlineStats", CountMarkdownLines(MarkdownText), CountMarkdownCharacters(MarkdownText));

    public string MarkdownStatsSummary => FormatText(
        Tr("markdown.stats"),
        CountMarkdownLines(MarkdownText),
        CountMarkdownCharacters(MarkdownText),
        NodeCount,
        IsDirty ? Tr("status.unsaved") : Tr("status.savedShort"));

    public string NewFromTemplateText => Tr("files.newFromTemplate");

    public string ProductPlanTemplateText => Tr("template.productPlan.name");

    public string ProductPlanTemplateDescriptionText => Tr("template.productPlan.menuDesc");

    public string MeetingNotesTemplateText => Tr("template.meeting.name");

    public string MeetingNotesTemplateDescriptionText => Tr("template.meeting.menuDesc");

    public string StudyNotesTemplateText => Tr("template.study.name");

    public string StudyNotesTemplateDescriptionText => Tr("template.study.menuDesc");

    public string ToggleEditorToolTip => IsMarkdownMode ? Tr("view.toOutline") : Tr("view.toMarkdown");

    public string CenterRootToolTip => Tr("view.centerRoot", PrimaryCommandText);

    public string ZoomOutToolTip => Tr("view.zoomOutTip", PrimaryCommandText);

    public string ZoomInToolTip => Tr("view.zoomInTip", PrimaryCommandText);

    public string ResetZoomToolTip => Tr("view.resetZoomTip", PrimaryCommandText);

    public string ToggleWorkspacePaneText => IsWorkspacePaneVisible ? Tr("view.hideSidebar") : Tr("view.showSidebar");

    public string ToggleWorkspacePaneToolTip => $"{(IsWorkspacePaneVisible ? Tr("view.hideSidebar") : Tr("view.showSidebar"))}  {PrimaryCommandText} + B";

    public string SelectedNodeSummary => SelectedNodes.Count > 1
        ? Tr("status.selectedTopics", SelectedNodes.Count)
        : SelectedNode is null
        ? FormatText(Tr("status.nodeCount"), NodeCount)
        : FormatText(Tr("status.nodeDetail"), NodeCount, GetLevel(SelectedNode), SelectedNode.Children.Count(n => !n.Layout.Floating));

    public int NodeCount => _observedNodes.Count;
    public string OutlineStatus => Tr("status.topicCount", NodeCount);

    public bool CanUndo => !IsPreview && HistoryIndex > 0;

    public bool CanRedo => !IsPreview && HistoryIndex >= 0 && HistoryIndex < History.Count - 1;

    public string HistorySummary => History.Count == 0
        ? FormatText(Tr("status.historyStep"), 0, 0)
        : FormatText(Tr("status.historyStep"), HistoryIndex + 1, History.Count);

    public string WindowTitle => $"{DocumentTitle} - OpenMind";

    public string DocumentTitle => $"{(IsDirty ? "*" : string.Empty)}{CurrentDocumentName}";

    public string CurrentDocumentName => ActiveDocumentTab.Name;

    public bool HasFolderFiles => FolderFiles.Count > 0;

    public bool IsFolderEmpty => !HasFolderFiles;

    public string FolderSummary => HasFolderFiles
        ? FormatText(Tr("status.fileCount"), FolderFiles.Count)
        : Tr("status.noFiles");

    public bool HasCurrentFile => !string.IsNullOrWhiteSpace(CurrentFilePath);

    public bool IsBlankDocument => !HasCurrentFile && !IsDirty && NodeCount == 1;

    public bool CanPromoteSelectedNode => HasSingleSelection ? CanPromoteNode(SelectedNode)
        : SiblingSelection() is { } group && !IsRoot(group[0].Parent);

    public bool CanDemoteSelectedNode => HasSingleSelection ? CanDemoteNode(SelectedNode)
        : SiblingSelection() is { } group && group[0].Index > 0;

    public bool CanMoveSelectedNodeUp => HasSingleSelection ? CanMoveNodeUp(SelectedNode) : CanDemoteSelectedNode;

    public bool CanMoveSelectedNodeDown => HasSingleSelection ? CanMoveNodeDown(SelectedNode)
        : SiblingSelection() is { } group && group[^1].Index < group[0].Parent.Children.Count - 1;

    public bool CanDeleteSelectedNode => !IsPreview && SelectedNodes.Any(node => !IsRoot(node));

    public bool HasSingleSelection => SelectedNodes.Count == 1;

    public bool CanAddSiblingToSelectedNode => !IsPreview && HasSingleSelection && !IsRoot(SelectedNode);
}
