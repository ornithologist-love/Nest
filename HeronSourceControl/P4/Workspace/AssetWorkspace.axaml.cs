using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Heron.ClientControls.Tabs;
using HeronSourceControl.Perforce;

namespace HeronUAssetDiff;

public sealed partial class AssetWorkspace : UserControl, IDisposable
{
    private static readonly Geometry CloseTabIcon = StreamGeometry.Parse("M2,1 L6,5 L10,1 L11,2 L7,6 L11,10 L10,11 L6,7 L2,11 L1,10 L5,6 L1,2 Z");
    private readonly P4ChangelistSource changelists = new();
    private readonly Dictionary<ChangelistTabKey, SessionTab> changelistTabs = [];
    private readonly Dictionary<ChangelistTabKey, Task<P4SubmittedChangelist>> inFlightChangelistLoads = [];
    private readonly Dictionary<FileDiffTabKey, SessionTab> fileDiffTabs = [];
    private readonly Dictionary<WorkspaceTab, SessionTab> sessionsByHeader = new(ReferenceEqualityComparer.Instance);
    private readonly SemaphoreSlim stagingSlots = new(2);
    private readonly PendingHomeView pendingHomeView = new();
    internal PendingHomeView Pending => pendingHomeView;
    private readonly SessionTab homeTab;
    private bool pendingStarted;
    private (string Workspace, P4WorkspaceConnection? Connection) failedP4Target;
    private bool loginDialogOpen;
    private long changeNavigation;
    private P4WorkspaceRecord? promptedLogin;

    private SessionTab? ActiveChangelistTab => Sessions.SelectedTab is { } header ? sessionsByHeader.GetValueOrDefault(header) : null;
    private DiffSessionView? ActiveComparison => ActiveChangelistTab?.Content switch
    {
        ChangelistSessionView change => change.ActiveComparison,
        PendingHomeView pending => pending.ActiveComparison,
        DiffSessionView diff => diff,
        _ => null,
    };

    private readonly SessionMemory? memory;
    private readonly WindowSessionState? savedState;
    private bool disposed;

    public AssetWorkspace() : this(null) { }

    public AssetWorkspace(string? sessionFile)
    {
        memory = sessionFile == null ? null : new SessionMemory(sessionFile);
        savedState = memory?.Load();
        InitializeComponent();
        P4VIntegrationButton.IsVisible = OperatingSystem.IsWindows();
        Sessions.SelectionChanged += _ =>
        {
            changeNavigation++;
            ClearP4ConnectionError();
            ActivateSelectedChangelist();
        };
        Sessions.OrderChanged += SaveWorkspace;
        ChangelistLookup.AttachSource(changelists);
        pendingHomeView.WorkspaceWindow = () => TopLevel.GetTopLevel(this) as Window;
        ChangelistLookup.CurrentWorkspace = () => pendingHomeView.SelectedWorkspace;
        ChangelistLookup.ChangesLoaded += (changes, workspace, filtered, _) => ShowChangelists(changes, workspace, filtered);
        ChangelistLookup.ConnectionFailed += ShowP4ConnectionError;
        pendingHomeView.OpenChangelistRequested += OnOpenPendingChangelistRequested;
        pendingHomeView.PreferencesChanged += (_, _) => SaveWorkspace();
        pendingHomeView.AuthenticationFailed += OnWorkspaceAuthenticationFailed;
        P4ChangelistSource.LoginRequired += OnLoginRequired;
        homeTab = CreateHomeTab();
        Sessions.IsVisible = false;
        DetachedFromVisualTree += (_, _) => CancelTabDrag();
    }

    public void CancelTabDrag() => Sessions.CancelDrag();

    internal Func<IEnumerable<string>>? DraftPaths { set => pendingHomeView.DraftPaths = value; }
    internal Action<P4SummaryEdit>? SaveSummaryEdit { set => pendingHomeView.SaveSummaryEdit = value; }
    internal event Action<P4WorkspaceRecord>? FilesChanged
    {
        add => pendingHomeView.FilesChanged += value;
        remove => pendingHomeView.FilesChanged -= value;
    }

    internal void OnActivated()
    {
        if (ReferenceEquals(ActiveChangelistTab, homeTab)) pendingHomeView.OnActivated();
    }

    internal async Task ShowWorkspaceAsync(P4WorkspaceRecord workspace)
    {
        pendingStarted = true;
        SelectChangelistTab(homeTab.Header);
        await pendingHomeView.ShowWorkspaceAsync(workspace);
    }

    internal void NavigateWorkspace(P4WorkspaceRecord workspace, Key key, string? depot = null,
        HistoryStart start = HistoryStart.List)
    {
        if (disposed || workspace != pendingHomeView.SelectedWorkspace) return;
        SelectChangelistTab(homeTab.Header);
        if (depot != null && key == Key.D1) pendingHomeView.ShowPendingFile(depot);
        else if (depot != null && key == Key.D0) pendingHomeView.LocateLocalFile(depot);
        else if (depot != null) pendingHomeView.ShowFileHistory(workspace, depot, start);
        else pendingHomeView.NavigatePage(key);
    }

    public async Task StartAsync(string[] arguments, P4WorkspaceRecord? workspace = null)
    {
        if (OperatingSystem.IsWindows()) RefreshP4VIntegrationButton();
        if (workspace != null) pendingStarted = true;
        RestoreWorkspace(savedState);
        if (workspace == null) await BindLinkedWorkspaceAsync(arguments);
        if (workspace != null && !disposed) await ShowWorkspaceAsync(workspace);
        await OpenRequestAsync(arguments);
        if (disposed) return;
        restoreOnSelection = true;
        ActivateSelectedChangelist();
    }

    // A P4V shortcut or a restored CL can open before the workspace tab has ever been shown.
    // Bind the exact client only. An unsupported root or unverified link remains read-only.
    private async Task BindLinkedWorkspaceAsync(string[] args)
    {
        string root;
        P4WorkspaceConnection connection;
        if (args is ["--p4v-cl" or "--p4v-files", var directory, var port, var user, var client, var charset, ..])
        {
            root = directory;
            connection = new(client, port, user) { Charset = charset };
        }
        else if (args.Length == 0 && ActiveChangelistTab?.Saved is { Workspace: { } savedRoot, Connection: { } saved })
        {
            root = savedRoot;
            connection = saved;
        }
        else return;

        if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root) ||
            string.IsNullOrWhiteSpace(connection.Client) || string.IsNullOrWhiteSpace(connection.Port) ||
            string.IsNullOrWhiteSpace(connection.User)) return;

        var linked = new P4WorkspaceRecord(connection.Client, connection.User, "", root, "",
            connection.Port, connection.User);
        try
        {
            var result = await new P4WorkspaceService().ReadClientSpecAsync(linked, closing.Token);
            if (disposed || pendingStarted || pendingHomeView.SelectedWorkspace != null || !result.Success) return;
            var spec = result.Value;
            if (spec.Client != linked.Name || !spec.Fields.ContainsKey("Update") ||
                !P4ChangelistSource.LocalPaths.Equals(Path.TrimEndingDirectorySeparator(spec.Root),
                    Path.TrimEndingDirectorySeparator(root))) return;
            pendingHomeView.BindWorkspace(linked with { Owner = spec.Owner, Stream = spec.Stream, Host = spec.Host });
        }
        catch (OperationCanceledException) when (closing.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception or OperationCanceledException)
        {
            // Opening a read-only diff does not depend on workspace discovery.
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        P4ChangelistSource.LoginRequired -= OnLoginRequired;
        SaveWorkspace();
        memoryTimer.Stop();
        closing.Cancel();
        Sessions.CancelDrag();
        DisposeTextEditor();
        ChangelistLookup.Dispose();
        ChangelistContent.Content = null;
        foreach (var tab in sessionsByHeader.Values.ToArray()) ReleaseTab(tab);
        pendingHomeView.Dispose();
        changelists.Dispose();
        closing.Dispose();
    }

    public async Task OpenRequestAsync(string[] arguments)
    {
        if (disposed) return;
        if (arguments is ["--view", var path])
        {
            await OpenFileDiffAsync(path, path, inspect: true);
            return;
        }
        if (arguments is ["--p4v-files", var directory, var server, var account, var workspaceName, var fileCharset, .. var files])
        {
            var connection = new P4WorkspaceConnection(workspaceName, server, account) { Charset = fileCharset };
            try
            {
                var selected = await changelists.ResolveSelectionAsync(directory, connection, files, closing.Token);
                foreach (var file in selected.DistinctBy(file => file.ChangeNumber).Reverse())
                    await OpenResolvedChangelistAsync(file);
            }
            catch (OperationCanceledException) when (closing.IsCancellationRequested) { }
            catch (P4ConnectionException error) { ShowP4ConnectionError(error, directory, connection); }
            catch (Exception error)
            {
                SelectChangelistTab(homeTab.Header);
                pendingHomeView.ShowOpenDiffError(error);
            }
            return;
        }
        if (arguments is ["--p4v-cl", var root, var port, var user, var client, var charset, .. var selection] &&
            DiffArguments.TryParseP4VChanges(selection, out var ids))
        {
            await ChangelistLookup.OpenChangesAsync(ids, workspaceDirectory: root, connection: new(client, port, user) { Charset = charset });
            return;
        }
        if (DiffArguments.TryReadFilePair(arguments, out var leftPath, out var rightPath))
        {
            await OpenFileDiffAsync(leftPath, rightPath);
            return;
        }
        if (DiffArguments.TryReadChangelists(arguments, out var changes, out var workspace, out var depotFiles))
            await ChangelistLookup.OpenChangesAsync(changes, depotFiles, workspace);
    }

    private async void OnOpenAsset(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择一个资产查看，或选择两个资产对比",
            FileTypeFilter = [new FilePickerFileType("Unreal 资产") { Patterns = ["*.uasset", "*.umap"] }],
            AllowMultiple = true,
        });
        var paths = files.Select(file => file.TryGetLocalPath()).OfType<string>().ToArray();
        if (paths.Length == 2) await OpenFileDiffAsync(paths[0], paths[1]);
        else foreach (var path in paths) await OpenFileDiffAsync(path, path, inspect: true);
    }

    private async Task OpenFileDiffAsync(string leftPath, string rightPath, bool inspect = false)
    {
        ClearP4ConnectionError();
        // P4V's external diff arguments specify the exact pair and its direction.
        // A changelist inferred from one side does not identify that comparison.

        var key = new FileDiffTabKey(leftPath, rightPath, inspect);
        if (!fileDiffTabs.TryGetValue(key, out var tab))
        {
            var leftName = Path.GetFileName(leftPath);
            var rightName = Path.GetFileName(rightPath);
            var title = leftPath.Length == 0 ? $"新增 · {rightName}"
                : rightPath.Length == 0 ? $"删除 · {leftName}"
                : string.Equals(leftName, rightName, StringComparison.OrdinalIgnoreCase)
                ? rightName
                : $"{leftName} ↔ {rightName}";
            var header = new WorkspaceTab(title);
            var icon = AttachTabIcon(header, P4VIcons.FileDiffIcon);
            header.CloseButton.Content = new PathIcon { Data = CloseTabIcon, Width = 12, Height = 12 };
            tab = new SessionTab(header, key, icon);
            ToolTip.SetTip(header.SelectButton, inspect ? leftPath : $"{leftPath}\n↔ {rightPath}");
            ToolTip.SetTip(header.CloseButton, "关闭标签（Ctrl+W）");
            AutomationProperties.SetName(header.CloseButton, "关闭标签");
            header.CloseButton.Click += (_, e) =>
            {
                e.Handled = true;
                CloseTab(tab);
            };
            var view = new DiffSessionView();
            tab.Content = view;
            fileDiffTabs.Add(key, tab);
            sessionsByHeader.Add(header, tab);
            Sessions.Add(header);
            Sessions.IsVisible = true;
            EmptyChangelists.IsVisible = false;
            SelectChangelistTab(header);
            if (inspect)
            {
                view.LockRevisionInputs();
                await view.OpenFilesAsync(leftPath, leftPath, leftName, leftName, leftName, inspect: true);
                return;
            }
            await view.RestoreExternalPairAsync(leftPath, rightPath);
            if (!closing.IsCancellationRequested && ReferenceEquals(tab.Content, view))
                view.ConfigureHistory(changelists, null, null, preserveCurrentPair: true);
            return;
        }

        SelectChangelistTab(tab.Header);
        if (!inspect && tab.Content is DiffSessionView existing)
            await existing.RestoreExternalPairAsync(leftPath, rightPath);
    }

    private async Task OpenResolvedChangelistAsync(P4ResolvedFileChangelist resolved)
    {
        var navigation = ++changeNavigation;
        var origin = pendingHomeView.SelectedWorkspace;
        bool IsCurrent() => !closing.IsCancellationRequested && changeNavigation == navigation &&
            pendingHomeView.SelectedWorkspace == origin;
        var key = GetChangelistKey(resolved.ChangeNumber, resolved.WorkspaceRoot, resolved.Connection);

        if (!inFlightChangelistLoads.TryGetValue(key, out var loadTask))
        {
            loadTask = changelists.ReadAsync(resolved.ChangeNumber, resolved.WorkspaceRoot, closing.Token, resolved.Connection);
            inFlightChangelistLoads[key] = loadTask;
        }

        P4SubmittedChangelist change;
        try
        {
            change = await loadTask;
        }
        catch (Exception) when (!IsCurrent()) { return; }
        finally
        {
            if (inFlightChangelistLoads.TryGetValue(key, out var current) && ReferenceEquals(current, loadTask))
                inFlightChangelistLoads.Remove(key);
        }

        // A slow describe must not take the user back to the first of two opened changes.
        if (!IsCurrent()) return;
        ShowChangelists([change], resolved.WorkspaceRoot, filtered: false);
        key = key with { Number = change.Number };
        if (changelistTabs.TryGetValue(key, out var tab))
        {
            tab.IsPending = change.IsPending;
            UpdateChangelistTabTitle(tab);
            if (tab.Content is ChangelistSessionView view && !string.IsNullOrWhiteSpace(resolved.DepotPath))
                view.SelectDepotPath(resolved.DepotPath);
        }
    }

    private async void OnOpenPendingChangelistRequested(P4WorkspaceRecord workspace, int changeNumber, string? depotPath)
    {
        try
        {
            var root = Directory.Exists(workspace.Root) ? workspace.Root : Directory.GetCurrentDirectory();
            var resolved = new P4ResolvedFileChangelist(changeNumber, depotPath ?? "", root, P4PendingService.ToConnection(workspace));
            await OpenResolvedChangelistAsync(resolved);
        }
        catch (OperationCanceledException) when (closing.IsCancellationRequested) { }
        catch (P4ConnectionException error)
        {
            ShowP4ConnectionError(error, workspace.Root, P4PendingService.ToConnection(workspace));
        }
        catch (Exception error)
        {
            pendingHomeView.ShowOpenDiffError(error);
        }
    }

    private SessionTab CreateHomeTab()
    {
        var header = new WorkspaceTab("工作区");
        var icon = AttachTabIcon(header, P4VIcons.DepotFolderIcon);
        header.CloseButton.IsVisible = false;
        ToolTip.SetTip(header.SelectButton, "本地文件与待提交列表");
        var tab = SessionTab.CreateHome(header, icon, pendingHomeView);
        sessionsByHeader.Add(header, tab);
        Sessions.Add(header);
        Sessions.SelectedTab = header;
        return tab;
    }

    private void ShowActiveChangelist()
    {
        var content = ActiveChangelistTab?.Content;
        if (!ReferenceEquals(ChangelistContent.Content, content)) ChangelistContent.Content = content;
        UpdateTextEditor();
    }

    private void ShowChangelists(IReadOnlyList<P4SubmittedChangelist> changes, string workspace, bool filtered)
    {
        ClearP4ConnectionError();
        SessionTab? first = null;
        foreach (var change in changes)
        {
            var key = GetChangelistKey(change.Number, workspace, change.Connection);
            var files = filtered ? change.Assets.Select(asset => asset.DepotPath).Distinct(StringComparer.Ordinal).ToArray() : null;
            var saved = new SessionTabState(Changelist: change.Number, Workspace: workspace, DepotFiles: files,
                Connection: change.Connection, SubmittedBy: change.SubmittedBy);
            if (!changelistTabs.TryGetValue(key, out var tab))
                tab = AddChangelistTab(key, saved);
            else
            {
                tab.Saved = saved with
                {
                    FileSelection = tab.Saved?.FileSelection,
                    SubmittedBy = saved.SubmittedBy ?? tab.Saved?.SubmittedBy,
                };
            }
            if (ReferenceEquals(restoringTab, tab)) CancelChangelistRestore();
            if (tab.Content is ChangelistSessionView existing) existing.SetChangelist(change);
            else tab.UnopenedChange = change;
            tab.IsPending = change.IsPending;
            UpdateChangelistTabTitle(tab);
            first ??= tab;
        }
        if (first == null) return;
        SelectChangelistTab(first.Header);
    }

    private void ShowP4ConnectionError(P4ConnectionException error, string workspace, P4WorkspaceConnection? connection)
    {
        if (error.LoginProblem != P4LoginProblem.None && connection != null &&
            pendingHomeView.SelectedWorkspace is { } selected && MatchesLoginTarget(selected, workspace, connection))
        {
            OnLoginRequired(workspace, connection, error.LoginProblem);
            return;
        }
        failedP4Target = (workspace, connection);
        P4FailureDetail.Text = error.Message;
        EmptyChangelists.IsVisible = false;
        ChangelistContent.IsVisible = false;
        P4Failure.IsVisible = true;
    }

    private void ClearP4ConnectionError()
    {
        P4Failure.IsVisible = false;
        ChangelistContent.IsVisible = true;
        EmptyChangelists.IsVisible = Sessions.Tabs.Count == 0;
    }

    private void OnOpenP4V(object? sender, RoutedEventArgs e)
    {
        try { P4ChangelistSource.OpenP4V(failedP4Target.Workspace, failedP4Target.Connection); }
        catch (Win32Exception) { P4FailureDetail.Text = "无法打开 P4V，请确认本机已安装 P4V。"; }
    }

    internal static bool MatchesLoginTarget(P4WorkspaceRecord ws, string root, P4WorkspaceConnection connection) =>
        P4ChangelistSource.LocalPaths.Equals(Path.TrimEndingDirectorySeparator(ws.Root), Path.TrimEndingDirectorySeparator(root)) &&
        ws.ToConnection() == (connection with { Charset = null });

    private void OnLoginRequired(string root, P4WorkspaceConnection connection, P4LoginProblem problem) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (pendingHomeView.SelectedWorkspace is { } ws && MatchesLoginTarget(ws, root, connection))
                _ = PromptWorkspaceLoginAsync(ws, connection, problem);
        });

    private void OnWorkspaceAuthenticationFailed(P4WorkspaceRecord ws, P4LoginProblem problem) =>
        _ = PromptWorkspaceLoginAsync(ws, ws.ToConnection(), problem);

    private async Task PromptWorkspaceLoginAsync(P4WorkspaceRecord ws, P4WorkspaceConnection connection, P4LoginProblem problem)
    {
        if (disposed || loginDialogOpen || promptedLogin == ws || !IsEffectivelyVisible || pendingHomeView.SelectedWorkspace != ws ||
            string.IsNullOrWhiteSpace(connection.Port) || string.IsNullOrWhiteSpace(connection.User) ||
            TopLevel.GetTopLevel(this) is not Window owner) return;

        loginDialogOpen = true;
        promptedLogin = ws;
        var token = closing.Token;
        var password = CreateLoginPasswordBox();
        var login = P4FileReview.Button("登录", true);
        var p4v = P4FileReview.Button("打开 P4V / 单点登录");
        var check = P4FileReview.Button("已登录，检查票据");
        var cancel = P4FileReview.Button("稍后");
        var status = P4FileReview.Note("");
        var panel = new StackPanel { Margin = new Avalonia.Thickness(20), Spacing = 10,
            Children = { P4FileReview.Note($"{connection.User} · {ws.Name}\n{connection.Port}"),
                P4FileReview.Note("登录后刷新原工作区。不会自动重试刚才的操作；请先核对是否已有部分完成。"),
                password, P4FileReview.Line(login, p4v), P4FileReview.Line(check, cancel), status } };
        var dialog = P4FileReview.Dialog(problem == P4LoginProblem.Expired ? "P4 登录票据已过期" : "P4 需要重新登录", panel, 565, 382);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        dialog.Closed += (_, _) => { password.Clear(); attempt.Cancel(); };
        var pending = false;
        void Update() { login.IsEnabled = !pending && !string.IsNullOrEmpty(password.Text); check.IsEnabled = p4v.IsEnabled = !pending; }
        async Task VerifyAsync(bool signIn)
        {
            if (pending) return;
            pending = true;
            var secret = signIn ? password.Text ?? "" : "";
            password.Clear();
            Update();
            try
            {
                if (signIn) await P4ChangelistSource.SignInWorkspaceAsync(ws.Root, connection, secret, attempt.Token);
                else if (await P4ChangelistSource.InspectWorkspaceLoginAsync(ws.Root, connection, attempt.Token) != P4LoginProblem.None)
                {
                    status.Text = "当前账号尚未取得有效票据。请完成 P4V 登录后再检查。";
                    return;
                }
                if (!attempt.IsCancellationRequested) dialog.Close(true);
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or ArgumentException or Win32Exception)
            { if (!attempt.IsCancellationRequested) status.Text = "未能确认登录。请检查连接、账号和密码，或使用 P4V。"; }
            finally { pending = false; if (!attempt.IsCancellationRequested) Update(); }
        }
        password.TextChanged += (_, _) => Update();
        login.Click += (_, _) => _ = VerifyAsync(true);
        check.Click += (_, _) => _ = VerifyAsync(false);
        p4v.Click += (_, _) =>
        {
            try { P4ChangelistSource.OpenP4V(ws.Root, connection); status.Text = "在 P4V 完成登录后，回到此处检查票据。"; }
            catch (Win32Exception) { status.Text = "无法打开 P4V，请确认已安装。"; }
        };
        Update();
        try
        {
            if (!await P4FileReview.ShowAsync<bool>(owner, dialog, cancel, token)) return;
            if (!disposed && pendingHomeView.SelectedWorkspace == ws)
            {
                SelectChangelistTab(homeTab.Header);
                await pendingHomeView.RefreshAfterLoginAsync(ws);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            password.Clear();
            loginDialogOpen = false;
            // Coalesce pending and local reads; explicit refresh can prompt again.
            Dispatcher.UIThread.Post(() => { if (promptedLogin == ws) promptedLogin = null; }, DispatcherPriority.Background);
        }
    }

    internal static TextBox CreateLoginPasswordBox() => new()
    {
        PasswordChar = '●', IsUndoEnabled = false, PlaceholderText = "P4 密码（单点登录请使用 P4V）",
    };

    private void RefreshP4VIntegrationButton()
    {
        var status = P4VIntegration.CheckStatus();
        if (status.IsFullyIntegrated)
        {
            P4VIntegrationButton.Content = status.FileShortcut ? "P4V · Ctrl+D" : "已接入 P4V";
            ToolTip.SetTip(P4VIntegrationButton, "管理文件对比、Ctrl+D 快捷键及整单右键菜单（先关闭 P4V）。");
        }
        else
        {
            P4VIntegrationButton.Content = "接入 P4V";
            ToolTip.SetTip(P4VIntegrationButton, "接入 P4V 文件和整单对比。可启用 Ctrl+D 查看新增和删除文件（先关闭 P4V）。");
        }
    }

    private void OnP4VIntegrationClick(object? sender, RoutedEventArgs e)
    {
        var status = P4VIntegration.CheckStatus();
        var shortcut = new MenuItem
        {
            Header = status.FileShortcut ? "恢复 P4V 原生 Ctrl+D"
                : "启用 Ctrl+D 对比新增和删除文件（原生改为 Ctrl+Alt+D）",
        };
        shortcut.Click += (_, _) => ApplyP4VIntegrationResult(P4VIntegration.Install(fileShortcut: !status.FileShortcut));
        var resync = new MenuItem { Header = status.IsFullyIntegrated ? "重新同步 P4V 配置" : "接入文件和整单菜单（不改快捷键）" };
        resync.Click += (_, _) => ApplyP4VIntegrationResult(P4VIntegration.Install());
        var uninstall = new MenuItem { Header = "取消 P4V 接入（还原默认）" };
        uninstall.Click += (_, _) => ApplyP4VIntegrationResult(P4VIntegration.Uninstall());
        var menu = new MenuFlyout { Items = { shortcut, resync } };
        if (status.IsFullyIntegrated || status.FileShortcut) menu.Items.Add(uninstall);
        menu.ShowAt(P4VIntegrationButton);
    }

    private void ApplyP4VIntegrationResult(P4VIntegrationResult result)
    {
        RefreshP4VIntegrationButton();
        P4VIntegrationStatus.Text = result.Message;
        P4VIntegrationStatus.Foreground = this.FindResource(result.Success ? "TextSuccessBrush" : "TextWarningBrush") as IBrush;
        P4VIntegrationStatus.IsVisible = true;
    }

    private SessionTab AddChangelistTab(ChangelistTabKey change, SessionTabState saved)
    {
        var title = FormatChangelistTitle(change.Number, saved.SubmittedBy);
        var header = new WorkspaceTab(title);
        var icon = AttachTabIcon(header, P4VIcons.SubmittedChangelistIcon);
        header.CloseButton.Content = new PathIcon { Data = CloseTabIcon, Width = 12, Height = 12 };
        var tab = new SessionTab(header, change, icon) { Saved = saved };
        ToolTip.SetTip(header.SelectButton, title);
        ToolTip.SetTip(header.CloseButton, "关闭标签（Ctrl+W）");
        AutomationProperties.SetName(header.CloseButton, "关闭标签");
        header.CloseButton.Click += (_, e) =>
        {
            e.Handled = true;
            CloseTab(tab);
        };
        changelistTabs.Add(change, tab);
        sessionsByHeader.Add(header, tab);
        Sessions.Add(header);
        Sessions.IsVisible = true;
        EmptyChangelists.IsVisible = false;
        return tab;
    }

    private static Image AttachTabIcon(WorkspaceTab header, Bitmap source)
    {
        var icon = new Image
        {
            Source = source,
            Width = 14,
            Height = 14,
            VerticalAlignment = VerticalAlignment.Center,
        };
        RenderOptions.SetBitmapInterpolationMode(icon, BitmapInterpolationMode.HighQuality);
        if (header.SelectButton.Content is Control existing)
        {
            header.SelectButton.Content = null;
            header.SelectButton.Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { icon, existing },
            };
        }
        return icon;
    }

    private static void UpdateChangelistTabTitle(SessionTab tab)
    {
        if (tab.Change is not { } change || tab.Saved is not { } saved) return;
        var title = FormatChangelistTitle(change.Number, saved.SubmittedBy);
        // CL 号是主信息，提交人走次要文本位：并排十几个标签时先扫到编号。
        tab.Header.Title = change.Number == 0 ? "CL default" : $"CL {change.Number}";
        tab.Header.Detail = string.IsNullOrWhiteSpace(saved.SubmittedBy) ? "" : "@" + saved.SubmittedBy;
        tab.Icon.Source = tab.IsPending
            ? P4VIcons.PendingChangelistIcon
            : P4VIcons.SubmittedChangelistIcon;
        ToolTip.SetTip(tab.Header.SelectButton, title);
        // 控件只把标题绑到无障碍名称上，提交人要在名称里补上。
        AutomationProperties.SetName(tab.Header.SelectButton, title);
    }

    private static string FormatChangelistTitle(int number, string? submittedBy)
    {
        var label = number == 0 ? "CL default" : $"CL {number}";
        return string.IsNullOrWhiteSpace(submittedBy) ? label : $"{label} @{submittedBy}";
    }

    private async void CloseTab(SessionTab tab)
    {
        if (tab.IsPinned) return;
        if (tab.Content != null && TopLevel.GetTopLevel(this) is Window window &&
            !await CanCloseTextAsync(window, tab.Content)) return;
        var tabs = Sessions.Tabs;
        var index = IndexOfTab(tabs, tab.Header);
        if (index < 0) return;
        if (ReferenceEquals(ActiveChangelistTab, tab))
        {
            SelectChangelistTab(index + 1 < tabs.Count ? tabs[index + 1] : index > 0 ? tabs[index - 1] : homeTab.Header);
        }
        Sessions.Remove(tab.Header);
        Sessions.IsVisible = Sessions.Tabs.Count > 1;
        ReleaseTab(tab);
    }

    private void ReleaseTab(SessionTab tab)
    {
        if (tab.IsPinned) return;
        if (ReferenceEquals(restoringTab, tab)) CancelChangelistRestore();
        sessionsByHeader.Remove(tab.Header);
        if (tab.Change is { } change) changelistTabs.Remove(change);
        if (tab.FileDiff is { } diff) fileDiffTabs.Remove(diff);
        if (tab.Content is IDisposable disposable) disposable.Dispose();
    }

    private void SelectChangelistTab(WorkspaceTab? header)
    {
        if (ReferenceEquals(Sessions.SelectedTab, header)) ActivateSelectedChangelist();
        else Sessions.SelectedTab = header;
        if (header == null) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(Sessions.SelectedTab, header) && header.IsEffectivelyVisible)
                header.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    private static int IndexOfTab(IReadOnlyList<WorkspaceTab> tabs, WorkspaceTab? header)
    {
        for (var index = 0; index < tabs.Count; index++)
            if (ReferenceEquals(tabs[index], header)) return index;
        return -1;
    }

    private async Task RefreshChangeAsync(SessionTab tab, ChangelistSessionView view)
    {
        if (tab.Refreshing || tab.Saved is not { Changelist: int number, Workspace: { } root } saved) return;
        tab.Refreshing = true;
        view.SetRefreshMessage("正在重新读取文件和差异…");
        try
        {
            var change = await changelists.ReadAsync(number, root, closing.Token, saved.Connection);
            if (disposed || tab.Content != view || tab.Saved != saved) return;
            if (saved.DepotFiles is { } files)
            {
                var requested = files.ToHashSet(StringComparer.Ordinal);
                change = change with { Assets = change.Assets.Where(f => requested.Contains(f.DepotPath)).ToArray() };
            }
            SetChangelistContent(tab, change);
        }
        catch (OperationCanceledException) when (closing.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!disposed && tab.Content == view)
                view.SetRefreshMessage("刷新失败，仍显示上次内容。 " + error.GetBaseException().Message);
        }
        finally { tab.Refreshing = false; }
    }

    public void HandleShortcut(KeyEventArgs e)
    {
        if (e.Handled || pendingHomeView.HandleDragKey(e) || P4PairDrag.HandleKey(e)) return;
        if (ActiveComparison?.HandleHistoryShortcut(e) == true)
        {
            e.Handled = true;
            return;
        }
        if (e.KeyModifiers == KeyModifiers.None && e.Key == Key.F5 &&
            ActiveChangelistTab is { Content: ChangelistSessionView view } active)
        {
            _ = RefreshChangeAsync(active, view);
            e.Handled = true;
            return;
        }
        if (e.KeyModifiers == KeyModifiers.Control && e.Key is Key.D0 or Key.D1 or Key.D2)
        {
            SelectChangelistTab(homeTab.Header);
            pendingHomeView.NavigatePage(e.Key);
            e.Handled = true;
            return;
        }
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            switch (e.Key)
            {
                case Key.W when ActiveChangelistTab is { IsPinned: false } tab:
                    CloseTab(tab);
                    e.Handled = true;
                    return;
                case Key.Tab when Sessions.Tabs.Count > 1:
                    var direction = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1;
                    var tabs = Sessions.Tabs;
                    var current = IndexOfTab(tabs, Sessions.SelectedTab);
                    var count = tabs.Count;
                    var next = current < 0 ? (direction > 0 ? 0 : count - 1) : (current + direction + count) % count;
                    SelectChangelistTab(tabs[next]);
                    e.Handled = true;
                    return;
            }
        }

        // Keep a side preview mounted while the user works in the file list, but route keys by focus.
        var activeView = ActiveChangelistTab?.Content;
        if (ActiveComparison is { } comparison && (activeView is not PendingHomeView || comparison.IsKeyboardFocusWithin) &&
            comparison.HandleShortcut(e) || activeView is PendingHomeView pending && pending.HandleShortcut(e))
            e.Handled = true;
        else if (ActiveChangelistTab?.Content is ChangelistSessionView change && change.HandleShortcut(e))
            e.Handled = true;
        else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.G)
        {
            ChangelistLookup.FocusLookup();
            e.Handled = true;
        }
    }

    private readonly record struct ChangelistTabKey(int Number, string Workspace, string? Client, string? Port, string? User);
    private readonly record struct FileDiffTabKey(string LeftPath, string RightPath, bool Inspect);
    private sealed class SessionTab
    {
        public SessionTab(WorkspaceTab header, ChangelistTabKey change, Image icon)
        {
            Header = header;
            Change = change;
            Icon = icon;
        }

        public SessionTab(WorkspaceTab header, FileDiffTabKey fileDiff, Image icon)
        {
            Header = header;
            FileDiff = fileDiff;
            Icon = icon;
        }

        private SessionTab(WorkspaceTab header, Image icon, Control content, bool isPinned)
        {
            Header = header;
            Icon = icon;
            Content = content;
            IsPinned = isPinned;
        }

        public static SessionTab CreateHome(WorkspaceTab header, Image icon, Control content) =>
            new(header, icon, content, isPinned: true);

        public WorkspaceTab Header { get; }
        public Image Icon { get; }
        public bool IsPinned { get; }
        public ChangelistTabKey? Change { get; }
        public FileDiffTabKey? FileDiff { get; }
        public Control? Content { get; set; }
        public P4SubmittedChangelist? UnopenedChange { get; set; }
        public SessionTabState? Saved { get; set; }
        public bool IsPending { get; set; }
        public bool Refreshing { get; set; }
    }
}
