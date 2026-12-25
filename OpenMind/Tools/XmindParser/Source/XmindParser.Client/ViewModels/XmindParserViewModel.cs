using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenMind.Formats.XMind;

namespace XmindParser.Client.ViewModels;

public enum XmindPreviewFormat
{
    Json,
    Markdown
}

public sealed partial class XmindTreeNodeViewModel : ObservableObject
{
    public string Title { get; }
    public ObservableCollection<XmindTreeNodeViewModel> Children { get; }
    public int ChildCount => Children.Count;
    public bool HasChildren => Children.Count > 0;

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private bool _isMatch;

    public XmindTreeNodeViewModel(XmindTopicNode model, int depth = 0)
    {
        Title = model.Title;
        Children = new ObservableCollection<XmindTreeNodeViewModel>(
            model.Children.Select(c => new XmindTreeNodeViewModel(c, depth + 1)));
        _isExpanded = depth < 2;
    }

    public void SetExpandedRecursive(bool expanded)
    {
        IsExpanded = expanded;
        foreach (var child in Children)
            child.SetExpandedRecursive(expanded);
    }

    public bool ApplySearch(string keyword)
    {
        var selfMatch = !string.IsNullOrEmpty(keyword) &&
                        Title.Contains(keyword, StringComparison.OrdinalIgnoreCase);
        var childMatched = false;

        foreach (var child in Children)
        {
            if (child.ApplySearch(keyword))
                childMatched = true;
        }

        IsMatch = selfMatch;
        if (childMatched)
            IsExpanded = true;

        return selfMatch || childMatched;
    }
}

public sealed partial class XmindParserViewModel : ObservableObject
{
    private XmindDocumentResult? _currentResult;

    [ObservableProperty]
    private string _filePath = string.Empty;

    [ObservableProperty]
    private string _fileName = string.Empty;

    [ObservableProperty]
    private bool _hasDocument;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _statusMessage = "拖放或选择一个 .xmind 文件即可查看大纲并导出纯净 JSON";

    [ObservableProperty]
    private string _formatBadge = string.Empty;

    [ObservableProperty]
    private string _topicCountBadge = string.Empty;

    [ObservableProperty]
    private string _depthBadge = string.Empty;

    [ObservableProperty]
    private string _fileSizeBadge = string.Empty;

    [ObservableProperty]
    private string _previewStats = string.Empty;

    [ObservableProperty]
    private XmindPreviewFormat _previewFormat = XmindPreviewFormat.Json;

    [ObservableProperty]
    private string _previewText = string.Empty;

    [ObservableProperty]
    private string _nodeSearchQuery = string.Empty;

    [ObservableProperty]
    private ObservableCollection<XmindTreeNodeViewModel> _rootNodes = [];

    [ObservableProperty]
    private XmindTreeNodeViewModel? _selectedNode;

    public bool IsJsonMode => PreviewFormat == XmindPreviewFormat.Json;
    public bool IsMarkdownMode => PreviewFormat == XmindPreviewFormat.Markdown;
    public string ExportButtonText => IsJsonMode ? "导出 JSON" : "导出 Markdown";
    public string SuggestedExtension => IsJsonMode ? ".json" : ".md";
    public string SuggestedExportBaseName => string.IsNullOrWhiteSpace(FileName)
        ? "xmind-export"
        : Path.GetFileNameWithoutExtension(FileName);

    [RelayCommand]
    public async Task ParseFromPathAsync()
    {
        if (string.IsNullOrWhiteSpace(FilePath))
        {
            StatusMessage = "请先输入或选择 .xmind 文件路径。";
            return;
        }

        await LoadFileAsync(FilePath.Trim().Trim('"'));
    }

    public async Task LoadFileAsync(string path)
    {
        if (IsLoading || string.IsNullOrWhiteSpace(path))
            return;

        IsLoading = true;
        FilePath = path;
        StatusMessage = $"正在解析 {Path.GetFileName(path)} ...";

        try
        {
            var result = await XmindDocumentParser.ParseFileAsync(path);
            _currentResult = result;
            FileName = result.FileName;
            FormatBadge = result.FormatLabel;
            TopicCountBadge = $"{result.TopicCount} 个主题";
            DepthBadge = $"深度 {result.MaxDepth} 层";
            FileSizeBadge = FormatFileSize(result.FileSizeBytes);
            RootNodes = [new XmindTreeNodeViewModel(result.RootTopic)];
            HasDocument = true;
            RefreshPreview();
            if (!string.IsNullOrWhiteSpace(NodeSearchQuery))
                ApplyNodeSearch(NodeSearchQuery);
            StatusMessage = $"解析成功: {result.FileName}（{result.FormatLabel}，共 {result.TopicCount} 个主题节点）";
        }
        catch (Exception ex)
        {
            StatusMessage = $"解析失败: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private void SetPreviewFormat(XmindPreviewFormat format)
    {
        PreviewFormat = format;
    }

    [RelayCommand]
    private void ExpandAllNodes()
    {
        foreach (var root in RootNodes)
            root.SetExpandedRecursive(true);
    }

    [RelayCommand]
    private void CollapseAllNodes()
    {
        foreach (var root in RootNodes)
            root.SetExpandedRecursive(false);
        if (RootNodes.Count > 0)
            RootNodes[0].IsExpanded = true;
    }

    [RelayCommand]
    private void ClearDocument()
    {
        _currentResult = null;
        HasDocument = false;
        FilePath = string.Empty;
        FileName = string.Empty;
        FormatBadge = string.Empty;
        TopicCountBadge = string.Empty;
        DepthBadge = string.Empty;
        FileSizeBadge = string.Empty;
        PreviewText = string.Empty;
        PreviewStats = string.Empty;
        NodeSearchQuery = string.Empty;
        RootNodes = [];
        StatusMessage = "已清空当前文档。";
    }

    public async Task ExportToFileAsync(string targetPath)
    {
        if (!HasDocument)
            return;

        await File.WriteAllTextAsync(targetPath, PreviewText);
        StatusMessage = $"已导出至: {targetPath}";
    }

    public void SetStatus(string message) => StatusMessage = message;

    private void RefreshPreview()
    {
        if (_currentResult == null)
        {
            PreviewText = string.Empty;
            PreviewStats = string.Empty;
            return;
        }

        PreviewText = PreviewFormat == XmindPreviewFormat.Json
            ? _currentResult.CleanJson
            : _currentResult.MarkdownOutline;

        var lines = string.IsNullOrEmpty(PreviewText) ? 0 : PreviewText.Split('\n').Length;
        PreviewStats = $"{lines} 行 · {PreviewText.Length:N0} 字符";
    }

    private void ApplyNodeSearch(string keyword)
    {
        var trimmed = keyword?.Trim() ?? string.Empty;
        foreach (var root in RootNodes)
            root.ApplySearch(trimmed);
    }

    partial void OnPreviewFormatChanged(XmindPreviewFormat value)
    {
        OnPropertyChanged(nameof(IsJsonMode));
        OnPropertyChanged(nameof(IsMarkdownMode));
        OnPropertyChanged(nameof(ExportButtonText));
        OnPropertyChanged(nameof(SuggestedExtension));
        RefreshPreview();
    }

    partial void OnNodeSearchQueryChanged(string value) => ApplyNodeSearch(value);

    private static string FormatFileSize(long bytes)
    {
        if (bytes < 1024)
            return $"{bytes} B";
        if (bytes < 1024 * 1024)
            return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }
}
