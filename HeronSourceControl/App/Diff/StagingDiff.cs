namespace GitDeck.Desktop;

internal sealed partial class WorkspaceView
{
    int indexVersion;

    // git cat-file :path reads stage zero. A rename's old path belongs only to the side that renamed it.
    static (string Before, string After) StagingTexts(Entry file, Side side)
    {
        var (root, change) = file;
        string Index(string path) => root.Repo.FileAtRevision("", path)
            ?? throw new IOException(Tr("diff.staging.theIndexChangedRefreshAnd"));
        if (side == Side.Index)
        {
            var before = change.Staged == ChangeKind.Added || root.State.Branch.Oid == null ? "" :
                root.Repo.FileAtRevision("HEAD", change.OrigPath ?? file.Path) ?? "";
            return (before, change.Staged == ChangeKind.Deleted ? "" : Index(file.Path));
        }
        var oldPath = change.Unstaged is ChangeKind.Renamed or ChangeKind.Copied ? change.OrigPath : null;
        var original = change.Unstaged is ChangeKind.Untracked or ChangeKind.Added ? "" : Index(oldPath ?? file.Path);
        return (original, change.Unstaged == ChangeKind.Deleted ? "" : WorkText(root, file.Path));
    }

    async Task ChangeDiff(Entry file, Side side)
    {
        if (file.Root != Target) return;
        if (file.Change.IsSubmodule && file.Change.Conflict == null)
        {
            await ShowModuleChange(file, side);
            return;
        }
        if (side == Side.Changelist || file.Change.Conflict != null)
        {
            await LocalDiff(file);
            return;
        }
        if (!staging) return;
        if (IsUnrealAsset(file.Path))
        {
            await ShowAssetChange(file, side);
            return;
        }
        bool undo = side == Side.Index;
        var index = Tr("diff.staging.index");
        var id = undo ? "index" : "worktree";
        var kind = undo ? file.Change.Staged : file.Change.Unstaged;
        var title = undo ? "HEAD  " + ShortId(file.Root.State.Branch.Oid) : index;
        var right = undo ? index : Tr("diff.staging.workingTree");
        string label = Path.GetFileName(file.Path) + (undo ? Tr("diff.staging.staged") : Tr("diff.staging.changes"));
        await LoadComparison(file.Root, id, file.Path, label, () => StagingTexts(file, side), (before, after) =>
        {
            var fullPath = file.Root.Resolve(file.Path);
            var stage = new DiffView.StagingActions(undo, () => StageFiles([file], side), kind == ChangeKind.Modified
                ? (saved, content) => ApplyStageFragment(file, side, before, saved, content) : null);
            return new DiffView(file.Path, title, right, before, after, null, null,
                line => JumpFromDiff(file.Root, file.Path, after, line), stage,
                copyPath: () => Task.FromResult(fullPath),
                workingFile: undo || kind == ChangeKind.Deleted ? null : WorkingFile.Open(fullPath));
        });
    }

    async Task ApplyStageFragment(Entry file, Side side, string before, string after, string content)
    {
        if (Busy || committing || !staging) return;
        bool worktree = side == Side.Worktree;
        if (worktree && IsDirty(file.Key))
            throw new InvalidOperationException(Tr("diff.staging.saveThisEditorBeforeStaging"));
        await ChangeIndex(StageTitle(side), [file], (root, _) => Task.Run(() =>
        {
            if (StagingTexts(file, side) != (before, after))
                throw new IOException(Tr("diff.staging.theFileChangedReopenThe"));
            root.Repo.UpdateIndexText(file.Path, worktree ? before : after, content, worktree);
        }));
    }
}

internal sealed partial class DiffView
{
    internal sealed record StagingActions(bool Undo, Func<Task> File, Func<string, string, Task>? Fragment);
    readonly StagingActions? stage;
    Button? fragment;

    void StageControls(StackPanel tools)
    {
        if (stage == null) return;
        if (stage.Fragment != null)
        {
            fragment = Btn("", StageFragment);
            fragment.IsVisible = false;
            tools.Children.Add(fragment);
            foreach (var pane in new[] { old, next, unified })
                pane.Editor.TextArea.SelectionChanged += (_, _) => { if (!disposed) UpdateFragment(); };
        }
        tools.Children.Add(Btn(stage.Undo ? Tr("diff.staging.unstageFile") : Tr("diff.staging.stageFile"), stage.File));
    }

    void UpdateFragment()
    {
        if (fragment == null || stage == null) return;
        fragment.IsVisible = index >= 0 && spaces.SelectedIndex == 0;
        fragment.IsEnabled = !Dirty && !recalculating;
        bool range = Focused.Editor.SelectionLength > 0;
        fragment.Content = stage.Undo
            ? range ? Tr("diff.staging.unstageSelectedLines") : Tr("diff.staging.unstageBlock")
            : range ? Tr("diff.staging.stageSelectedLines") : Tr("diff.staging.stageBlock");
    }

    async Task StageFragment()
    {
        if (disposed || stage?.Fragment == null || Dirty || recalculating || index < 0 || spaces.SelectedIndex != 0) return;
        var editor = Focused.Editor;
        int start = editor.SelectionStart;
        bool range = editor.SelectionLength > 0;
        int first = range ? editor.Document.GetLineByOffset(start).LineNumber - 1 : -1;
        int last = range ? editor.Document.GetLineByOffset(start + editor.SelectionLength - 1).LineNumber - 1 : -1;
        bool useOld = Focused == old, unifiedMode = Unified;
        int selected = index;
        var snapshot = blocks;
        var mapping = model;
        bool undo = stage.Undo;
        var saved = current;
        string content = await Task.Run(() =>
        {
            // For staging we keep the chosen edits. For unstaging we keep their complement.
            var keep = new LineSelectionStore.Selection(original, saved);
            for (int i = 0; i < snapshot.Length; i++)
            {
                var c = snapshot[i].Change;
                void Collect(bool before, uint offset, uint count, HashSet<uint> excluded)
                {
                    for (uint j = 0; j < count; j++)
                    {
                        bool picked = selected == i;
                        if (range && unifiedMode)
                        {
                            long line = mapping.BlockRows[i] + (before ? 0 : c.BaseCount) + j;
                            picked = line >= first && line <= last;
                        }
                        else if (range)
                        {
                            // Pair the two sides of replacements in the split view.
                            var visibleCount = useOld ? c.BaseCount : c.Count;
                            long line = (useOld ? c.BaseStart : c.Start) + Math.Min(j, visibleCount == 0 ? 0u : visibleCount - 1);
                            picked = visibleCount > 0 && line >= first && line <= last;
                        }
                        if (picked == undo) excluded.Add(offset + j);
                    }
                }
                Collect(true, c.BaseStart, c.BaseCount, keep.ExcludedBaseLines);
                Collect(false, c.Start, c.Count, keep.ExcludedLines);
            }
            return keep.Content;
        });
        if (!disposed && !Dirty && blocks == snapshot && saved == current && content != (undo ? saved : original))
            await stage.Fragment(saved, content);
    }
}
