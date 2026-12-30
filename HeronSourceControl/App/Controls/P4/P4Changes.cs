using HeronUAssetDiff;

namespace GitDeck.Desktop;

// Only associated clients participate. An initial opened-files result can be
// displayed before shelf summaries arrive. "describe -S" is lazy per CL.
internal sealed class P4Changes(Window host, P4WorkspaceRecord workspace, Action<ChangeSource> publish,
    Func<IEnumerable<string>> dirtyPaths, Action? manage = null, Func<P4Changes, Task>? remove = null) : IDisposable
{
    readonly P4PendingService service = new();
    readonly P4ChangelistSource source = new();
    readonly CancellationTokenSource lifetime = new();
    readonly Dictionary<int, string> shelfStatus = [];
    readonly Dictionary<int, Task> reading = [];
    readonly Dictionary<int, ChangeScope> scopes = [];
    Task? refreshTask;
    int revision;
    PendingSnapshot? snapshot;
    long lastRead;
    bool refreshing, openingSubmit, returningFromSubmit;
    P4SubmitCheck? submitCheck;
    string? submitMessage;
    public bool Reverting { get; private set; }
    string? error;
    static ChangeProvider Provider => new("P4", IconId.Shelve, Tr("p4.changes.workspace"),
        Tr("p4.changes.manageP4Workspace"), MultipleScopes: true);
    public P4WorkspaceRecord Workspace => workspace;
    public string ID { get; } = Key(workspace);
    public static string Key(P4WorkspaceRecord w) => $"p4:{w.P4Port}\n{Empty(w.P4User) ?? w.Owner}\n{w.Name}";
    string DirectoryPath => Directory.Exists(workspace.Root) ? workspace.Root : Directory.GetCurrentDirectory();

    internal void UseSnapshot(PendingSnapshot pending)
    {
        if (snapshot != null && snapshot.LoadedAt >= pending.LoadedAt) return;
        snapshot = pending;
        lastRead = Environment.TickCount64;
        revision++;
        scopes.Clear();
        error = pending.ShelfWarning;
        Publish();
    }

    public Task Refresh() => RequestRefresh(false);

    Task RequestRefresh(bool background)
    {
        if (lifetime.IsCancellationRequested) return Task.CompletedTask;
        return refreshTask is { IsCompleted: false } ? refreshTask : refreshTask = RefreshCore(background);
    }

    // An external tool can open or move files without changing their timestamps.
    // Coalesce rapid window switches and leave an unchanged tree in place.
    public Task OnActivated()
    {
        if (Reverting || openingSubmit || (!returningFromSubmit && (lastRead == 0 || Environment.TickCount64 - lastRead < 5000)))
            return Task.CompletedTask;
        returningFromSubmit = false;
        return RequestRefresh(true);
    }

    static bool SameChanges(PendingSnapshot previous, PendingSnapshot current) =>
        previous.Changelists.Count == current.Changelists.Count &&
        previous.Changelists.Zip(current.Changelists).All(pair =>
            pair.First.Number == pair.Second.Number && pair.First.HasShelf == pair.Second.HasShelf &&
            pair.First.Description == pair.Second.Description && pair.First.Files.SequenceEqual(pair.Second.Files));

    // An unavailable shelf listing says nothing about the existence of a shelf.
    // Keep its known files, but take opened files only from the current result.
    static PendingSnapshot KeepShelves(PendingSnapshot previous, PendingSnapshot pending)
    {
        var shelves = previous.Changelists.Where(c => c.HasShelf).ToDictionary(c => c.Number);
        if (shelves.Count == 0) return pending;
        var current = pending.Changelists.Select(c => shelves.Remove(c.Number, out var prior)
            ? c with { HasShelf = true, ShelfFiles = prior.ShelfFiles } : c).ToArray();
        return pending with { Changelists = [.. current, .. shelves.Values.Select(c => c with { Files = [] })] };
    }

    async Task RefreshCore(bool background)
    {
        refreshing = true;
        if (!background)
        {
            error = null;
            Publish();
        }
        try
        {
            var pending = await service.LoadPendingWithShelvesAsync(workspace, lifetime.Token, opened =>
                Dispatcher.UIThread.Post(() =>
                {
                    if (lifetime.IsCancellationRequested || !refreshing || snapshot != null) return;
                    snapshot = opened;
                    scopes.Clear();
                    Publish();
                }));
            if (lifetime.IsCancellationRequested) return;
            var previousMessage = submitMessage;
            if (!openingSubmit && !returningFromSubmit && submitCheck is { } check)
            {
                var result = await P4ChangelistSource.ReadSubmitStatusAsync(check, pending, lifetime.Token);
                if (lifetime.IsCancellationRequested) return;
                if (ReferenceEquals(check, submitCheck))
                {
                    submitMessage = result.Message;
                    if (result.SubmittedNumber != null) submitCheck = null;
                }
            }
            if (background && previousMessage == submitMessage && snapshot != null &&
                error == pending.ShelfWarning && SameChanges(snapshot, pending)) return;
            if (pending.ShelfWarning == null)
            {
                revision++;
                reading.Clear();
                shelfStatus.Clear();
            }
            else if (snapshot != null) pending = KeepShelves(snapshot, pending);
            snapshot = pending;
            scopes.Clear();
            error = pending.ShelfWarning;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { error = ex.GetBaseException().Message; }
        finally
        {
            lastRead = Environment.TickCount64;
            refreshing = false;
        }
        Publish();
    }

    void Publish(int? changed = null)
    {
        if (lifetime.IsCancellationRequested) return;
        if (changed is { } number) scopes.Remove(number);
        ChangeScope Current(PendingChangelistItem item) => scopes.TryGetValue(item.Number, out var cached)
            ? cached : scopes[item.Number] = Scope(item);
        publish(new ChangeSource(ID, workspace.Name, Provider, workspace.Stream, workspace.Root,
            snapshot?.Changelists.Select(Current).ToArray() ?? [], Refresh,
            manage, remove == null ? null : () => remove(this),
            error ?? (refreshing ? Tr("p4.changes.refreshing") : null), error != null) { P4Workspace = workspace, P4SubmitMessage = submitMessage });
    }

    ChangeScope Scope(PendingChangelistItem cl)
    {
        var id = new ScopeID(ID, cl.Number);
        var sections = new List<ChangeSection>();
        ReviewFile FileItem(PendingFileItem file)
        {
            var kind = file.IsAdded ? ChangeKind.Added : file.IsRemoved ? ChangeKind.Deleted : ChangeKind.Modified;
            var path = file.DepotPath;
            var stream = workspace.Stream.TrimEnd('/');
            var relative = stream.Length > 0 && path.StartsWith(stream + "/", StringComparison.Ordinal)
                ? path[(stream.Length + 1)..] : path.TrimStart('/');
            var layer = file.IsShelved ? ChangeLayer.Shelf : ChangeLayer.Opened;
            return new(new(id, layer, path), P4ChangelistSource.DisplayPath(relative), kind, token => Read(file, token),
                Revisions: new(file.RevisionText, file.IsShelved ? revision.ToString() : null));
        }
        if (cl.Files.Count > 0)
            sections.Add(new(ChangeLayer.Opened, cl.Files.Select(FileItem).ToArray()));
        if (cl.HasShelf && cl.ShelfFiles?.Count != 0)
            sections.Add(new(ChangeLayer.Shelf, cl.ShelfFiles?.Select(FileItem).ToArray() ?? [],
                cl.ShelfFiles == null ? () => ReadShelf(cl.Number) : null, shelfStatus.GetValueOrDefault(cl.Number),
                reading.ContainsKey(cl.Number)));
        string title = cl.IsDefault ? "default" : "CL " + cl.DisplayNumber;
        return new(id, title, cl.IsDefault ? "" : cl.SingleLineDescription,
            workspace.Name + " · " + cl.DisplayNumber, [.. sections], cl.Description,
            cl.Files.Count == 0 ? null : files => OpenSubmit(cl, files),
            cl.Files.Count == 0 ? null : (files, unchanged) => Revert(cl, files, unchanged));
    }

    Task<P4LocalFile[]> OpenedFiles(PendingChangelistItem cl, ReviewFile[] selection, CancellationToken token)
    {
        var id = new ScopeID(ID, cl.Number);
        if (selection.Any(f => f.ID.Scope != id || f.ID.Version != ChangeLayer.Opened))
            throw new InvalidOperationException(Tr("p4.changes.selectOpenedFilesInThis"));
        var paths = selection.Select(f => f.ID.Path).ToHashSet(StringComparer.Ordinal);
        var files = cl.Files.Where(f => paths.Contains(f.DepotPath)).ToArray();
        if (files.Length != paths.Count) throw new IOException(Tr("p4.changes.filesChangedRefreshAndRetry"));
        return P4ChangelistSource.PendingSelectionAsync(workspace, files, token);
    }

    async Task<string?> OpenSubmit(PendingChangelistItem cl, ReviewFile[] selection)
    {
        if (lifetime.IsCancellationRequested || selection.Length == 0) return null;
        if (Reverting || openingSubmit) return Tr("p4.changes.workspaceBusyTryAgainShortly");
        openingSubmit = true;
        var refresh = false;
        try
        {
            var token = lifetime.Token;
            var files = await OpenedFiles(cl, selection, token);
            var review = await P4SubmitReview.ChooseAsync(host, workspace, service, source, files, true,
                dirtyPaths, () => refresh = true, token);
            if (review == null) return refresh
                ? Tr("p4.changes.submitCancelledConfirmedUpdatesAnd")
                : null;
            refresh = true;
            submitMessage = null;
            submitCheck = null;
            returningFromSubmit = false;
            return await review.ApplyAsync(workspace, service, AppInfo.DataDirectory, dirtyPaths(), token, check =>
            {
                submitCheck = check;
                returningFromSubmit = true;
            });
        }
        finally
        {
            openingSubmit = false;
            if (refresh) await RefreshAfterEdit();
        }
    }

    async Task Revert(PendingChangelistItem cl, ReviewFile[] selection, bool unchangedOnly)
    {
        if (Reverting || openingSubmit || lifetime.IsCancellationRequested || selection.Length == 0) return;
        Reverting = true;
        var refresh = false;
        try
        {
            var token = lifetime.Token;
            var files = await OpenedFiles(cl, selection, token);
            files = unchangedOnly ? files.Where(f => f.Action == "edit").ToArray() :
                await P4ChangelistSource.IncludeMovedFilesAsync(workspace, files, token);
            if (files.Length == 0) throw new InvalidOperationException(Tr("p4.changes.noEditsToRevert"));
            var review = await P4FileReview.ChooseRevertAsync(host, workspace, files, unchangedOnly, source, token);
            if (review == null) return;
            P4FileReview.EnsureSaved(review.Files.Select(f => f.Path), dirtyPaths());
            refresh = true;
            if (review.KeepEdits)
                await P4ChangelistSource.UndoMoveAsync(workspace, review.Files, token);
            else
                await P4ChangelistSource.RevertLocalFilesAsync(workspace, review.Files, unchangedOnly, token,
                    review.GetLatest, review.Reopen);
        }
        finally
        {
            Reverting = false;
            if (refresh) await RefreshAfterEdit();
        }
    }

    async Task RefreshAfterEdit()
    {
        // An in-flight background read may have started before the command.
        if (refreshTask is { IsCompleted: false } prior) await prior;
        if (!lifetime.IsCancellationRequested) await Refresh();
    }

    Task ReadShelf(int number)
    {
        if (snapshot == null || lifetime.IsCancellationRequested) return Task.CompletedTask;
        if (reading.TryGetValue(number, out var task)) return task;
        return reading[number] = LoadShelf(number, revision);
    }

    async Task LoadShelf(int number, int generation)
    {
        // Register the task before publishing so the tree and the version switch
        // can await the same request, even if the source responds synchronously.
        await Task.Yield();
        if (generation != revision || lifetime.IsCancellationRequested || snapshot == null) return;
        shelfStatus[number] = Tr("p4.changes.readingShelvedFiles");
        Publish(number);
        try
        {
            var files = await source.ReadShelfFilesAsync(number, DirectoryPath,
                P4PendingService.ToConnection(workspace), lifetime.Token);
            if (lifetime.IsCancellationRequested || generation != revision) return;
            snapshot = snapshot with
            {
                Changelists = snapshot.Changelists.Select(c => c.Number == number ? c with { ShelfFiles = files } : c).ToArray()
            };
            shelfStatus.Remove(number);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { if (generation == revision) shelfStatus[number] = ex.GetBaseException().Message; }
        finally
        {
            if (generation == revision)
            {
                reading.Remove(number);
                Publish(number);
            }
        }
    }

    async Task<Comparison> Read(PendingFileItem file, CancellationToken token)
    {
        var asset = P4ChangelistSource.CreatePreviewAsset(file, DirectoryPath, P4PendingService.ToConnection(workspace));
        var files = await source.StageAsync(asset, token);
        string left = asset.Left == null ? Tr("diff.title.empty") : "#" + asset.Left.Revision;
        string right = asset.UsesLocalRight ? Tr("p4.changes.workingTree") :
            file.IsRemoved ? Tr("conflicts.status.deleted") : Tr("p4.changes.shelf", file.ChangeNumber);
        var local = asset.UsesLocalRight ? files.RightPath : null;
        if (asset.IsText)
        {
            using (files)
            {
                var before = await DiffSessionView.ReadTextContentAsync(files.LeftPath, token) ?? "";
                var after = await DiffSessionView.ReadTextFileAsync(files.RightPath, true, token);
                return new(left, right, before, after?.Content ?? "", local, Encoding: after?.Encoding,
                    CopyPath: async () => local ??
                        await service.ResolveLocalPathAsync(workspace, file.DepotPath, lifetime.Token) ?? file.DepotPath);
            }
        }
        return await Comparison.OpenAsset(file.FileName, left, right, local,
            new(files.LeftPath, asset.Left?.Spec), new(files.RightPath, asset.Right?.Spec ?? right), files, token,
            view => view.ConfigureHistory(source, asset.WorkspaceDirectory, asset.Connection, asset), image: asset.IsImage);
    }

    public void Dispose()
    {
        lifetime.Cancel();
        source.Dispose();
        lifetime.Dispose();
    }
}
