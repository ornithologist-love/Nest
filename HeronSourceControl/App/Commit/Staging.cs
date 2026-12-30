namespace GitDeck.Desktop;

internal sealed partial class WorkspaceView
{
    static bool IsStaged(Entry f) => f.Change.Conflict == null && f.Change.Staged != ChangeKind.Unmodified;
    static bool IsWorking(Entry f) => f.Change.Conflict == null && f.Change.Unstaged is not (ChangeKind.Unmodified or ChangeKind.Ignored);
    static string StageTitle(Side side, bool all = false) => side == Side.Index
        ? all ? Tr("commit.staging.unstageAllChanges") : Tr("commit.staging.unstageChanges")
        : all ? Tr("commit.staging.stageAllChanges") : Tr("commit.staging.stageChanges");

    string StageHint(CommitRow row) => row.DirectoryPath is { } path
        ? (row.Parent.Side == Side.Index ? Tr("commit.staging.unstageFolder") : Tr("commit.staging.stageFolder")) + path
        : row.File == null && Empty(fileFilter.Text) != null
        ? row.Parent.Side == Side.Index ? Tr("commit.staging.unstageFilteredChanges") : Tr("commit.staging.stageFilteredChanges")
        : StageTitle(row.Parent.Side, row.File == null);

    void LayoutCommit()
    {
        commitBody.RowDefinitions[0].MinHeight = 85;
        commitBody.RowDefinitions[2].MinHeight = 135;
        newGroup.IsVisible = !staging;
        message.PlaceholderText = staging ? Tr("commit.staging.messageCtrlEnterToCommit") : Tr("commit.message.placeholder");
        Tip(commitButton, staging ? Tr("commit.staging.commitStagedChangesOnly") : Tr("commit.button.commit"));
        Tip(commitPush, staging ? Tr("commit.staging.commitStagedChangesAndPush") : Tr("commit.button.commitAndPush"));
    }

    public void ApplyStaging(bool enabled)
    {
        if (staging == enabled) return;
        staging = enabled;
        ++indexVersion;
        foreach (var tab in openDocs.Where(d => (d.Diff != null || d.Module || d.Loading) && (d.Id.StartsWith("index:") ||
            d.Id.StartsWith("worktree:") || d.Id.StartsWith("local:"))).ToArray())
            _ = CloseDocument(tab);
        LayoutCommit();
        UpdateChanges();
    }

    Task StageSelected(CommitRow row)
    {
        if (!staging || row.Parent.Conflict) return Task.CompletedTask;
        var side = row.Parent.Side;
        if (row.File == null) return StageFiles(row.Parent.Files, side);
        var selected = changes.SelectedItems!.OfType<CommitRow>().Where(r => r.Parent.Side == side && r.File != null)
            .Select(r => r.File!).DistinctBy(f => f.Key, Paths).ToArray();
        return StageFiles(selected.Contains(row.File) ? selected : [row.File], side);
    }

    async Task StageFiles(Entry[] files, Side side)
    {
        if (Busy || committing || !staging || files.Length == 0 || side == Side.Changelist) return;
        bool undo = side == Side.Index;
        if (!undo && files.Any(f => IsDirty(f.Key)))
            throw new InvalidOperationException(Tr("commit.staging.saveTheSelectedEditorsBefore"));
        var title = StageTitle(side, files.Length > 1);
        await ChangeIndex(title, files, (root, paths) => Task.Run(() =>
        {
            if (undo) root.Repo.UnstageFiles(paths);
            else root.Repo.StageFiles(paths);
        }));
    }

    Entry[] DiscardCandidates()
    {
        var rows = changes.SelectedItems!.Count > 0 ? changes.SelectedItems.OfType<CommitRow>()
            : changes.ItemsSource!.OfType<CommitRow>().Where(row => row.Depth == 0);
        return rows.Where(row => row.Parent.Side == Side.Worktree)
            .SelectMany(row => row.File == null ? row.Parent.Files : [row.File])
            .Where(f => IsWorking(f) && !f.Change.IsUntracked() && !f.Change.IsSubmodule)
            .DistinctBy(f => f.Key, Paths).ToArray();
    }

    async Task DiscardWorking()
    {
        if (Busy || committing || !staging) return;
        var chosen = DiscardCandidates();
        if (chosen.Length == 0)
        {
            Notice(Tr("commit.staging.noTrackedWorkingTreeChanges"));
            return;
        }
        if (chosen.Any(f => IsDirty(f.Key)))
            throw new InvalidOperationException(Tr("commit.saveTheSelectedEditorsFirst"));
        var title = Tr("commit.discardUnstagedChanges");
        if (!await Forms.Confirm(host, title, Tr("commit.staging.restoreTheseFilesFromThe") +
            "\n\n" + string.Join("\n", chosen.Select(f => f.Root.Name + " / " + f.Path)), title)) return;
        await ChangeIndex(title, chosen, (root, paths) => Task.Run(() => root.Repo.DiscardUnstaged(paths)));
    }

    async Task CloseChangeDiffs(Root root, IEnumerable<string> paths)
    {
        var ids = paths.SelectMany(path => new[] { "index:" + path, "worktree:" + path, "local:" + path }).ToHashSet(Paths);
        foreach (var doc in openDocs.Where(d => d.Owner == root && ids.Contains(d.Id)).ToArray())
            await CloseDocument(doc);
    }

    // Keep the active tab open on the same side after a partial change. Follow a file that moved to the other side.
    async Task ChangeIndex(string title, Entry[] files, Func<Root, string[], Task> action)
    {
        int request = ++indexVersion;
        var preview = activeDoc == null || (activeDoc.Diff == null && !activeDoc.Module) ? null : files.FirstOrDefault(f => f.Root == activeDoc.Owner &&
            (activeDoc.Id == "index:" + f.Path || activeDoc.Id == "worktree:" + f.Path));
        var side = activeDoc?.Id.StartsWith("index:") == true ? Side.Index : Side.Worktree;
        Document? last = null;
        await Run(title, async () =>
        {
            foreach (var batch in files.GroupBy(f => f.Root))
            {
                var paths = batch.Select(f => f.Path).ToArray();
                await action(batch.Key, paths);
                await CloseChangeDiffs(batch.Key, paths);
            }
            last = activeDoc;
            Notice($"{title}    ·    {files.Length}    ✓");
        }, full: false);
        if (preview == null || !staging || request != indexVersion || activeDoc != last || disposed) return;
        var entry = entries.FirstOrDefault(f => f.Root == preview.Root && f.Path == preview.Path &&
            (side == Side.Index ? IsStaged(f) : IsWorking(f)));
        if (entry == null)
        {
            side = side == Side.Index ? Side.Worktree : Side.Index;
            entry = entries.FirstOrDefault(f => f.Root == preview.Root && f.Path == preview.Path &&
                (side == Side.Index ? IsStaged(f) : IsWorking(f)));
        }
        if (entry == null) return;
        if (files.Length == 1 && changes.SelectedItems?.Count == 0)
            changes.SelectedItem = changes.ItemsSource!.OfType<CommitRow>().FirstOrDefault(r =>
                r.Parent.Side == side && r.File == entry);
        await ChangeDiff(entry, side);
    }
}
