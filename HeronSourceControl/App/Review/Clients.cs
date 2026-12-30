using System.Text.Json;
using HeronSourceControl.Perforce;
using HeronUAssetDiff;

namespace GitDeck.Desktop;

internal sealed partial class MainWindow
{
    sealed record ClientLocation(string Name, string Root, string Stream, string Server, string User);

    P4Changes CreateClient(P4WorkspaceRecord workspace) =>
        new(this, workspace, ReviewChanged, () => DirtyPaths, () => OpenP4Tools(workspace), RemoveClient);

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
                var client = CreateClient(workspace);
                clients.Add(client);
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
        var initial = ActiveID;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(reviewLifetime.Token);
        request.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var (_, matches) = await P4ChangelistSource.LocalWorkspacesAsync(P4CallContext.ForEnvironment(), name, request.Token);
            if (closing || Settings.Contains("review.p4") || matches is not [var match]) return;
            await AddClient(match, (InReview || review.EmptyBoard) && initial == ActiveID && dropdown == null);
        }
        catch (OperationCanceledException) when (closing) { }
        catch (Exception ex)
        {
            if (closing) return;
            activity.Text = Tr("p4.clients.p4Unavailable");
            Tip(activity, ex.GetBaseException().Message);
        }
    }

    internal async Task RemoveClient(P4Changes client)
    {
        if (client.Reverting) return;
        if (!await ConfirmReviewEdits(client.ID)) return;
        clients.Remove(client);
        if (!await CloseP4Page(client.ID)) { clients.Add(client); return; }
        RemoveSource(client.ID);
        client.Dispose();
        RememberClients();
    }

    async Task AddClient(P4WorkspaceRecord workspace, bool activate = true)
    {
        var client = clients.FirstOrDefault(c => c.ID == P4Changes.Key(workspace));
        if (client == null)
        {
            clients.Add(client = CreateClient(workspace));
            RememberClients();
        }
        if (activate) await ShowPerforce([], workspace);
        else RebuildHeader();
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
        var panel = new ChoicePanel(this, Tr("p4.clients.searchP4Workspaces"));
        panel.Show([], Tr("p4.clients.findingWorkspaces"));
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
                panel.Show(rows, !workspaces.Items.Any() ? error ?? Tr("p4.clients.noLocalWorkspaces") : null);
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
