using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using XmindParser.Client.ViewModels;

namespace XmindParser.Client.Views;

public partial class XmindParserView : UserControl
{
    public XmindParserView()
    {
        InitializeComponent();
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private XmindParserViewModel? ViewModel => DataContext as XmindParserViewModel;

    private async void OnOpenFileClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel)
            return;

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
            return;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择 XMind 文件",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("XMind 思维导图") { Patterns = ["*.xmind"] },
                new FilePickerFileType("所有文件") { Patterns = ["*"] }
            ]
        });

        if (files.Count > 0)
        {
            var localPath = files[0].TryGetLocalPath();
            if (!string.IsNullOrEmpty(localPath))
                await viewModel.LoadFileAsync(localPath);
        }
    }

    private async void OnCopyOutputClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { HasDocument: true } viewModel)
            return;

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null)
            return;

        await clipboard.SetTextAsync(viewModel.PreviewText);
        var kind = viewModel.IsJsonMode ? "JSON" : "Markdown";
        viewModel.SetStatus($"已复制 {kind} 输出到剪贴板。");
    }

    private async void OnExportFileClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { HasDocument: true } viewModel)
            return;

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
            return;

        var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = viewModel.ExportButtonText,
            SuggestedFileName = viewModel.SuggestedExportBaseName + viewModel.SuggestedExtension,
            DefaultExtension = viewModel.SuggestedExtension.TrimStart('.'),
            FileTypeChoices = viewModel.IsJsonMode
                ? [new FilePickerFileType("JSON 文件") { Patterns = ["*.json"] }]
                : [new FilePickerFileType("Markdown 文件") { Patterns = ["*.md"] }]
        });

        var localPath = file?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(localPath))
            await viewModel.ExportToFileAsync(localPath);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var files = e.DataTransfer.TryGetFiles();
        var hasXmind = files?.Any(f =>
        {
            var p = f.TryGetLocalPath();
            return !string.IsNullOrEmpty(p) && p.EndsWith(".xmind", StringComparison.OrdinalIgnoreCase);
        }) == true;

        e.DragEffects = hasXmind ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (ViewModel is not { } viewModel)
            return;

        var files = e.DataTransfer.TryGetFiles();
        var first = files?
            .Select(f => f.TryGetLocalPath())
            .FirstOrDefault(p => !string.IsNullOrEmpty(p) && p.EndsWith(".xmind", StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrEmpty(first))
            await viewModel.LoadFileAsync(first);
    }
}
