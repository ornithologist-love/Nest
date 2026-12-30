using HeronUAssetDiff;

namespace GitDeck.Desktop;

internal sealed partial class ChangeReview
{
    readonly TextBox filter = Input(Tr("commit.filterFilesOrPaths"));
    readonly FileTreeFilter<(ChangeLayer Section, string Path)> fileQuery = new();
    readonly List<TreeRow> visibleFiles = [];
    readonly TextBlock position = Label("", Dim, 12);
    readonly Button previous, next;
    readonly Button treeButton, listButton, revertButton;
    bool treeMode = Settings.GetBool("review.tree", true);
    bool Filtering => fileQuery.Active;
    HashSet<(ChangeLayer Section, string Path)> Folds => fileQuery.Folds;

    Control FileFilter()
    {
        Tip(filter, Tr("review.nav.filterByFileNameOr") + "   Ctrl+Shift+G");
        filter.SizeChanged += (_, e) => filter.PlaceholderText = e.NewSize.Width < 135
            ? Tr("review.nav.filter") : Tr("commit.filterFilesOrPaths");
        var clear = Tool(IconId.Close, Tr("review.nav.clearFilter") + "   Esc", () =>
        {
            ClearFilter();
            filter.Focus();
        }, 13);
        clear.IsVisible = false;
        filter.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBox.TextProperty) return;
            clear.IsVisible = !string.IsNullOrEmpty(filter.Text);
            ApplyFilter();
        };
        return Bar(Columns("*,Auto,Auto", filter, clear, Line(0, treeButton, listButton, revertButton)));
    }

    void SetFileLayout(bool folders, bool remember = false)
    {
        if (treeMode == folders) return;
        treeMode = folders;
        ShowFileLayout();
        if (remember) Settings.Set("review.tree", folders);
        var selection = tree.SelectedItems!.OfType<TreeRow>().Where(row => row.File != null)
            .Select(row => row.Key).ToHashSet();
        if (folders)
            Folds.RemoveWhere(fold => fold.Path.Length > 0 && selection.Any(key => key.Section == fold.Section &&
                key.Path.StartsWith(fold.Path + "/", StringComparison.Ordinal)));
        RenderTree();
        if (selection.Count == 1)
            tree.SelectedItem = visibleFiles.FirstOrDefault(r => selection.Contains(r.Key));
        else if (selection.Count > 1 && tree.SelectedItems is { } items)
        {
            items.Clear();
            foreach (var row in visibleFiles.Where(r => selection.Contains(r.Key))) items.Add(row);
        }
        if (tree.SelectedItem is { } selected) tree.ScrollIntoView(selected);
    }

    void ShowFileLayout()
    {
        treeButton.Content = Icons.Create(IconId.Tree, 15, treeMode ? Jade : Dim);
        listButton.Content = Icons.Create(IconId.List, 15, treeMode ? Dim : Jade);
        treeButton.Background = treeMode ? SectionFill : Brushes.Transparent;
        listButton.Background = treeMode ? Brushes.Transparent : SectionFill;
    }

    // Folder members come from the filtered tree. Never expand a selection with a depot wildcard.
    ReviewFile[] OpenedSelection(TreeRow? target = null)
    {
        var rows = tree.SelectedItems!;
        IEnumerable<TreeRow> selected = target != null && !rows.Contains(target) ? [target] : rows.OfType<TreeRow>();
        return selected.Where(r => r.Section.ID == ChangeLayer.Opened && r.Node != null)
            .SelectMany(r => r.File is { } file ? [file] : r.Node!.Members)
            .DistinctBy(f => f.ID).ToArray();
    }

    ReviewFile[] SubmitSelection()
    {
        if (tree.SelectedItems!.OfType<TreeRow>().Any(r => r.Section.ID != ChangeLayer.Opened || r.Node != null))
            return OpenedSelection();
        var files = scope.Section(ChangeLayer.Opened)?.Files;
        return files == null ? [] : fileQuery.Apply(files, f => f.SearchPath);
    }

    static string RevertTitle(int count) => Tr("review.nav.revertFileS", count);

    Control WithFileMenu(TreeRow row, Control content)
    {
        if (source.P4Workspace is not { } workspace) return content;
        var hit = new Border { Child = content, Background = Brushes.Transparent };
        MenuFor(hit, () =>
        {
            var files = OpenedSelection(row);
            var ready = !openingSubmit && files.Length > 0;
            var menu = new List<Control>();
            var multiple = tree.SelectedItems is { Count: > 1 } selection && selection.Contains(row);
            if (!multiple && row.File is { } file)
            {
                menu.Add(Item(Tr("review.nav.viewDiff"), () => OpenFile(file, false), true, "Ctrl+D"));
                if (navigate != null)
                {
                    if (row.Section.ID == ChangeLayer.Opened)
                        menu.Add(Item(Tr("review.nav.diffAgainst"),
                            () => navigate(workspace, Key.T, file.ID.Path, HistoryStart.Compare), true, "Ctrl+Shift+D"));
                    menu.Add(Item(Tr("review.nav.fileHistory"), () => navigate(workspace, Key.T, file.ID.Path), true, "Ctrl+T"));
                    menu.Add(Item(Tr("review.nav.timeLapseView"),
                        () => navigate(workspace, Key.T, file.ID.Path, HistoryStart.Timeline), true, "Ctrl+Shift+T"));
                }
            }
            if (row.Section.ID == ChangeLayer.Opened && scope.Revert != null)
            {
                if (menu.Count > 0) menu.Add(new Separator());
                menu.Add(Item(Tr("review.reviewAndSubmit"), () => OpenSubmit(files), ready && scope.OpenSubmit != null, "Ctrl+S"));
                menu.Add(Item(Tr("review.nav.revertUnchangedFiles"), () => RevertSelected(files, true), ready));
                menu.Add(Item(RevertTitle(files.Length), () => RevertSelected(files), ready, "Ctrl+R"));
            }
            if (navigate != null)
            {
                if (menu.Count > 0) menu.Add(new Separator());
                var depot = multiple ? null : row.File?.ID.Path;
                var opened = row.Section.ID == ChangeLayer.Opened ? depot : null;
                menu.Add(Item(depot == null ? Tr("review.nav.localFiles") : Tr("review.nav.showInLocalFiles"),
                    () => navigate(workspace, Key.D0, depot), true, "Ctrl+D0"));
                menu.Add(Item(opened == null ? Tr("review.nav.pending") : Tr("review.nav.showInPendingChangelist"),
                    () => navigate(workspace, Key.D1, opened), true, "Ctrl+D1"));
                menu.Add(Item(Tr("review.nav.submitted"), () => navigate(workspace, Key.D2), true, "Ctrl+D2"));
            }
            var selected = multiple ? tree.SelectedItems!.OfType<TreeRow>().ToArray() : [row];
            if (selected.All(s => s.File != null))
            {
                menu.Add(new Separator());
                menu.Add(Item(Tr("review.nav.copyFileName"), () => CopyP4Paths(selected, false), true, "Ctrl+C"));
                menu.Add(Item(Tr("review.nav.copyDepotPath"), () => CopyP4Paths(selected, true), true, "Ctrl+Shift+C"));
            }
            return menu;
        });
        return hit;
    }

    Task CopyP4Paths(TreeRow[] selected, bool depot) => CopyText(this, string.Join(Environment.NewLine,
        selected.Select(r => depot ? r.File!.ID.Path : Path.GetFileName(r.File!.TreePath))));

    bool HandleP4Navigation(Key key, KeyModifiers modifiers)
    {
        if (!tree.IsKeyboardFocusWithin || source.P4Workspace is not { } workspace || openingSubmit) return false;
        if ((modifiers, key) is (KeyModifiers.Shift, Key.F10) or (KeyModifiers.None, Key.Apps))
        {
            if (tree.SelectedIndex < 0 || tree.ContainerFromIndex(tree.SelectedIndex) is not { } row) return false;
            var hit = row.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => c.ContextMenu != null);
            hit?.RaiseEvent(new ContextRequestedEventArgs());
            return hit != null;
        }
        if (navigate != null && modifiers == KeyModifiers.Control && key is Key.D0 or Key.D1 or Key.D2)
        {
            var row = tree.SelectedItems is { Count: 1 } && tree.SelectedItem is TreeRow one ? one : null;
            var depot = key == Key.D0 || key == Key.D1 && row?.Section.ID == ChangeLayer.Opened ? row?.File?.ID.Path : null;
            _ = Guard(() => navigate(workspace, key, depot), host);
            return true;
        }
        if (key == Key.F && modifiers == KeyModifiers.Control)
        {
            filter.Focus();
            filter.SelectAll();
            return true;
        }
        if (modifiers is not (KeyModifiers.Control or (KeyModifiers.Control | KeyModifiers.Shift))) return false;
        var rows = tree.SelectedItems!.OfType<TreeRow>().ToArray();
        if (key == Key.C && rows.Length > 0 && rows.All(r => r.File != null))
        {
            _ = Guard(() => CopyP4Paths(rows, modifiers.HasFlag(KeyModifiers.Shift)), host);
            return true;
        }
        if (rows is not [{ File: { } file }]) return false;
        if (key == Key.D && modifiers == KeyModifiers.Control) _ = OpenFile(file, false);
        else if (navigate != null && key == Key.D && rows[0].Section.ID == ChangeLayer.Opened)
            _ = Guard(() => navigate(workspace, Key.T, file.ID.Path, HistoryStart.Compare), host);
        else if (navigate != null && key == Key.T) _ = Guard(() => navigate(workspace, key, file.ID.Path,
            modifiers.HasFlag(KeyModifiers.Shift) ? HistoryStart.Timeline : HistoryStart.List), host);
        else return false;
        return true;
    }

    void UpdateRevert()
    {
        revertButton.IsVisible = scope.Revert != null;
        if (!revertButton.IsVisible) return;
        var count = OpenedSelection().Length;
        revertButton.IsEnabled = !openingSubmit && count > 0;
        Tip(revertButton, count > 0 ? RevertTitle(count) : Tr("review.nav.selectFilesOrFoldersTo"));
    }

    Task RevertSelected(ReviewFile[] files, bool unchangedOnly = false) => files.Length > 0 && scope.Revert is { } revert
        ? revert(files, unchangedOnly) : Task.CompletedTask;

    void ClearFilter()
    {
        filter.Clear();
    }

    void ApplyFilter()
    {
        if (!fileQuery.Update(filter.Text)) return;
        RenderTree(resetScroll: true);
        if (!Filtering && tree.SelectedItem is TreeRow row) tree.ScrollIntoView(row);
    }

    void Reveal(ReviewFile file)
    {
        if (!fileQuery.Matches(file.SearchPath)) ClearFilter();
        var layer = file.ID.Version;
        if (layer == ChangeLayer.Shelf) shelfExpanded = true;
        if (Folds.RemoveWhere(folder => folder.Section == layer && (folder.Path == "" ||
                file.TreePath.StartsWith(folder.Path + "/", StringComparison.Ordinal))) > 0 ||
            !visibleFiles.Any(r => r.File?.ID == file.ID))
            RenderTree();
        var selected = visibleFiles.FirstOrDefault(row => row.File?.ID == file.ID);
        if (selected == null) return;
        tree.SelectedItem = selected;
        tree.ScrollIntoView(selected);
    }

    int FileIndex => active == null ? -1 : visibleFiles.FindIndex(row => row.File?.ID == active.File.ID);

    void UpdatePosition()
    {
        int i = FileIndex, total = visibleFiles.Count;
        position.Text = i >= 0 ? $"{i + 1} / {total}" : total == 0 ? "" : Tr("review.nav.items", total);
        previous.IsEnabled = i > 0 || i == -1 && total > 0;
        next.IsEnabled = i < total - 1;
    }

    Task MoveFile(int delta)
    {
        var index = FileIndex;
        int target = index < 0 ? (delta < 0 ? visibleFiles.Count - 1 : 0) : index + delta;
        return target >= 0 && target < visibleFiles.Count && visibleFiles[target].File is { } file
            ? OpenFile(file, false) : Task.CompletedTask;
    }

    bool HandleNavigation(Key key, KeyModifiers modifiers)
    {
        if (modifiers == (KeyModifiers.Control | KeyModifiers.Shift) && key == Key.G)
        {
            filter.Focus();
            filter.SelectAll();
        }
        else if (modifiers == KeyModifiers.Alt && key is Key.Up or Key.Down)
            _ = MoveFile(key == Key.Up ? -1 : 1);
        else if (filter.IsKeyboardFocusWithin && modifiers == KeyModifiers.None)
        {
            if (key == Key.Escape) ClearFilter();
            else if (key == Key.Enter)
            {
                if (visibleFiles.FirstOrDefault()?.File is { } file)
                {
                    _ = OpenFile(file, false);
                    tree.Focus();
                    tree.ContainerFromIndex(tree.SelectedIndex)?.Focus();
                }
            }
            else return false;
        }
        else return false;
        return true;
    }
}
