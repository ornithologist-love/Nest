using OpenMind.MindView;
using global::Avalonia.Threading;
using System.Text;
using OpenMind.Services;
using Avalonia.Platform;

namespace OpenMind.ViewModels;

public partial class MainWindowViewModel
{
    private const string BundledUserManualFileName = "manual.md";

    public Task NewDocumentAsync() => RunFileOperationAsync(() =>
    {
        OpenTab(CreateBlankRoot(), "空白脑图", reusePlaceholder: false);
        StatusText = "已新建空白脑图";
        return Task.CompletedTask;
    });

    public Task OpenDocumentAsync() => OpenPickedDocumentsAsync(import: false);
    public Task ImportDocumentAsync() => OpenPickedDocumentsAsync(import: true);

    private Task OpenPickedDocumentsAsync(bool import) => RunFileOperationAsync(async () =>
    {
        var paths = await _fileService.PickDocumentPathsAsync(import);
        foreach (var path in paths)
        {
            try
            {
                await LoadFilePathAsync(path, import: import);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Serilog.Log.Error(ex, "Unable to open {FilePath}", path);
                _applicationActionService.ShowWarningMessage($"无法打开 {Path.GetFileName(path)}：{ex.Message}");
            }
        }
    });

    public async Task OpenFolderAsync()
    {
        await RunFileOperationAsync(async () =>
        {
            var folderPath = await _fileService.PickFolderAsync();
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                return;
            }

            await LoadFolderFilesAsync(folderPath);
            IsWorkspacePaneVisible = true;
            WorkspaceTabIndex = 0;
            StatusText = FormatText("已打开文件夹：{0}", folderPath);
        });
    }

    public async Task OpenUserManualAsync()
    {
        await RunFileOperationAsync(async () =>
        {
            using var asset = AssetLoader.Open(new Uri($"avares://{typeof(MainWindowViewModel).Assembly.GetName().Name}/Assets/manual.md"));
            using var reader = new StreamReader(asset, Encoding.UTF8);
            var manualPath = Path.Combine(_dataDirectory, BundledUserManualFileName);
            Directory.CreateDirectory(_dataDirectory);
            if (!File.Exists(manualPath)) await File.WriteAllTextAsync(manualPath, await reader.ReadToEndAsync());
            await LoadFilePathAsync(manualPath);
            StatusText = "已打开使用手册";
        });
    }

    public async Task CreateProductPlanTemplateAsync()
    {
        await RunFileOperationAsync(() => ApplyStarterTemplateAsync(ProductPlanTemplateText, ProductPlanTemplateMarkdown));
    }

    public async Task CreateMeetingNotesTemplateAsync()
    {
        await RunFileOperationAsync(() => ApplyStarterTemplateAsync(MeetingNotesTemplateText, MeetingNotesTemplateMarkdown));
    }

    public async Task CreateStudyNotesTemplateAsync()
    {
        await RunFileOperationAsync(() => ApplyStarterTemplateAsync(StudyNotesTemplateText, StudyNotesTemplateMarkdown));
    }

    public async Task OpenRecentFileAsync(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        await RunFileOperationAsync(async () =>
        {
            await LoadFilePathAsync(filePath);
        });
    }

    internal event Action? PendingMarkdownEditsRequested;

    public async Task SaveAsync()
    {
        PendingMarkdownEditsRequested?.Invoke();
        await RunFileOperationAsync(async () => await SaveDocumentAsync(forceSaveAs: false));
    }

    public async Task SaveAsAsync()
    {
        PendingMarkdownEditsRequested?.Invoke();
        await RunFileOperationAsync(async () => await SaveDocumentAsync(forceSaveAs: true));
    }

    public void OpenFileLocation()
    {
        if (CurrentFilePath is null)
        {
            return;
        }

        _applicationActionService.OpenFileLocation(CurrentFilePath);
        StatusText = "已打开文件位置";
    }

    public async Task CopyAsMarkdownAsync()
    {
        var content = MindMapDocumentCodec.ToMarkdown(Root, includeLayout: false);
        await _applicationActionService.SetClipboardTextAsync(content);
        var message = "已复制 Markdown";
        StatusText = message;
        _applicationActionService.ShowSuccessMessage(message);
    }

    public async Task ImportMarkdownAsync()
    {
        await RunFileOperationAsync(async () =>
        {
            var content = await _fileService.OpenTextAsync(MindMapFileFormat.Markdown);
            if (content is null)
            {
                return;
            }

            var document = await DecodeDocumentAsync(MindMapFileFormat.Markdown, content, null);
            var formatName = MindMapFileFormatRegistry.GetDisplayName(MindMapFileFormat.Markdown);
            OpenTab(document.Root, FormatText("已导入 {0}", formatName), markdown: document.MarkdownSnapshot, dirty: true);
            StatusText = FormatText("已导入 {0}", formatName);
        });
    }

    public async Task ImportOpmlAsync()
    {
        await RunFileOperationAsync(async () =>
        {
            var content = await _fileService.OpenTextAsync(MindMapFileFormat.Opml);
            if (content is null)
            {
                return;
            }

            var document = await DecodeDocumentAsync(MindMapFileFormat.Opml, content, null);
            var formatName = MindMapFileFormatRegistry.GetDisplayName(MindMapFileFormat.Opml);
            OpenTab(document.Root, FormatText("已导入 {0}", formatName), markdown: document.MarkdownSnapshot, dirty: true);
            StatusText = FormatText("已导入 {0}", formatName);
        });
    }

    public async Task ImportXMindAsync()
    {
        await RunFileOperationAsync(async () =>
        {
            var content = await _fileService.OpenBinaryAsync(MindMapFileFormat.XMind);
            if (content is null)
            {
                return;
            }

            var document = await DecodeDocumentAsync(MindMapFileFormat.XMind, null, content);
            var formatName = MindMapFileFormatRegistry.GetDisplayName(MindMapFileFormat.XMind);
            OpenTab(document.Root, FormatText("已导入 {0}", formatName), markdown: document.MarkdownSnapshot, dirty: true);
            StatusText = FormatText("已导入 {0}", formatName);
        });
    }

    public async Task ExportMarkdownAsync()
    {
        await RunFileOperationAsync(async () =>
        {
            var content = MindMapDocumentCodec.ToMarkdown(Root);
            await _fileService.SaveTextAsync(MindMapFileFormat.Markdown, content);
            StatusText = FormatText("已导出 {0}", MindMapFileFormatRegistry.GetDisplayName(MindMapFileFormat.Markdown));
        });
    }

    public async Task ExportOpmlAsync()
    {
        await RunFileOperationAsync(async () =>
        {
            await _fileService.SaveTextAsync(MindMapFileFormat.Opml, MindMapDocumentCodec.ToOpml(Root));
            StatusText = FormatText("已导出 {0}", MindMapFileFormatRegistry.GetDisplayName(MindMapFileFormat.Opml));
        });
    }

    public async Task ExportXMindAsync()
    {
        await RunFileOperationAsync(async () =>
        {
            await _fileService.SaveBinaryAsync(MindMapFileFormat.XMind, MindMapDocumentCodec.ToXMind(Root));
            StatusText = FormatText("已导出 {0}", MindMapFileFormatRegistry.GetDisplayName(MindMapFileFormat.XMind));
        });
    }

    public async Task ExportDrawIoAsync()
    {
        await RunFileOperationAsync(async () =>
        {
            await _fileService.SaveTextAsync(MindMapFileFormat.DrawIo, MindMapDocumentCodec.ToDrawIo(Root));
            StatusText = FormatText("已导出 {0}", MindMapFileFormatRegistry.GetDisplayName(MindMapFileFormat.DrawIo));
        });
    }

    private Task ApplyStarterTemplateAsync(string templateName, string markdown, StarterTemplate? template = null)
    {
        var label = FormatText("应用模板：{0}", templateName);
        var root = MindMapDocumentCodec.FromMarkdown(markdown);
        if (template != null)
            root.Layout = root.Layout with { Arrangement = template.Arrangement, Palette = template.Palette, Line = template.Line };
        OpenTab(root, label, dirty: true);
        StatusText = FormatText("已应用模板：{0}", templateName);
        return Task.CompletedTask;
    }

    private async Task OpenFolderFileAsync(MindMapFileItem file)
    {
        await RunFileOperationAsync(async () =>
        {
            await LoadFilePathAsync(file.FilePath, showOutline: false);
        });
    }

    private async Task LoadStartupDocumentsAsync(IReadOnlyList<string> paths, bool remembered = false)
    {
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !MindMapFileFormatRegistry.IsSupportedFile(path) || remembered && !await FileExistsAsync(path)) continue;
            try { await LoadFilePathAsync(path); }
            catch (Exception exception)
            {
                Serilog.Log.Error(exception, "Startup document load failed: {FilePath}", path);
                StatusText = FormatText("默认文件加载失败：{0}", exception.Message);
            }
        }
    }

    private async Task LoadFilePathAsync(string filePath, bool showOutline = true, bool import = false)
    {
        filePath = Path.GetFullPath(filePath);
        if (FindOpenTab(filePath) is { } existing)
        {
            if (import && existing.IsPreview) await CreateNativeDocumentAsync(existing.Root, Path.GetFileName(filePath));
            else { ActivateTab(existing); RememberOpenedFile(filePath); }
            return;
        }
        if (!await FileExistsAsync(filePath))
        {
            await RemoveRecentFileAsync(filePath);
            StatusText = "文件不存在，已从最近文件中移除";
            return;
        }

        var format = MindMapFileFormatRegistry.GetFormatFromPath(filePath);
        var fileName = Path.GetFileName(filePath);
        using var busy = await ShowDocumentBusyAsync(FormatText("正在加载：{0}", fileName));

        StatusText = FormatText("正在读取：{0}", fileName);
        string? version = null;
        LoadedMindMapDocument document;
        if (format == MindMapFileFormat.OpenMind)
        {
            var native = await Task.Run(() => DocumentFileStore.Read(filePath, stream => MindMapDocumentCodec.FromPackage(stream, filePath)));
            version = native.Version;
            document = new(native.Content, MindMapDocumentCodec.ToMarkdown(native.Content, includeLayout: false));
        }
        else document = await ReadDocumentAsync(filePath, format);

        if (format != MindMapFileFormat.OpenMind && import)
        {
            await CreateNativeDocumentAsync(document.Root, fileName);
            return;
        }

        var preview = format != MindMapFileFormat.OpenMind;
        OpenTab(document.Root, FormatText(preview ? "预览 {0}" : "打开 {0}", fileName),
            filePath, document.MarkdownSnapshot, showOutline: showOutline, fileVersion: version, preview: preview);
        RememberOpenedFile(filePath);
        await AddRecentFileAsync(filePath);
        await AddFileToFileListAsync(filePath);
        StatusText = preview ? $"只读预览：{fileName}；转为 .omind 后可编辑" : $"已打开：{fileName}";
    }

    public Task ConvertPreviewAsync() => RunFileOperationAsync(async () =>
    {
        if (!IsPreview || CurrentFilePath is not { } source) return;
        // Clone through the native codec: no callbacks or mutable nodes are shared with the source tab.
        await CreateNativeDocumentAsync(Root, Path.GetFileName(source));
    });

    private async Task CreateNativeDocumentAsync(MindMapNode root, string sourceName)
    {
        var path = NewLocalDocumentPath(Path.GetFileNameWithoutExtension(sourceName));
        var write = MindMapDocumentCodec.CapturePackageWriter(root);
        var (version, copy) = await Task.Run(() =>
        {
            var revision = DocumentFileStore.Save(path, DocumentFileStore.MissingVersion, write);
            using var stream = File.OpenRead(path);
            return (revision, MindMapDocumentCodec.FromPackage(stream));
        });
        OpenTab(copy, $"转为 OpenMind：{sourceName}", path: path, fileVersion: version);
        await AddRecentFileAsync(path);
        await AddFileToFileListAsync(path);
        StatusText = $"已生成可编辑的 .omind：{path}；源文件未修改";
    }

    private static async Task<LoadedMindMapDocument> ReadDocumentAsync(string filePath, MindMapFileFormat format)
    {
        if (format == MindMapFileFormat.XMind)
            return await DecodeDocumentAsync(format, null, null, filePath).ConfigureAwait(false);

        if (MindMapFileFormatRegistry.RequiresBinaryContent(format))
        {
            var binaryContent = await File.ReadAllBytesAsync(filePath).ConfigureAwait(false);
            return await DecodeDocumentAsync(format, null, binaryContent, filePath).ConfigureAwait(false);
        }

        if (!MindMapFileFormatRegistry.IsTextFormat(format))
        {
            return await DecodeDocumentAsync(format, null, null, filePath).ConfigureAwait(false);
        }

        var textContent = await File.ReadAllTextAsync(filePath, Encoding.UTF8).ConfigureAwait(false);
        format = DetectTextFormat(format, textContent);
        return await DecodeDocumentAsync(format, textContent, null, filePath).ConfigureAwait(false);
    }

    private static Task<LoadedMindMapDocument> DecodeDocumentAsync(
        MindMapFileFormat format,
        string? textContent,
        byte[]? binaryContent,
        string? filePath = null)
    {
        return Task.Run(() =>
        {
            var root = format == MindMapFileFormat.XMind && filePath != null && binaryContent == null
                ? MindMapDocumentCodec.ReadXMind(filePath)
                : MindMapDocumentCodec.FromDocument(format, textContent, binaryContent, filePath);

            return new LoadedMindMapDocument(root, MindMapDocumentCodec.ToMarkdown(root, includeLayout: false));
        });
    }

    private async Task SaveDocumentAsync(bool forceSaveAs)
    {
        if (_saving) return;
        _saving = true;
        try
        {
            if (_autosaveTask is { } savingInBackground) await savingInBackground;
            if (IsPreview && !forceSaveAs)
            {
                if (CurrentFilePath is { } source) await CreateNativeDocumentAsync(Root, Path.GetFileName(source));
                return;
            }
            var targetPath = CurrentFilePath ?? string.Empty;
            var pick = forceSaveAs || ActiveDocumentTab.SaveConflict || string.IsNullOrWhiteSpace(targetPath);
            if (pick)
            {
                const MindMapFileFormat preferred = MindMapFileFormatRegistry.DefaultFormat;
                var saveTarget = await _fileService.PickSaveTargetAsync(preferred, GetSuggestedFileName(preferred));
                if (saveTarget is null) return;

                targetPath = saveTarget.FilePath;
                if (saveTarget.Format != MindMapFileFormat.OpenMind || !MindMapFileFormatRegistry.IsNativeDocument(targetPath))
                    throw new IOException("编辑文档只保存为 .omind；请使用导出功能交换其他格式");
            }

            targetPath = Path.GetFullPath(targetPath);
            if (FindOpenTab(targetPath) is { } existing && existing != ActiveDocumentTab)
            {
                StatusText = "该文件已在另一个标签中打开，请选择其他保存位置";
                _applicationActionService.ShowWarningMessage(StatusText);
                return;
            }

            var tab = ActiveDocumentTab;
            var sameFile = string.Equals(tab.FilePath, targetPath, FilePathComparison);
            var expected = sameFile ? tab.FileVersion : await Task.Run(() => DocumentFileStore.GetVersion(targetPath));
            if (sameFile && tab.SaveConflict)
            {
                StatusText = "原文件有冲突，请选择不同的另存位置";
                return;
            }
            EndTyping();
            var revision = tab.EditVersion;
            var writer = MindMapDocumentCodec.CapturePackageWriter(Root, targetPath);
            string savedVersion;
            try
            {
                savedVersion = await Task.Run(() => DocumentFileStore.Save(targetPath, expected, writer));
            }
            catch (DocumentVersionConflictException) when (sameFile)
            {
                SetSaveConflict(tab, true);
                _autosavePending.Remove(tab);
                StatusText = "原文件已被其他窗口或程序修改，没有覆盖；请另存为";
                return;
            }
            if (tab.IsPreview)
            {
                var copy = await Task.Run(() => DocumentFileStore.Read(targetPath, stream => MindMapDocumentCodec.FromPackage(stream, targetPath)));
                OpenTab(copy.Content, "转为 OpenMind", path: targetPath, fileVersion: copy.Version);
                await AddRecentFileAsync(targetPath);
                await AddFileToFileListAsync(targetPath);
                StatusText = $"已保存为：{targetPath}";
                return;
            }
            tab.FileVersion = savedVersion;
            SetSaveConflict(tab, false);
            tab.CommittedVersion = revision;
            CurrentFilePath = targetPath;
            IsDirty = tab.EditVersion != revision;
            if (!IsDirty) _autosavePending.Remove(tab);
            else ScheduleAutomaticSave(tab);
            await AddRecentFileAsync(targetPath);
            await AddFileToFileListAsync(targetPath);
            StatusText = FormatText("已保存：{0}", Path.GetFileName(targetPath));
        }
        finally
        {
            _saving = false;
            if (_autosavePending.Count > 0) _autosaveTimer.Start();
        }
    }

    private string GetSuggestedFileName(MindMapFileFormat format)
    {
        if (!string.IsNullOrWhiteSpace(CurrentFilePath))
        {
            return $"{Path.GetFileNameWithoutExtension(CurrentFilePath)}.{MindMapFileFormatRegistry.GetDefaultExtension(format)}";
        }

        var title = string.IsNullOrWhiteSpace(Root.Title) ? "未命名脑图" : Root.Title.Trim();
        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            title = title.Replace(invalid, '-');
        }

        return $"{title}.{MindMapFileFormatRegistry.GetDefaultExtension(format)}";
    }

    private async Task LoadFolderFilesAsync(string folderPath)
    {
        var filePaths = await Task.Run(() => Directory
            .EnumerateFiles(folderPath)
            .Where(MindMapFileFormatRegistry.IsSupportedFile)
            .OrderByDescending(File.GetLastWriteTime)
            .ToList());

        var fileItems = new List<MindMapFileItem>();
        foreach (var filePath in filePaths)
        {
            fileItems.Add(await CreateFileItemAsync(filePath));
        }

        FolderFiles.Clear();
        foreach (var fileItem in fileItems)
        {
            FolderFiles.Add(fileItem);
        }

        SelectFolderFile(CurrentFilePath);
        OnPropertyChanged(nameof(HasFolderFiles));
        OnPropertyChanged(nameof(IsFolderEmpty));
        OnPropertyChanged(nameof(FolderSummary));
    }

    private async Task AddFileToFileListAsync(string filePath)
    {
        if (!MindMapFileFormatRegistry.IsSupportedFile(filePath))
        {
            return;
        }

        var fileItem = await CreateFileItemAsync(filePath);
        var existing = FolderFiles.FirstOrDefault(item =>
            string.Equals(item.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            var index = FolderFiles.IndexOf(existing);
            FolderFiles[index] = fileItem;
            SelectFolderFile(filePath);
            return;
        }

        FolderFiles.Insert(0, fileItem);
        SelectFolderFile(filePath);
        OnPropertyChanged(nameof(HasFolderFiles));
        OnPropertyChanged(nameof(IsFolderEmpty));
        OnPropertyChanged(nameof(FolderSummary));
    }

    private void SelectFolderFile(string? filePath)
    {
        SelectedFolderFile = filePath is null
            ? null
            : FolderFiles.FirstOrDefault(item => string.Equals(item.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<MindMapFileItem> CreateFileItemAsync(string filePath)
    {
        var modifiedAt = await Task.Run(() => File.GetLastWriteTime(filePath));
        return new MindMapFileItem(
            filePath,
            Path.GetFileNameWithoutExtension(filePath),
            Path.GetExtension(filePath),
            await CreateFilePreviewAsync(filePath),
            modifiedAt);
    }

    private static async Task<string> CreateFilePreviewAsync(string filePath)
    {
        try
        {
            var format = MindMapFileFormatRegistry.GetFormatFromPath(filePath);
            if (format == MindMapFileFormat.OpenMind)
            {
                var title = await Task.Run(() => MindMapDocumentCodec.ReadPackageTitle(filePath));
                return string.IsNullOrWhiteSpace(title) ? MindMapFileFormatRegistry.GetDisplayName(format) : title.Trim();
            }

            if (format == MindMapFileFormat.XMind)
            {
                var title = await Task.Run(() => OpenMind.Formats.XMind.XmindDocumentParser.ReadTitle(filePath));
                return string.IsNullOrWhiteSpace(title) ? "XMind 脑图" : title.Trim();
            }

            if (!MindMapFileFormatRegistry.IsTextFormat(format))
            {
                var fileInfo = await Task.Run(() => new FileInfo(filePath));
                return $"{MindMapFileFormatRegistry.GetDisplayName(format)} · {FormatFileSize(fileInfo.Length)}";
            }

            var prefix = await ReadTextPrefixAsync(filePath);
            var textFormat = DetectTextFormat(format, prefix);
            if (textFormat == MindMapFileFormat.DrawIo)
            {
                var textContent = await File.ReadAllTextAsync(filePath, Encoding.UTF8);
                var root = await Task.Run(() => MindMapDocumentCodec.FromDocument(
                    MindMapFileFormat.DrawIo,
                    textContent,
                    null,
                    filePath));
                return string.IsNullOrWhiteSpace(root.Title)
                    ? MindMapFileFormatRegistry.GetDisplayName(MindMapFileFormat.DrawIo)
                    : root.Title.Trim();
            }

            var preview = string.Join(
                Environment.NewLine,
                SplitLines(prefix)
                    .Select(line => line.Trim())
                    .Where(line => !string.IsNullOrWhiteSpace(line) && !line.StartsWith("<!--openmind-map ", StringComparison.Ordinal))
                    .Take(2));
            return string.IsNullOrWhiteSpace(preview)
                ? MindMapFileFormatRegistry.GetDisplayName(format)
                : preview;
        }
        catch (Exception exception)
        {
            Serilog.Log.Warning(exception, $"Creating file preview failed. file=\"{filePath}\"");
            return "无法预览";
        }
    }

    private static MindMapFileFormat DetectTextFormat(MindMapFileFormat format, string textContent)
    {
        return format == MindMapFileFormat.Xml && MindMapDocumentCodec.LooksLikeDrawIo(textContent)
            ? MindMapFileFormat.DrawIo
            : format;
    }

    private async Task LoadRecentFilesAsync()
    {
        RecentFiles.Clear();
        var paths = await _recentFileStore.LoadAsync(MindMapFileFormatRegistry.IsSupportedFile);
        foreach (var path in paths)
        {
            RecentFiles.Add(new RecentFileItem(path));
        }
    }

    private async Task AddRecentFileAsync(string filePath)
    {
        RemoveRecentFileCore(filePath);
        RecentFiles.Insert(0, new RecentFileItem(filePath));
        while (RecentFiles.Count > MaxRecentFiles)
        {
            RecentFiles.RemoveAt(RecentFiles.Count - 1);
        }

        await SaveRecentFilesAsync();
    }

    private async Task RemoveRecentFileAsync(string filePath, bool save = true)
    {
        RemoveRecentFileCore(filePath);
        if (save)
        {
            await SaveRecentFilesAsync();
        }
    }

    private void RemoveRecentFileCore(string filePath)
    {
        var existing = RecentFiles.FirstOrDefault(item =>
            string.Equals(item.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            RecentFiles.Remove(existing);
        }
    }

    private async Task SaveRecentFilesAsync()
    {
        await _recentFileStore.SaveAsync(RecentFiles.Select(item => item.FilePath));
    }

    private static async Task<bool> FileExistsAsync(string filePath)
    {
        return await Task.Run(() => File.Exists(filePath));
    }

    private async Task<IDisposable> ShowDocumentBusyAsync(string message)
    {
        _documentBusyDepth++;
        DocumentBusyText = message;
        IsDocumentBusy = true;
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        await Task.Delay(50);
        return new DocumentBusyScope(this);
    }

    private void HideDocumentBusy()
    {
        if (_documentBusyDepth > 0)
        {
            _documentBusyDepth--;
        }

        if (_documentBusyDepth != 0)
        {
            return;
        }

        IsDocumentBusy = false;
        DocumentBusyText = string.Empty;
    }

    private sealed class DocumentBusyScope(MainWindowViewModel viewModel) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            viewModel.HideDocumentBusy();
        }
    }

    private static async Task<string> ReadTextPrefixAsync(string filePath, int maxChars = 4096)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var buffer = new char[maxChars];
        var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length));
        return new string(buffer, 0, read);
    }

    private static string FormatFileSize(long bytes)
    {
        if (bytes >= 1024 * 1024)
        {
            return $"{bytes / 1024d / 1024d:0.#} MB";
        }

        if (bytes >= 1024)
        {
            return $"{bytes / 1024d:0.#} KB";
        }

        return $"{bytes} B";
    }

    private static IEnumerable<string> SplitLines(string value)
    {
        return value
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');
    }
}
