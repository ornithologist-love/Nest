using System.Text.Json;
using HeronSourceControl.Perforce;
using HeronUAssetDiff;

namespace GitDeck.Desktop;

internal sealed partial class MainWindow
{
    sealed record ClientLocation(string Name, string Root, string Stream, string Server, string User);

    void RememberClients() => Settings.Set("review.p4", clients.Select(client =>
    {
        var w = client.Workspace;
        return JsonSerializer.Serialize(new ClientLocation(w.Name, w.Root, w.Stream, w.P4Port, Empty(w.P4User) ?? w.Owner));
    }));

    void RestoreClients()
    {
        foreach (var value in Settings.GetStringList("review.p4"))
        {
            try
            {
                if (JsonSerializer.Deserialize<ClientLocation>(value) is not { } w || string.IsNullOrEmpty(w.Name)) continue;
                var workspace = new P4WorkspaceRecord(w.Name, w.User, "", w.Root, w.Stream,
                    P4Port: w.Server, P4User: w.User);
                if (clients.Any(c => c.ID == P4Changes.Key(workspace))) continue;
                var client = new P4Changes(this, workspace);
                clients.Add(client);
                _ = client.Refresh();
            }
            catch (JsonException) { }
        }
    }

    // Use the workspace previously selected in this application's P4 view once.
    // An explicitly empty list means the user removed it.
    async Task RestoreLastClient()
    {
        if (Settings.Contains("review.p4")) return;
        var name = new SessionMemory(AppInfo.P4SessionFile).Load()?.PendingWorkspace;
        if (string.IsNullOrWhiteSpace(name)) return;
        var initial = selectedScope;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(reviewLifetime.Token);
        request.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var (_, matches) = await P4ChangelistSource.LocalWorkspacesAsync(P4CallContext.ForEnvironment(), name, request.Token);
            if (closing || Settings.Contains("review.p4") || matches is not [var match]) return;
            await AddClient(match, (InReview || sources.Count == 0) && initial == selectedScope && activePin == null && dropdown == null);
        }
        catch (OperationCanceledException) when (closing) { }
        catch (Exception ex)
        {
            if (closing) return;
            activity.Text = T("P4 连接失败", "P4 unavailable");
            Tip(activity, ex.GetBaseException().Message);
        }
    }

    internal async Task RemoveClient(P4Changes client)
    {
        if (client.Reverting) return;
        if (!await ConfirmReviewEdits(client.ID)) return;
        clients.Remove(client);
        RemoveSource(client.ID);
        client.Dispose();
        RememberClients();
    }

    async Task AddClient(P4WorkspaceRecord workspace, bool activate = true)
    {
        var client = clients.FirstOrDefault(c => c.ID == P4Changes.Key(workspace));
        if (client == null)
        {
            clients.Add(client = new P4Changes(this, workspace));
            RememberClients();
        }
        if (activate) ShowHome();
        var initial = selectedScope;
        await client.Refresh();
        if (!activate || selectedScope != initial || !InReview || activePin != null || dropdown != null ||
            !sources.TryGetValue(client.ID, out var source)) return;
        if (source.Scopes.FirstOrDefault(s => s.Count > 0) is { } active) ShowScope(active.ID);
        else if (source.Scopes.Any(s => s.ShelfOnly))
        {
            shelvesExpanded.Add(source.ID);
            RenderNavigation();
        }
    }

    internal sealed class WorkspaceChoices
    {
        readonly Dictionary<(string Server, string User, string Client), P4WorkspaceRecord> byClient = [];
        public IEnumerable<P4WorkspaceRecord> Items => byClient.Values;
        public void Add(string server, IEnumerable<P4WorkspaceRecord> found, Func<P4WorkspaceRecord, bool> selected)
        {
            foreach (var w in found)
            {
                var key = (server, Empty(w.P4User) ?? w.Owner, w.Name);
                if (!byClient.TryGetValue(key, out var current) || (!selected(current) && selected(w)))
                    byClient[key] = w;
            }
        }
    }

    async void PickClient(Control anchor)
    {
        var panel = new ChoicePanel(this, T("搜索 P4 工作区", "Search P4 workspaces"));
        panel.Show([], T("正在查询本机工作区…", "Finding workspaces…"));
        ShowDropdown(anchor, panel, panel.Search, 485);
        if (dropdown?.Child != panel) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(reviewLifetime.Token);
        void Cancel(object? sender, VisualTreeAttachmentEventArgs e) => request.Cancel();
        panel.DetachedFromVisualTree += Cancel;
        try
        {
            var workspaces = new WorkspaceChoices();
            bool Selected(P4WorkspaceRecord w) => clients.Any(c => c.ID == P4Changes.Key(w));
            string? error = null;
            void Search(string value)
            {
                var rows = workspaces.Items.Where(w => (w.Name + " " + w.Root + " " + w.Stream)
                        .Contains(value, StringComparison.OrdinalIgnoreCase))
                    .Select(w => new Choice(w.Name, () => _ = Guard(() => AddClient(w), this),
                        w.Stream.Length == 0 ? w.Root : w.Stream, Selected(w), IconId.Module));
                panel.Show(rows, !workspaces.Items.Any() ? error ?? T("未找到本机工作区", "No local workspaces") : null);
            }
            async Task Load(P4CallContext connection)
            {
                try
                {
                    var (server, found) = await P4ChangelistSource.LocalWorkspacesAsync(connection, null, request.Token);
                    if (request.IsCancellationRequested) return;
                    if (found.Length == 0) return;
                    workspaces.Add(server, found, Selected);
                    panel.Changed = Search;
                    Search(panel.Search.Text ?? "");
                }
                catch (OperationCanceledException) when (request.IsCancellationRequested) { }
                catch (Exception ex) { error ??= ex.GetBaseException().Message; }
            }
            var environment = P4CallContext.ForEnvironment();
            await Load(environment);
            if (request.IsCancellationRequested) return;
            await Task.WhenAll(P4Installation.ReadSavedConnections()
                .Where(c => !workspaces.Items.Any(w => w.P4Port == c.Port && w.P4User == c.User))
                .Select(c => Load(P4CallContext.ForConnection(null, environment.WorkingDirectory, c.User, c.Port))));
            if (!request.IsCancellationRequested && !workspaces.Items.Any()) Search("");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { panel.Show([], ex.GetBaseException().Message); }
        finally { panel.DetachedFromVisualTree -= Cancel; }
    }
}
