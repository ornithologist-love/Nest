namespace GitDeck.Desktop;

internal sealed partial class WorkspaceView
{
    void FocusCommit()
    {
        Left("commit", true);
        message.Focus();
    }
    Task ActiveHistory() => activeDoc is { File: { } file } d ? FileHistory(d.Owner, file) : Task.CompletedTask;
    Task ActiveAnnotation() => activeDoc is { File: not null } d ? Annotate(d) : Task.CompletedTask;
    public IEnumerable<Control> EditMenu()
    {
        var code = ActiveCode;
        var editor = code?.Editor;
        bool editable = editor?.IsReadOnly == false;
        yield return Item(Tr("menu.edit.undo"), () => editor!.Undo(), editable && editor!.CanUndo, "Ctrl+Z");
        yield return Item(Tr("menu.edit.redo"), () => editor!.Redo(), editable && editor!.CanRedo, "Ctrl+Shift+Z");
        yield return new Separator();
        yield return Item(Tr("menu.edit.cut"), () => editor!.Cut(), editable, "Ctrl+X");
        yield return Item(Tr("menu.edit.copy"), () => editor!.Copy(), editor != null, "Ctrl+C");
        yield return Item(Tr("menu.edit.paste"), () => editor!.Paste(), editable, "Ctrl+V");
        yield return Item(Tr("menu.edit.selectAll"), () => editor!.SelectAll(), editor != null, "Ctrl+A");
        yield return new Separator();
        yield return Item(Tr("menu.edit.find"), () => code!.Find(false), code != null, "Ctrl+F");
        yield return Item(Tr("menu.edit.replace"), () => code!.Find(true), editable, "Ctrl+R");
        yield return Item(Tr("menu.edit.findNext"), () => editor!.SearchPanel?.FindNext(), code != null, "F3");
        yield return Item(Tr("menu.edit.findPrevious"), () => editor!.SearchPanel?.FindPrevious(), code != null, "Shift+F3");
    }
    public IEnumerable<Control> ViewMenu()
    {
        yield return Sub(Tr("menu.view.toolWindows"),
            Item(Tr("toolwindow.project"), () => Left("project"), true, "Alt+1"),
            Item(Tr("toolwindow.commit"), () => Left("commit"), true, "Alt+0"),
            Item(Tr("toolwindow.git"), ToggleLog, true, "Alt+9"),
            Item(Tr("toolwindow.aiReview"), () => ShowAI(!right.IsVisible)));
        yield return Toggle(Tr("menu.dockGitLogAtBottom"), logBelow, SetLogLocation);
        yield return Sub(Tr("menu.view.theme"),
            Item(Tr("theme.dark"), () => host.SetTheme("dark")),
            Item(Tr("theme.light"), () => host.SetTheme("light")),
            Item(Tr("menu.system"), () => host.SetTheme("system")));
        yield return new Separator();
        yield return Item(Tr("menu.view.editorFont"), host.PreferencesEditor);
        yield return Item(Tr("menu.view.fontIncrease"), () => EditorSettings.FontSize++, true, "Ctrl+OemPlus");
        yield return Item(Tr("menu.view.fontDecrease"), () => EditorSettings.FontSize--, true, "Ctrl+OemMinus");
        yield return Item(Tr("menu.view.fontReset"), EditorSettings.Reset, true, "Ctrl+0");
        yield return Sub(Tr("menu.view.lineSpacing"), EditorSettings.LineSpacingOptions.Select(s =>
            (Control)Toggle(s.ToString("0.0"), EditorSettings.LineSpacing == s, _ => EditorSettings.LineSpacing = s)).ToArray());
    }
    public IEnumerable<Control> GitMenu()
    {
        var r = Target;
        yield return Item(Tr("git.action.commit"), FocusCommit, true, "Ctrl+K");
        yield return Item(Tr("git.action.push"), PushCurrent, !Busy, "Ctrl+Shift+K");
        yield return Item(Tr("git.action.update"), UpdateCurrent, !Busy, "Ctrl+T");
        yield return Item(Tr("git.action.fetch"), FetchCurrent, !Busy);
        if (Roots.Count > 1)
            yield return Sub(Tr("log.filter.repo.all"), Item(Tr("git.action.fetch"), FetchAll, !Busy),
                Item(Tr("git.action.update"), UpdateAll, !Busy), Item(Tr("git.action.push"), PushAll, !Busy));
        yield return new Separator();
        yield return Item(Tr("git.action.branches"), BranchesPopup, true, "Ctrl+Shift+OemTilde");
        yield return Item(Tr("branches.action.new"), () => NewBranch(r), !Busy, "Ctrl+Alt+N");
        yield return Item(Tr("branches.action.checkoutRevision"), CheckoutRevision);
        yield return Item(Tr("tag.new.menu"), () => NewTag(r));
        yield return new Separator();
        yield return Item(Tr("patch.menu.create"), () => ExportPatch(r, []));
        yield return Item(Tr("patch.menu.apply"), () => ApplyPatch());
        yield return new Separator();
        yield return Item(Tr("workspace.menu.add"), () => AddRoot());
        yield return Item(Tr("workspace.menu.manage"), ManageRoots);
        yield return Item(Tr("remotes.menu"), () => Remotes(r));
        yield return Item(Tr("submodules.menu"), Submodules);
        yield return Item(Tr("worktree.menu.new"), NewWorktree);
        yield return Item(Tr("git.tab.worktrees"), () => Bottom("worktrees", true));
        yield return Item(Tr("console.menu"), () => Bottom("console", true));
        yield return new Separator();
        yield return Item(Tr("commit.action.rollback"), () => Rollback(Selected), true, "Ctrl+Alt+Z");
        yield return Item(Tr("stash.menu.stash"), () => Stash());
        yield return Item(Tr("stash.menu.unstash"), () => OpenStash(false));
        yield return Item(Tr("shelf.menu.shelve"), () => Shelve(Selected));
        yield return Item(Tr("shelf.menu.show"), () => OpenStash(true));
        yield return new Separator();
        yield return Item(Tr("ai.menu.reviewLocal"), ReviewLocal, completion == null && entries.Length != 0);
        yield return Item(Tr(activeDoc?.Code?.ShowBlame == true ? "git.action.closeAnnotations" : "git.action.annotate"),
            ActiveAnnotation, CanSave);
        yield return Item(Tr("git.action.showHistoryCurrent"), ActiveHistory, CanSave);
        if (r.State.Changes.Any(x => x.Conflict != null))
            yield return Item(Tr("git.action.resolveConflicts"), () => Conflicts(r));
        if (r.State.State != RepositoryState.Normal)
        {
            yield return Item(Tr("menu.continue") + " " + RepoStateLabel(r.State.State), () => Continue(r));
            yield return Item(Tr("menu.abort") + " " + RepoStateLabel(r.State.State), () => Abort(r));
        }
        yield return Item(Tr("git.action.refresh"), () => Refresh(), true, "Ctrl+Alt+R");
    }

    public Func<Task>? Shortcut(Key key, KeyModifiers mod)
    {
        const KeyModifiers ctrl = KeyModifiers.Control, shift = KeyModifiers.Shift, alt = KeyModifiers.Alt;
        var editor = ActiveCode;
        return (mod, key) switch
        {
            (ctrl, Key.Tab) => Sync(() => CycleDocument(1)),
            (ctrl | shift, Key.Tab) => Sync(() => CycleDocument(-1)),
            (alt, Key.D1) => Sync(() => Left("project")),
            (alt, Key.D0) => Sync(() => Left("commit")),
            (alt, Key.D9) => Sync(ToggleLog),
            (ctrl, Key.K) => Sync(FocusCommit),
            (ctrl | shift, Key.G) => Sync(() =>
            {
                Left("commit", true);
                changes.Focus();
            }),
            (ctrl | shift, Key.K) => PushCurrent,
            (ctrl, Key.T) => UpdateCurrent,
            (ctrl | alt, Key.N) => () => NewBranch(Target),
            (ctrl | alt, Key.Z) => () => Rollback(Selected),
            (ctrl | shift, Key.OemTilde) => BranchesPopup,
            (ctrl | alt, Key.R) or (KeyModifiers.None, Key.F5) => () => Refresh(),
            (ctrl, Key.S) => SaveActive,
            (ctrl, Key.W or Key.F4) => CloseActive,
            (ctrl, Key.F) when editor == null => Sync(() => { ShowLog(); query.Focus(); query.SelectAll(); }),
            (ctrl, Key.F or Key.R or Key.H) when editor != null => Sync(() => editor.Find(key != Key.F)),
            (ctrl | shift, Key.Z) when editor != null && editor.IsKeyboardFocusWithin => Sync(() => editor.Editor.Redo()),
            (KeyModifiers.None, Key.F3) when editor != null => Sync(() => editor.Editor.SearchPanel?.FindNext()),
            (shift, Key.F3) when editor != null => Sync(() => editor.Editor.SearchPanel?.FindPrevious()),
            (ctrl, Key.OemPlus or Key.Add) => Sync(() => EditorSettings.FontSize++),
            (ctrl, Key.OemMinus or Key.Subtract) => Sync(() => EditorSettings.FontSize--),
            (ctrl, Key.D0) => Sync(EditorSettings.Reset),
            (shift or KeyModifiers.None, Key.F7) when activeDoc?.Diff != null => Sync(() => activeDoc.Diff.Move(mod == shift ? -1 : 1)),
            (KeyModifiers.None, Key.F4) when activeDoc?.Diff != null && !changes.IsKeyboardFocusWithin => activeDoc.Diff.Jump,
            (ctrl, Key.D) when changes.IsKeyboardFocusWithin => FirstDiff,
            (ctrl, Key.L) => JumpDialog,
            _ => null,
        };
    }
}
