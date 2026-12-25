using OpenMind.MindView;
using OpenMind.Services;

namespace OpenMind.ViewModels;

public partial class MainWindowViewModel
{
    private readonly WorkspaceSessionStore _sessionStore;
    private readonly bool _rememberWorkspace;
    private readonly Dictionary<string, WorkspaceSessionStore.Viewport> _changedViewports = new(WorkspaceSessionStore.PathComparer);
    private bool _restoringWorkspace = true;
    private string? _lastOpenDirectory;
    private WorkspaceSessionStore.OpenTabs? _lastSavedTabs;
    internal event Action? WorkspaceSessionChanged;
    internal Task StartupDocuments { get; }

    private async Task RestoreWorkspaceAsync(IReadOnlyList<string> paths, string? active, bool remembered)
    {
        try
        {
            await LoadStartupDocumentsAsync(paths, remembered);
            if (active != null && FindOpenTab(active) is { } selected) ActivateTab(selected);
            if (!remembered && CurrentFilePath is { } path) SetLastOpenDirectory(path);
        }
        finally
        {
            _restoringWorkspace = false;
            if (remembered || paths.Count > 0) WorkspaceSessionChanged?.Invoke();
        }
    }

    private void RememberOpenedFile(string path)
    {
        if (_restoringWorkspace) return;
        SetLastOpenDirectory(path);
        WorkspaceSessionChanged?.Invoke();
    }

    private void SetLastOpenDirectory(string path)
    {
        _lastOpenDirectory = Path.GetDirectoryName(path);
        if (_fileService is AvaloniaMindMapFileService dialog) dialog.LastOpenDirectory = _lastOpenDirectory;
    }

    private MindMapViewportState? ReadViewport(string path)
    {
        var saved = _sessionStore.Read().Views;
        if (saved == null) return null;
        foreach (var (file, viewport) in saved)
            if (WorkspaceSessionStore.PathComparer.Equals(file, path) && viewport is { IsValid: true }) return viewport.ToState();
        return null;
    }

    internal void RememberViewport(DocumentTab tab, MindMapViewportState state)
    {
        if (tab.Viewport == state) return;
        var viewport = new WorkspaceSessionStore.Viewport(state.Zoom, state.CenterFromRoot.X, state.CenterFromRoot.Y);
        if (!viewport.IsValid) return;
        tab.Viewport = state;
        if (tab.FilePath is { } path) _changedViewports[path] = viewport;
    }

    internal void RememberViewportForNewPath(DocumentTab tab)
    {
        if (tab.FilePath is { } path && tab.Viewport is { } state)
            _changedViewports[path] = new(state.Zoom, state.CenterFromRoot.X, state.CenterFromRoot.Y);
    }

    internal void SaveWorkspaceSession()
    {
        if (_restoringWorkspace || !_rememberWorkspace && _changedViewports.Count == 0) return;
        WorkspaceSessionStore.OpenTabs? tabs = _rememberWorkspace ? new(
            _documentTabs.Select(tab => tab.FilePath).OfType<string>().Distinct(WorkspaceSessionStore.PathComparer).Take(80).ToArray(),
            ActiveDocumentTab.FilePath, _lastOpenDirectory) : null;
        if (_changedViewports.Count == 0 && (tabs == null || _lastSavedTabs is { } last
            && WorkspaceSessionStore.PathComparer.Equals(last.ActivePath, tabs.ActivePath)
            && WorkspaceSessionStore.PathComparer.Equals(last.LastDirectory, tabs.LastDirectory)
            && last.Paths.SequenceEqual(tabs.Paths, WorkspaceSessionStore.PathComparer))) return;
        if (_sessionStore.Save(tabs, _changedViewports))
        {
            _lastSavedTabs = tabs;
            _changedViewports.Clear();
        }
    }
}
