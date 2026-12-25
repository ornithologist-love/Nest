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
        StatusText = "就绪";
        SelectedNode = Root;
        AutoLayout();
        SyncMarkdownFromTree();
        RecordHistoryStep("空白脑图", initializing: true);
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

    public string EditorPaneTitle => IsMarkdownMode ? MarkdownStatsSummary : "大纲";

    public string MarkdownOutlineStatus => $"{CountMarkdownLines(MarkdownText)} 行 · {CountMarkdownCharacters(MarkdownText)} 字";

    public string MarkdownStatsSummary => FormatText(
        "Markdown · {0} 行 · {1} 字 · {2} 节点 · {3}",
        CountMarkdownLines(MarkdownText),
        CountMarkdownCharacters(MarkdownText),
        NodeCount,
        IsDirty ? "未保存" : "已保存");

    public string NewFromTemplateText => "从模板新建";

    public string ProductPlanTemplateText => "产品方案";

    public string ProductPlanTemplateDescriptionText => "适合梳理用户、目标、功能、体验和发布计划。";

    public string MeetingNotesTemplateText => "会议纪要";

    public string MeetingNotesTemplateDescriptionText => "适合会前议题、会议结论、行动项和风险跟进。";

    public string StudyNotesTemplateText => "学习笔记";

    public string StudyNotesTemplateDescriptionText => "适合沉淀概念、资料、问题、案例和复盘。";

    public string ToggleEditorToolTip => IsMarkdownMode ? "切换到大纲视图" : "切换到 Markdown 视图";

    public string CenterRootToolTip => $"定位到中心主题  {PrimaryCommandText} + L";

    public string ZoomOutToolTip => $"缩小  {PrimaryCommandText} + -";

    public string ZoomInToolTip => $"放大  {PrimaryCommandText} + +";

    public string ResetZoomToolTip => $"重置缩放  {PrimaryCommandText} + 0";

    public string ToggleWorkspacePaneText => IsWorkspacePaneVisible ? "隐藏左侧视图" : "显示左侧视图";

    public string ToggleWorkspacePaneToolTip => $"{(IsWorkspacePaneVisible ? "隐藏左侧视图" : "显示左侧视图")}  {PrimaryCommandText} + B";

    public string SelectedNodeSummary => SelectedNodes.Count > 1
        ? $"已选 {SelectedNodes.Count} 个主题"
        : SelectedNode is null
        ? FormatText("{0} 个节点", NodeCount)
        : FormatText("{0} 个节点 · 第 {1} 层 · {2} 个子节点", NodeCount, GetLevel(SelectedNode), SelectedNode.Children.Count(n => !n.Layout.Floating));

    public int NodeCount => _observedNodes.Count;
    public string OutlineStatus => $"{NodeCount} 个主题";

    public bool CanUndo => !IsPreview && HistoryIndex > 0;

    public bool CanRedo => !IsPreview && HistoryIndex >= 0 && HistoryIndex < History.Count - 1;

    public string HistorySummary => History.Count == 0
        ? FormatText("步骤 {0}/{1}", 0, 0)
        : FormatText("步骤 {0}/{1}", HistoryIndex + 1, History.Count);

    public string WindowTitle => $"{DocumentTitle} - OpenMind";

    public string DocumentTitle => $"{(IsDirty ? "*" : string.Empty)}{CurrentDocumentName}";

    public string CurrentDocumentName => ActiveDocumentTab.Name;

    public bool HasFolderFiles => FolderFiles.Count > 0;

    public bool IsFolderEmpty => !HasFolderFiles;

    public string FolderSummary => HasFolderFiles
        ? FormatText("{0} 个文件", FolderFiles.Count)
        : "暂无文件";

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
