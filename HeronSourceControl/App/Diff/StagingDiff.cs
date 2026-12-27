namespace GitDeck.Desktop;

internal sealed partial class WorkspaceView
{
    int indexVersion;

    // git cat-file :path reads stage zero. A rename's old path belongs only to the side that renamed it.
    static (string Before, string After) StagingTexts(Entry file, Side side)
    {
        var (root, change) = file;
        string Index(string path) => root.Repo.FileAtRevision("", path)
            ?? throw new IOException(T("暂存区已变动，请刷新后重试。", "The index changed. Refresh and try again."));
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
        var index = T("暂存区", "Index");
        var id = undo ? "index" : "worktree";
        var kind = undo ? file.Change.Staged : file.Change.Unstaged;
        var title = undo ? "HEAD  " + ShortId(file.Root.State.Branch.Oid) : index;
        var right = undo ? index : T("工作区", "Working Tree");
        string label = Path.GetFileName(file.Path) + (undo ? T(" · 已暂存", " · Staged") : T(" · 更改", " · Changes"));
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
            throw new InvalidOperationException(T("请先保存要暂存的文件。", "Save this editor before staging."));
        await ChangeIndex(StageTitle(side), [file], (root, _) => Task.Run(() =>
        {
            if (StagingTexts(file, side) != (before, after))
                throw new IOException(T("文件已变化，请重新打开差异。", "The file changed. Reopen the diff."));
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
        tools.Children.Add(Btn(stage.Undo ? T("− 取消暂存文件", "− Unstage File") : T("+ 暂存文件", "+ Stage File"), stage.File));
    }

    void UpdateFragment()
    {
        if (fragment == null || stage == null) return;
        fragment.IsVisible = index >= 0 && spaces.SelectedIndex == 0;
        fragment.IsEnabled = !Dirty && !recalculating;
        bool range = Focused.Editor.SelectionLength > 0;
        fragment.Content = stage.Undo
            ? range ? T("− 取消暂存所选行", "− Unstage Selected Lines") : T("− 取消暂存当前块", "− Unstage Block")
            : range ? T("+ 暂存所选行", "+ Stage Selected Lines") : T("+ 暂存当前块", "+ Stage Block");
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
