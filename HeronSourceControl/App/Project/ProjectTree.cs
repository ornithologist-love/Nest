namespace GitDeck.Desktop;

internal sealed partial class WorkspaceView
{
    sealed record TreePath(Root Owner, string Relative, bool Directory, int Level)
    {
        public string Full => Owner.Resolve(Relative);
        public string Name => Relative == "" ? Owner.Name : Path.GetFileName(Relative);
    }

    readonly HashSet<string> expanded = new(Paths);
    readonly HashSet<string> visitedTrees = new(Paths);
    int treeGeneration;
    ListBox? tree;
    Control ProjectPanel()
    {
        if (visitedTrees.Add(Target.Folder)) expanded.Add(Target.Folder);
        var list = tree = List<TreePath>(p =>
        {
            var status = p.Owner.State.Changes.FirstOrDefault(f => p.Directory
                ? f.Path.StartsWith(p.Relative + "/", StringComparison.Ordinal) : f.Path == p.Relative);
            var tone = status == null ? Ink : FileColor(status.BrushKey());
            var closed = p.Directory && !expanded.Contains(p.Full);
            var row = Columns("16,21,*", p.Directory ? FileIcon.Chevron(closed) : new Border(),
                p.Directory ? FileIcon.Folder(closed) : FileIcon.For(p.Name),
                Label(p.Name, tone, 12.5, p.Level == 0));
            row.Height = 25;
            row.Margin = new(13 * p.Level + 2, 0, 0, 0);
            return Tip(row, p.Full);
        });
        void Expand(TreePath folder)
        {
            if (!expanded.Remove(folder.Full)) expanded.Add(folder.Full);
            RefreshTree();
        }
        FileTree.Connect<TreePath>(list, row => row.Level, row => row.Directory, row => !expanded.Contains(row.Full),
            row => row.Directory ? Sync(() => Expand(row))() : OpenFile(row.Owner, row.Relative));
        MenuFor(list, () => list.SelectedItem is TreePath f ?
        [
            Item(T("打开", "Open"), () => f.Directory ? Sync(() => Expand(f))() : OpenFile(f.Owner, f.Relative)),
            Item(Tr("git.action.showHistory"), () => FileHistory(f.Owner, f.Relative), !f.Directory),
            Item(T("在文件夹中显示", "Reveal in folder"), () => MainWindow.Reveal(f.Full)),
            Item(T("复制路径", "Copy path"), () => CopyText(this, f.Full)),
        ] : []);
        RefreshTree();
        return Rows("Auto,*", Bar(Columns("*,Auto", Label(Tr("toolwindow.project"), Ink, 13, true),
            Line(1, Tool(IconId.Refresh, Tr("git.action.refresh"), RefreshTree), Tool(IconId.CollapseAll, Tr("tree.collapseAll"), () =>
            { expanded.Clear(); RefreshTree(); }), Tool(IconId.Close, T("隐藏", "Hide"), () => Left(null))))), list);
    }
    void RefreshTree()
    {
        if (tree == null) return;
        var list = tree;
        int id = ++treeGeneration;
        Root[] roots = [Target];
        var folders = expanded.ToHashSet(Paths);
        _ = Guard(async () =>
        {
            var rows = await Task.Run(() =>
            {
                var nodes = new List<TreePath>();
                void Add(TreePath item)
                {
                    nodes.Add(item);
                    if (!item.Directory || !folders.Contains(item.Full)) return;
                    try
                    {
                        foreach (var file in new DirectoryInfo(item.Full).EnumerateFileSystemInfos()
                            .Where(f => !f.Name.Equals(".git", StringComparison.OrdinalIgnoreCase))
                            .OrderByDescending(f => f is DirectoryInfo).ThenBy(f => f.Name, Paths))
                        {
                            var relative = item.Relative == "" ? file.Name : item.Relative + "/" + file.Name;
                            Add(new(item.Owner, relative, file is DirectoryInfo, item.Level + 1));
                        }
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }
                foreach (var r in roots) Add(new(r, "", true, 0));
                return nodes;
            });
            if (disposed || treeGeneration != id) return;
            var selected = list.SelectedItem;
            list.ItemsSource = rows;
            if (selected != null) list.SelectedItem = selected;
        }, host);
    }
}
