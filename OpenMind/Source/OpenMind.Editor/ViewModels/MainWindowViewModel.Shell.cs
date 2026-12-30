using Avalonia;
using OpenMind.MindView;
using System.Globalization;
using System.Text;
using OpenMind.Services;

namespace OpenMind.ViewModels;

public partial class MainWindowViewModel
{
    public void NewWindow()
    {
        _applicationActionService.OpenNewWindow();
        StatusText = Tr("status.newWindow");
    }

    public void Close()
    {
        _applicationActionService.CloseMainWindow();
    }

    public void ToggleWorkspacePane()
    {
        IsWorkspacePaneVisible = !IsWorkspacePaneVisible;
        StatusText = IsWorkspacePaneVisible ? Tr("status.sidebarShown") : Tr("status.immersive");
    }

    private static string PrimaryCommandText => OperatingSystem.IsMacOS() ? "⌘" : "Ctrl";

    private static string FormatText(string format, params object[] args)
    {
        return string.Format(L10n.Catalog.FormatCulture, format, args);
    }

    private static int CountMarkdownLines(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return 0;
        }

        var lineCount = 1;
        foreach (var character in value)
        {
            if (character == '\n')
            {
                lineCount++;
            }
        }

        return lineCount;
    }

    private static int CountMarkdownCharacters(string value)
    {
        var characterCount = 0;
        foreach (var character in value)
        {
            if (character is not '\r' and not '\n')
            {
                characterCount++;
            }
        }

        return characterCount;
    }

    private void OnIsMarkdownModeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsOutlineMode));
        OnPropertyChanged(nameof(EditorPaneTitle));
        OnPropertyChanged(nameof(MarkdownStatsSummary));
        OnPropertyChanged(nameof(MarkdownOutlineStatus));
        OnPropertyChanged(nameof(ToggleEditorToolTip));
        OnPropertyChanged(nameof(CenterRootToolTip));
    }

    private void OnIsWorkspacePaneVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(IsWorkspacePaneHidden));
        OnPropertyChanged(nameof(ToggleWorkspacePaneText));
        OnPropertyChanged(nameof(ToggleWorkspacePaneToolTip));
    }

    private void OnSelectedNodeChanged(MindMapNode? value)
    {
        _rangeAnchor = null;
        if (_lastEditNode != value && _lastEditNode is not null) EndTyping();
        SelectedNodes = value is null ? new HashSet<MindMapNode>() : new HashSet<MindMapNode> { value };
        OnPropertyChanged(nameof(SelectedNodeSummary));
        RefreshSelectedNodeCommands();
    }

    private void OnCurrentFilePathChanged(string? value)
    {
        OnPropertyChanged(nameof(CurrentDocumentName));
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(DocumentTitle));
        OnPropertyChanged(nameof(HasCurrentFile));
        OnPropertyChanged(nameof(IsBlankDocument));
    }

    private void OnIsDirtyChanged(bool value)
    {
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(DocumentTitle));
        OnPropertyChanged(nameof(IsBlankDocument));
        RefreshMarkdownStats();
    }

    private void OnSelectedFolderFileChanged(MindMapFileItem? value)
    {
        if (value is null
            || string.Equals(value.FilePath, CurrentFilePath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _ = OpenFolderFileAsync(value);
    }

    private void OnMarkdownTextChanged(string value)
    {
        RefreshMarkdownStats();
        if (_isSyncingMarkdownFromTree || _isApplyingMarkdown || !IsMarkdownMode || IsPreview)
        {
            return;
        }

        ApplyMarkdownToTree();
    }

    private void RefreshMarkdownStats()
    {
        OnPropertyChanged(nameof(MarkdownStatsSummary));
        OnPropertyChanged(nameof(MarkdownOutlineStatus));
        if (IsMarkdownMode)
        {
            OnPropertyChanged(nameof(EditorPaneTitle));
        }
    }

    private bool _runningFileOperation;

    private async Task RunFileOperationAsync(Func<Task> operation)
    {
        if (_runningFileOperation) return;
        _runningFileOperation = true;
        try
        {
            await operation();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Serilog.Log.Error(exception, "File operation failed.");
            StatusText = exception.Message;
        }
        finally
        {
            _runningFileOperation = false;
        }
    }
}
