using Avalonia.Threading;
using OpenMind.MindView;
using OpenMind.Services;

namespace OpenMind.ViewModels;

public partial class MainWindowViewModel
{
    // 固定批处理窗口，而非反复延后的防抖：持续输入也会周期性落盘。
    private readonly DispatcherTimer _autosaveTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly HashSet<DocumentTab> _autosavePending = [];
    private Task? _autosaveTask;

    internal bool HasPendingDocumentWork =>
        _runningFileOperation || IsDocumentBusy || _saving || _autosaveTask != null;

    private void QueueAutomaticSave(DocumentTab tab)
    {
        tab.EditVersion++;
        ScheduleAutomaticSave(tab);
    }

    private void ScheduleAutomaticSave(DocumentTab tab)
    {
        if (tab.SaveConflict) return;
        _autosavePending.Add(tab);
        if (!_autosaveTimer.IsEnabled && _autosaveTask == null && !_saving) _autosaveTimer.Start();
    }

    private async void OnAutosaveTick(object? sender, EventArgs args) => await FlushAutomaticSavesAsync();

    internal async Task FlushAutomaticSavesAsync()
    {
        _autosaveTimer.Stop();
        while (_autosaveTask is { } ongoing)
        {
            await ongoing;
            if (ReferenceEquals(_autosaveTask, ongoing)) _autosaveTask = null;
        }
        if (_saving || _autosavePending.Count == 0) return;
        var batch = _autosavePending.ToArray();
        _autosavePending.Clear();
        var saving = _autosaveTask = SavePendingTabsAsync(batch);
        try { await saving; }
        finally
        {
            if (ReferenceEquals(_autosaveTask, saving)) _autosaveTask = null;
            if (_autosavePending.Count > 0 && !_saving && _autosaveTask == null) _autosaveTimer.Start();
        }
    }

    internal async Task FlushPendingEditsAsync()
    {
        PendingMarkdownEditsRequested?.Invoke();
        await FlushBeforeClosingAsync();
    }

    private async Task FlushBeforeClosingAsync()
    {
        // A save may complete while newer edits are waiting. Drain those edits before asking to discard anything.
        while (_autosavePending.Count > 0 || _autosaveTask != null)
            await FlushAutomaticSavesAsync();
    }

    private async Task SavePendingTabsAsync(DocumentTab[] tabs)
    {
        foreach (var tab in tabs)
        {
            if (!_documentTabs.Contains(tab) || tab.IsPreview || tab.SaveConflict || tab.EditVersion <= tab.CommittedVersion) continue;
            var root = tab == ActiveDocumentTab ? Root : tab.Root;
            var editVersion = tab.EditVersion;

            try
            {
                var needsFile = tab.FilePath == null;
                var path = needsFile ? NewLocalDocumentPath(root.Title) : tab.FilePath!;
                var expected = needsFile ? DocumentFileStore.MissingVersion : tab.FileVersion
                    ?? throw new IOException("原文件版本未知，无法安全覆盖");
                var write = MindMapDocumentCodec.CapturePackageWriter(root, path);
                var revision = await Task.Run(() => DocumentFileStore.Save(path, expected, write));
                tab.FileVersion = revision;
                tab.CommittedVersion = editVersion;
                if (needsFile)
                {
                    if (tab == ActiveDocumentTab) CurrentFilePath = path;
                    else tab.FilePath = path;
                    StatusText = $"已保存到本地：{path}";
                    try { await AddRecentFileAsync(path); }
                    catch (Exception ex) { Serilog.Log.Warning(ex, "Could not update OpenMind recent files"); }
                }
                SetTabDirty(tab, tab.EditVersion != editVersion);
            }
            catch (DocumentVersionConflictException)
            {
                SetSaveConflict(tab, true);
                SetTabDirty(tab, true);
                StatusText = $"{tab.Name} 已被其他窗口或程序修改，未覆盖；本窗口修改未保存，请另存为";
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "OpenMind autosave failed for {FilePath}", tab.FilePath);
                StatusText = $"自动保存失败，请立即手动保存：{ex.Message}";
            }
        }
    }

    private void SetSaveConflict(DocumentTab tab, bool conflict)
    {
        if (tab.SaveConflict == conflict) return;
        tab.SaveConflict = conflict;
        if (tab == ActiveDocumentTab) OnPropertyChanged(nameof(HasSaveConflict));
    }

    private void SetTabDirty(DocumentTab tab, bool dirty)
    {
        if (tab == ActiveDocumentTab) IsDirty = dirty;
        else tab.IsDirty = dirty;
    }

    private string LocalDocumentsDirectory => Path.Combine(_dataDirectory, "Documents");

    public Task OpenLocalDocumentsAsync() => RunFileOperationAsync(async () =>
    {
        Directory.CreateDirectory(LocalDocumentsDirectory);
        await LoadFolderFilesAsync(LocalDocumentsDirectory);
        IsWorkspacePaneVisible = true;
        WorkspaceTabIndex = 0;
        StatusText = $"本地文档：{LocalDocumentsDirectory}";
    });

    private string NewLocalDocumentPath(string name)
    {
        name = name.Trim();        foreach (var invalid in Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '-');
        name = name.Length > 64 ? name[..64] : name;
        name = name.TrimEnd(' ', '.');
        if (name.Length == 0) name = "未命名脑图";
        var id = Guid.NewGuid().ToString("N");
        return Path.Combine(LocalDocumentsDirectory, $"{name}-{id[..8]}.omind");
    }
}
