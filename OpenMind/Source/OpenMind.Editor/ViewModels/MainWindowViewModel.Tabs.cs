using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using OpenMind.MindView;

namespace OpenMind.ViewModels;

public partial class MainWindowViewModel
{
    private static readonly StringComparison FilePathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly ObservableCollection<DocumentTab> _documentTabs = [];
    private DocumentTab _activeDocumentTab = null!;
    private int _untitledCount;

    internal Action<string?>? OpenInHost { get; init; }
    internal Func<string, bool>? IsPathOpenInHost { get; init; }
    private bool CanReplacePlaceholder => ActiveDocumentTab.IsPlaceholder && IsBlankDocument;

    public ReadOnlyObservableCollection<DocumentTab> DocumentTabs { get; }
    public DocumentTab ActiveDocumentTab => _activeDocumentTab;
    public bool HasSaveConflict => ActiveDocumentTab.SaveConflict;
    internal event Action<DocumentTab>? DocumentTabLeaving;

    private List<HistoryEntry> History => ActiveDocumentTab.History;
    private int HistoryIndex { get => ActiveDocumentTab.HistoryIndex; set => ActiveDocumentTab.HistoryIndex = value; }
    public bool IsPreview => ActiveDocumentTab.IsPreview;

    public sealed class DocumentTab(int number, MindMapNode root, bool placeholder) : ObservableObject
    {
        private string? _path;
        private bool _isDirty;

        public string Name => FilePath is { } path ? Path.GetFileName(path) : Tr("defaults.untitledTab", number);
        public string Tooltip => FilePath ?? Name;
        public string? FilePath
        {
            get => _path;
            internal set
            {
                if (!SetProperty(ref _path, value)) return;
                OnPropertyChanged(nameof(Name));
                OnPropertyChanged(nameof(Tooltip));
            }
        }
        public bool IsDirty { get => _isDirty; internal set => SetProperty(ref _isDirty, value); }

        internal bool IsPlaceholder { get; set; } = placeholder;
        internal MindMapNode Root { get; set; } = root;
        internal MindMapNode? SelectedNode { get; set; } = root;
        internal IReadOnlySet<MindMapNode> Selection { get; set; } = new HashSet<MindMapNode> { root };
        internal MindMapNode? RangeAnchor { get; set; }
        internal string Markdown { get; set; } = string.Empty;
        internal bool IsMarkdown { get; set; }
        internal List<HistoryEntry> History { get; } = [];
        internal int HistoryIndex { get; set; } = -1;
        internal bool IsPreview { get; init; }
        internal MindMapViewportState? Viewport { get; set; }
        internal long EditVersion { get; set; }
        internal long CommittedVersion { get; set; }
        internal string? FileVersion { get; set; }
        internal bool SaveConflict { get; set; }
    }

    private DocumentTab NewTab(MindMapNode root, bool placeholder = false, string? path = null, bool preview = false) =>
        new(path is null ? ++_untitledCount : 0, root, placeholder) { FilePath = path, IsPreview = preview };

    private DocumentTab? FindOpenTab(string path) => _documentTabs.FirstOrDefault(tab =>
        string.Equals(tab.FilePath, path, FilePathComparison));

    public void SwitchDocumentTab(DocumentTab tab)
    {
        if (!_runningFileOperation && _documentTabs.Contains(tab)) ActivateTab(tab);
    }

    public void CycleDocumentTab(int direction)
    {
        var count = _documentTabs.Count;
        if (count <= 1) return;
        var next = (_documentTabs.IndexOf(ActiveDocumentTab) + direction + count) % count;
        SwitchDocumentTab(_documentTabs[next]);
    }

    private void ActivateTab(DocumentTab tab)
    {
        if (ReferenceEquals(ActiveDocumentTab, tab)) return;
        var previous = ActiveDocumentTab;
        DocumentTabLeaving?.Invoke(previous);
        EndTyping();
        previous.Root = Root;
        previous.SelectedNode = SelectedNode;
        previous.Selection = SelectedNodes;
        previous.RangeAnchor = _rangeAnchor;
        previous.Markdown = MarkdownText;
        previous.IsMarkdown = IsMarkdownMode;

        _activeDocumentTab = tab;
        OnPropertyChanged(nameof(IsPreview));
        _isApplyingMarkdown = true;
        try
        {
            Roots[0] = tab.Root;
            SelectedNode = tab.SelectedNode;
            SelectedNodes = tab.Selection;
            _rangeAnchor = tab.RangeAnchor;
            IsMarkdownMode = tab.IsMarkdown;
            MarkdownText = tab.Markdown;
        }
        finally
        {
            _isApplyingMarkdown = false;
        }
        SelectFolderFile(tab.FilePath);
        OnCurrentFilePathChanged(tab.FilePath);
        OnIsDirtyChanged(tab.IsDirty);
        OnPropertyChanged(nameof(CurrentFilePath));
        OnPropertyChanged(nameof(IsDirty));
        RefreshHistoryState();
        RefreshTreeSummary();
        OnPropertyChanged(nameof(ActiveDocumentTab));
        OnPropertyChanged(nameof(HasSaveConflict));
    }

    private void OpenTab(MindMapNode root, string label,
        string? path = null, string? markdown = null, bool dirty = false, bool reusePlaceholder = true, bool placeholder = false,
        bool showOutline = true, string? fileVersion = null, bool preview = false)
    {
        var previous = ActiveDocumentTab;
        var reuse = reusePlaceholder && CanReplacePlaceholder;
        // Another pane may have finished opening this path while the file was being decoded.
        if (OpenInHost is { } open && (!reuse || path != null && IsPathOpenInHost?.Invoke(path) == true))
        {
            open(path);
            return;
        }
        PrepareRootForDisplay(root);
        var tab = NewTab(root, placeholder, path, preview);
        tab.FileVersion = fileVersion;
        if (path != null) tab.Viewport = ReadViewport(path);
        tab.Markdown = markdown ?? MindMapDocumentCodec.ToMarkdown(root, includeLayout: false);
        tab.IsDirty = dirty;
        // Insert at the original placeholder position to avoid leaving an extra blank tab on first open.
        if (reuse) _documentTabs.Insert(_documentTabs.IndexOf(previous), tab);
        else _documentTabs.Add(tab);
        ActivateTab(tab);
        RecordHistoryStep(label, markdown, initializing: !dirty);
        if (!dirty) MarkDocumentClean();
        if (reuse) _documentTabs.Remove(previous);
        if (showOutline) WorkspaceTabIndex = 1;
    }

    public Task CloseActiveTabAsync()
    {
        if (OpenInHost == null) return CloseDocumentTabAsync(ActiveDocumentTab);
        Close();
        return Task.CompletedTask;
    }

    public Task CloseDocumentTabAsync(DocumentTab tab) => RunFileOperationAsync(async () =>
    {
        PendingMarkdownEditsRequested?.Invoke();
        await FlushBeforeClosingAsync();
        if (!_documentTabs.Contains(tab) || !await ConfirmTabCloseAsync(tab)) return;
        _autosavePending.Remove(tab);
        RemoveTab(tab);
    });

    public Task CloseOtherTabsAsync(DocumentTab keep) => RunFileOperationAsync(async () =>
    {
        if (!_documentTabs.Contains(keep)) return;
        PendingMarkdownEditsRequested?.Invoke();
        await FlushBeforeClosingAsync();
        var others = _documentTabs.Where(tab => tab != keep).ToArray();
        // Prompt for all tabs before closing any so canceling midway keeps tabs previously marked for closing without saving.
        foreach (var tab in others)
            if (!await ConfirmTabCloseAsync(tab)) return;
        ActivateTab(keep);
        foreach (var tab in others)
        {
            _autosavePending.Remove(tab);
            _documentTabs.Remove(tab);
        }
    });

    public async Task<bool> ConfirmCloseAsync()
    {
        var confirmed = false;
        await RunFileOperationAsync(async () =>
        {
            PendingMarkdownEditsRequested?.Invoke();
            await FlushBeforeClosingAsync();
            foreach (var tab in _documentTabs.ToArray())
                if (!await ConfirmTabCloseAsync(tab)) return;
            _autosavePending.Clear();
            confirmed = true;
        });
        return confirmed;
    }

    private async Task<bool> ConfirmTabCloseAsync(DocumentTab tab)
    {
        if (!tab.IsDirty) return true;

        var decision = await _fileService.ConfirmSaveChangesAsync(tab.Name);
        if (decision == MindMapSaveChangesDecision.Cancel) return false;
        if (decision == MindMapSaveChangesDecision.Discard) return true;
        var previous = ActiveDocumentTab;
        ActivateTab(tab);
        try
        {
            await SaveDocumentAsync(forceSaveAs: false);
            return !tab.IsDirty;
        }
        finally
        {
            ActivateTab(previous);
        }
    }

    private void RemoveTab(DocumentTab tab)
    {
        if (tab == ActiveDocumentTab)
        {
            var index = _documentTabs.IndexOf(tab);
            if (_documentTabs.Count == 1)
                OpenTab(CreateBlankRoot(), Tr("defaults.blankMap"), reusePlaceholder: false, placeholder: true);
            else
                ActivateTab(_documentTabs[index + (index == _documentTabs.Count - 1 ? -1 : 1)]);
        }
        _documentTabs.Remove(tab);
    }

    public async Task CopyDocumentPathAsync(DocumentTab tab)
    {
        if (tab.FilePath is not { } path) return;
        await RunFileOperationAsync(async () =>
        {
            await _applicationActionService.SetClipboardTextAsync(path);
            StatusText = Tr("status.copiedPath");
        });
    }
}
