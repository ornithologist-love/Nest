using Heron.ClientControls.Files;

namespace GitDeck.Desktop;

internal sealed partial class WorkspaceView
{
    WorkspaceFileTree? tree;

    Control ProjectPanel()
    {
        var target = Target;
        var view = new WorkspaceFileTree
        {
            ListChildren = (parent, token) => Task.Run<IReadOnlyList<WorkspaceFileEntry>>(() =>
                new DirectoryInfo(parent.FullPath).EnumerateFileSystemInfos()
                    .Where(entry => !entry.Name.Equals(".git", StringComparison.OrdinalIgnoreCase))
                    .Select(entry =>
                    {
                        token.ThrowIfCancellationRequested();
                        return new WorkspaceFileEntry(entry.FullName, entry.Name, entry is DirectoryInfo);
                    }).ToArray(), token),
            OpenFile = file => OpenFile(target, Relative(file)),
            ForegroundFor = row =>
            {
                var path = Relative(row.Entry);
                var status = target.State.Changes.FirstOrDefault(file => row.Entry.IsDirectory
                    ? file.Path.StartsWith(path + "/", StringComparison.Ordinal) : file.Path == path);
                return status == null ? Ink : FileColor(status.BrushKey());
            },
        };
        view.MenuItems = Menu;
        tree = view;
        view.SetRoots([new(target.Folder, target.Name, true)]);
        return Rows("Auto,*", Bar(Columns("*,Auto", Label(Tr("toolwindow.project"), Ink, 13, true),
            Line(1, Tool(IconId.Refresh, Tr("git.action.refresh"), RefreshTree),
                Tool(IconId.CollapseAll, Tr("tree.collapseAll"), view.CollapseAllAsync),
                Tool(IconId.Close, T("隐藏", "Hide"), () => Left(null))))), view);

        string Relative(WorkspaceFileEntry entry) => entry.FullPath == target.Folder ? "" : Path.GetRelativePath(target.Folder, entry.FullPath).Replace('\\', '/');
        IEnumerable<Control> Menu(WorkspaceFileRow row) =>
        [
            Item(T("打开", "Open"), () => view.ToggleAsync(row)),
            Item(Tr("git.action.showHistory"), () => FileHistory(target, Relative(row.Entry)), !row.Entry.IsDirectory),
            Item(T("在文件夹中显示", "Reveal in folder"), () => MainWindow.Reveal(row.Entry.FullPath)),
            Item(T("复制路径", "Copy path"), () => CopyText(this, row.Entry.FullPath)),
        ];
    }

    void RefreshTree() { if (tree != null) _ = tree.RefreshAsync(); }
}
