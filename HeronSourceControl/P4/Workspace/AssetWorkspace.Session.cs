using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace HeronUAssetDiff;

public sealed partial class AssetWorkspace
{
    private readonly DispatcherTimer memoryTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly CancellationTokenSource closing = new();
    private FileListViewMode changelistFileViewMode = FileListViewMode.Tree;
    private bool memoryStarted;
    private bool restoreOnSelection;
    private SessionTab? restoringTab;
    private CancellationTokenSource? restoreRequest;

    private void RestoreWorkspace(WindowSessionState? state)
    {
        if (memory == null) return;
        if (state != null)
        {
            if (!string.IsNullOrWhiteSpace(state.TextFontName)) TextDiffFontName = state.TextFontName;
            var viewMode = string.Equals(state.PendingViewMode, "list", StringComparison.OrdinalIgnoreCase)
                ? PendingViewMode.List
                : PendingViewMode.Tree;
            pendingHomeView.ApplyPreferences(state.PendingWorkspace, viewMode);
            pendingHomeView.Bookmarks = state.Bookmarks ?? [];
            changelistFileViewMode = string.Equals(state.ChangelistFileViewMode, "list", StringComparison.OrdinalIgnoreCase)
                ? FileListViewMode.List
                : FileListViewMode.Tree;

            var restored = new SessionTab?[state.Tabs.Length];
            for (var index = 0; index < state.Tabs.Length; index++)
            {
                var saved = state.Tabs[index];
                if (saved is not { Changelist: int number, Workspace: { Length: > 0 } workspace }) continue;
                var key = GetChangelistKey(number, workspace, saved.Connection);
                if (changelistTabs.TryGetValue(key, out var existing))
                {
                    restored[index] = existing;
                    continue;
                }
                restored[index] = AddChangelistTab(key, saved);
            }

            var focusedTab = state.ActiveIndex >= 0 && state.ActiveIndex < restored.Length ? restored[state.ActiveIndex] : null;
            SelectChangelistTab(focusedTab?.Header ?? homeTab.Header);
        }
        else
        {
            SelectChangelistTab(homeTab.Header);
        }

        memoryStarted = true;
        memoryTimer.Tick += (_, _) => SaveWorkspace();
        memoryTimer.Start();
    }

    private void ActivateSelectedChangelist()
    {
        var selected = ActiveChangelistTab;
        if (restoreOnSelection && !pendingStarted && ReferenceEquals(selected, homeTab))
        {
            pendingStarted = true;
            _ = pendingHomeView.InitializeAsync();
        }
        if (!ReferenceEquals(restoringTab, selected)) CancelChangelistRestore();
        if (selected?.UnopenedChange is { } change)
        {
            selected.UnopenedChange = null;
            SetChangelistContent(selected, change);
            return;
        }
        ShowActiveChangelist();
        if (restoreOnSelection && selected is { Content: null }) _ = RestoreChangelistAsync(selected);
    }

    private void CancelChangelistRestore()
    {
        if (restoringTab is not { } tab) return;
        tab.Content = null;
        restoringTab = null;
        var previous = restoreRequest;
        restoreRequest = null;
        previous?.Cancel();
    }

    private async Task RestoreChangelistAsync(SessionTab tab)
    {
        if (closing.IsCancellationRequested || !ReferenceEquals(tab, ActiveChangelistTab) || restoreRequest != null ||
            tab.Saved is not { Changelist: int number, Workspace: { } workspace } saved) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
        var token = request.Token;
        restoreRequest = request;
        restoringTab = tab;
        SetTabContent(tab, RestoreStatus(Tr("workspace.restoringChange")));
        try
        {
            P4SubmittedChangelist change;
            await stagingSlots.WaitAsync(token);
            try
            {
                if (!IsCurrentRestore()) return;
                change = await changelists.ReadAsync(number, workspace, token, saved.Connection);
            }
            finally { stagingSlots.Release(); }

            if (!IsCurrentRestore()) return;
            ClearP4ConnectionError();
            if (saved.DepotFiles is { } files)
            {
                var requested = files.ToHashSet(StringComparer.Ordinal);
                change = change with { Assets = change.Assets.Where(asset => requested.Contains(asset.DepotPath)).ToArray() };
            }
            SetChangelistContent(tab, change);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (P4ConnectionException error)
        {
            if (!IsCurrentRestore()) return;
            SetTabContent(tab, null);
            ChangelistLookup.PrepareRetry(number);
            ShowP4ConnectionError(error, workspace, saved.Connection);
        }
        catch (Exception error)
        {
            if (!IsCurrentRestore()) return;
            var status = RestoreStatus(Tr("workspace.cannotRestore", number, Environment.NewLine, error.GetBaseException().Message));
            var retry = new Button
            {
                Content = Tr("common.retry"), HorizontalAlignment = HorizontalAlignment.Left,
                Classes = { "contentButton", "buttonSecondary", "buttonSmall" },
            };
            retry.Click += async (_, _) => await RestoreChangelistAsync(tab);
            status.Children.Add(retry);
            SetTabContent(tab, status);
        }
        finally
        {
            if (ReferenceEquals(restoreRequest, request))
            {
                restoringTab = null;
                restoreRequest = null;
            }
        }

        bool IsCurrentRestore() => !token.IsCancellationRequested &&
            ReferenceEquals(restoreRequest, request) && ReferenceEquals(tab, ActiveChangelistTab);
    }

    private void SetChangelistContent(SessionTab tab, P4SubmittedChangelist change)
    {
        tab.IsPending = change.IsPending;
        if (tab.Saved is { } saved && change.SubmittedBy is { } submittedBy && saved.SubmittedBy != submittedBy)
            tab.Saved = saved with { SubmittedBy = submittedBy };
        UpdateChangelistTabTitle(tab);

        if (tab.Content is ChangelistSessionView existing)
        {
            existing.SetChangelist(change);
            return;
        }

        var view = new ChangelistSessionView(change, changelists, stagingSlots);
        view.ActionsFor = asset => pendingHomeView.ActionsFor(asset, () => SelectChangelistTab(homeTab.Header));
        view.SetViewMode(changelistFileViewMode);
        view.ViewModeChanged += mode => changelistFileViewMode = mode;
        if (tab.Saved?.FileSelection is { } selection) view.RestoreSelection(selection);
        SetTabContent(tab, view);
    }

    private void SetTabContent(SessionTab tab, Control? content)
    {
        tab.Content = content;
        if (ReferenceEquals(ActiveChangelistTab, tab)) ShowActiveChangelist();
    }

    private void SaveWorkspace()
    {
        if (!memoryStarted || memory == null) return;
        var allTabs = Sessions.Tabs.Select(header => sessionsByHeader[header]).ToArray();
        var states = new List<SessionTabState>(allTabs.Length);
        var activeIndex = -1;
        foreach (var tab in allTabs)
        {
            if (tab.Saved is not { } saved) continue;
            if (tab.Content is ChangelistSessionView change)
                saved = saved with { FileSelection = change.CaptureSelection() };
            if (ReferenceEquals(tab, ActiveChangelistTab)) activeIndex = states.Count;
            states.Add(saved);
        }
        memory.Save(new WindowSessionState(
            activeIndex,
            states.ToArray(),
            TextDiffFontName,
            pendingHomeView.SelectedWorkspace?.Name,
            pendingHomeView.ViewMode == PendingViewMode.List ? "list" : "tree",
            changelistFileViewMode == FileListViewMode.List ? "list" : "tree",
            pendingHomeView.Bookmarks));
    }

    private static ChangelistTabKey GetChangelistKey(int number, string workspace, P4WorkspaceConnection? connection) =>
        new(number, workspace.ToUpperInvariant(), connection?.Client?.ToUpperInvariant(), connection?.Port?.ToUpperInvariant(),
            connection?.User?.ToUpperInvariant());

    private static StackPanel RestoreStatus(string text) => new()
    {
        Margin = new Thickness(12), Spacing = 8,
        Children = { new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Classes = { "textSecondary" } } },
    };
}
