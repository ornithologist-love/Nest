using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Media;
using static HeronUAssetDiff.P4ChangelistSource;

namespace HeronUAssetDiff;

public sealed partial class PendingHomeView
{
    private Task CreateChangelistAsync(PendingFileItem[] selection) => ChangeFilesAsync(selection, -1);

    private Task MoveSelectedFilesAsync(PendingFileItem[] selection, int? destination = null) =>
        selection.Length == 0 ? Task.CompletedTask : ChangeFilesAsync(selection, destination);

    private async Task ChangeFilesAsync(PendingFileItem[] selection, int? destination)
    {
        if (GetEditWorkspaceForCreate() is not { } workspace || currentSnapshot is not { } snapshot ||
            TopLevel.GetTopLevel(this) is not Window owner) return;
        Peek.Close(animate: false);
        int? completed = null;
        string[] moved = [];
        var message = await LocalFiles.RunAsync("正在核对待提交单…", async (ws, token) =>
        {
            if (ws != workspace) throw new IOException("工作区已切换，请重新选择文件。");
            var files = selection.Length == 0 ? [] : await IncludeMovedFilesAsync(ws,
                await PendingSelectionAsync(ws, selection, token), token);
            if (disposed || SelectedWorkspace != ws) return null;
            if (destination == null)
            {
                var sources = files.Select(f => f.Change).Distinct().ToArray();
                var targets = snapshot.Changelists.Where(c => (c.IsDefault || OwnsChange(ws, c)) &&
                    sources.Any(n => n != c.Number)).ToArray();
                if (targets.Length == 0) destination = -1;
                else destination = await PickChangelistAsync(owner, targets, files, token);
                if (destination == null || disposed || SelectedWorkspace != ws) return null;
            }
            string? description = null;
            if (destination == -1)
            {
                var choices = files.GroupBy(P4FileReview.Group, StringComparer.Ordinal).Select(group =>
                {
                    var names = group.OrderBy(f => f.Action == "move/add").ToArray();
                    var label = string.Join("  →  ", names.Select(f => Path.GetRelativePath(ws.Root, f.Path)));
                    var badge = names.Length == 2 ? "改名" : names[0].Pending.IsAdded ? "新增" :
                        names[0].Pending.IsRemoved ? "删除" : "";
                    return new NewChangelistDialog.FileChoice(names.Select(f => f.Depot).ToArray(), label, badge);
                }).ToArray();
                var dialog = new NewChangelistDialog(ws.Name, choices, "");
                await dialog.ShowDialog(owner);
                if (dialog.Outcome is not { } outcome || disposed || SelectedWorkspace != ws) return null;
                var selected = outcome.SelectedFiles.ToHashSet(StringComparer.Ordinal);
                files = files.Where(f => selected.Contains(f.Depot)).ToArray();
                description = outcome.Description;
            }
            else
            {
                if (!snapshot.Changelists.Any(c => c.Number == destination && (c.IsDefault || OwnsChange(ws, c))))
                    throw new IOException("目标待提交单不可用，请刷新。");
                files = files.Where(f => f.Change != destination).ToArray();
                if (files.Length == 0) return "选中的文件都在目标单中。";
                await CheckPendingTargetAsync(ws, destination.Value, token);
            }
            if (files.Length != 0) await CheckOpenedAsync(ws, files, token);
            var prefix = "";
            if (description != null)
            {
                var created = await P4ChangelistCommands.CreateAsync(ws, description, token);
                if (!created.Success) return created.Message;
                destination = created.ChangeNumber;
                prefix = created.Message;
                if (files.Length != 0)
                {
                    try { await CheckOpenedAsync(ws, files, token); }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        throw new IOException($"已新建 CL {created.ChangeNumber}，未移动文件。{error.GetBaseException().Message}");
                    }
                }
            }
            var number = destination.Value;
            var paths = files.Select(f => f.Depot).ToArray();
            if (paths.Length > 0)
            {
                var result = await P4ChangelistCommands.MoveFilesAsync(ws, number, paths, token);
                if (!result.Success) return prefix + result.Message;
                prefix += result.Message;
            }
            completed = number;
            moved = paths;
            return prefix;
        });
        if (disposed || workspace != SelectedWorkspace) return;
        if (completed is { } target)
        {
            if (localMode) LocalFiles.SetChangelists(currentSnapshot, target);
            else await RevealPendingResultAsync(workspace, target, moved, shelf: false);
        }
        if (!disposed && workspace == SelectedWorkspace && message != null) SummaryText.Text = message;
    }

    private async Task RevealPendingResultAsync(P4WorkspaceRecord ws, int number, string[] paths, bool shelf)
    {
        if (disposed || page != Page.Pending || currentSnapshot?.Workspace != ws || ws != SelectedWorkspace) return;
        var wanted = paths.ToHashSet(StringComparer.Ordinal);
        PendingTreeNode? Root() => roots.FirstOrDefault(n => n.ChangeNumber == number);
        var root = Root();
        if (root == null && onlySubmittedPaths == null && !string.IsNullOrWhiteSpace(FilterInput.Text))
        {
            FilterInput.Clear();
            RebuildTree(retain: false);
            root = Root();
        }
        if (root == null) return;
        if (wanted.Count == 0)
        {
            if (!shelf && root.MatchedFiles.Count == 0) SelectAndReveal(root);
            return;
        }
        root.IsExpanded = true;
        if (shelf && root.GetVisibleChildren().FirstOrDefault(n => n.IsShelf) is { Changelist.ShelfFiles: null } group)
        {
            await LoadShelfAsync(group);
            if (disposed || page != Page.Pending || SelectedWorkspace != ws || root != Root()) return;
        }

        // Follow only the changed folders. Avoid expanding unrelated paths or
        // selecting an entire CL when one of the results is on another page.
        var folders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in wanted)
            for (var i = path.IndexOf('/', 2); i >= 0; i = path.IndexOf('/', i + 1))
                folders.Add(path[..i]);
        void Expand(PendingTreeNode node)
        {
            node.IsExpanded = true;
            foreach (var child in node.GetVisibleChildren())
                if (child.IsDirectory && folders.Contains(child.FullPath)) Expand(child);
        }
        bool Matches(PendingTreeNode n) => n.ChangeNumber == number && n.InShelf == shelf &&
            n.File is { } file && wanted.Contains(file.DepotPath);
        void Show(PendingTreeNode target)
        {
            target.IsExpanded = true;
            if (!shelf) Expand(target);
            else if (target.GetVisibleChildren().FirstOrDefault(n => n.IsShelf) is { } shelfNode) Expand(shelfNode);
            RefreshVisibleRows();
        }

        Show(root);
        var count = visibleRows.Count(Matches);
        if (count < wanted.Count && onlySubmittedPaths == null &&
            (wanted.Count == 1 || !string.IsNullOrWhiteSpace(FilterInput.Text)))
        {
            FilterInput.Text = wanted.Count == 1 ? wanted.Single() : "";
            RebuildTree(retain: false);
            root = Root();
            if (root == null) return;
            Show(root);
            count = visibleRows.Count(Matches);
        }

        if (count == wanted.Count)
            P4ListMenu.RestoreSelection<PendingTreeNode>(PendingTree, Matches);
        else
        {
            PendingTree.SelectedItems?.Clear();
            PendingTree.ScrollIntoView(root);
        }
        P4ListMenu.FocusSelection(PendingTree);
    }

    private static async Task<int?> PickChangelistAsync(Window owner, PendingChangelistItem[] targets,
        P4LocalFile[] files, CancellationToken token)
    {
        var counts = files.GroupBy(f => f.Change).ToDictionary(g => g.Key, g => g.Count());
        var search = new TextBox { PlaceholderText = "按 CL 编号或说明查找", Name = "FindTarget" };
        var hint = P4FileReview.Note("");
        var list = new ListBox
        {
            Name = "MoveTargets",
            Focusable = true,
            ItemTemplate = new FuncDataTemplate<PendingChangelistItem>((row, _) =>
            {
                if (row == null) return null;
                var line = new StackPanel { Spacing = 1 };
                var label = row.IsDefault ? "default" : $"CL {row.Number}";
                line.Children.Add(new TextBlock { Text = label, FontWeight = FontWeight.SemiBold });
                line.Children.Add(new TextBlock
                {
                    Text = row.IsDefault ? "默认待提交单" : row.SingleLineDescription,
                    Opacity = 0.74, TextTrimming = TextTrimming.CharacterEllipsis,
                });
                return line;
            }),
        };
        var cancel = P4FileReview.Button("取消");
        var create = P4FileReview.Button("新建待提交单…");
        var ok = P4FileReview.Button("移动", true);
        var actions = P4FileReview.Line(create, cancel, ok);
        actions.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        var grid = new Grid
        {
            Margin = new Thickness(18), RowDefinitions = new("Auto,*,Auto,Auto"), RowSpacing = 10,
            Children = { search, list, hint, actions },
        };
        for (int i = 1; i < grid.Children.Count; i++) Grid.SetRow(grid.Children[i], i);
        var dialog = P4FileReview.Dialog("选择目标 CL", grid, 540, 444);
        void Filter()
        {
            var q = search.Text?.Trim() ?? "";
            var matches = targets.Where(t => t.DisplayNumber.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                t.Description.Contains(q, StringComparison.OrdinalIgnoreCase)).ToArray();
            list.ItemsSource = matches;
            list.SelectedIndex = matches.Length == 0 ? -1 : 0;
            Update();
        }
        void Update()
        {
            var selected = list.SelectedItem as PendingChangelistItem;
            ok.IsEnabled = selected != null;
            var same = selected == null ? 0 : counts.GetValueOrDefault(selected.Number);
            hint.Text = selected == null ? "没有匹配的目标单。" :
                $"移动 {files.Length - same} 个文件到 {selected.DisplayNumber}" +
                (same > 0 ? $"，另有 {same} 个已在此单。" : "。保留本地内容和已有搁置。");
        }
        void Accept()
        {
            if (list.SelectedItem is PendingChangelistItem choice) dialog.Close((int?)choice.Number);
        }
        ok.Click += (_, _) => Accept();
        create.Click += (_, _) => dialog.Close((int?)-1);
        list.DoubleTapped += (_, e) =>
        {
            if (e.Source is Control { DataContext: PendingChangelistItem }) Accept();
        };
        list.SelectionChanged += (_, _) => Update();
        search.TextChanged += (_, _) => Filter();
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && (search.IsKeyboardFocusWithin || list.IsKeyboardFocusWithin))
            {
                e.Handled = true;
                Accept();
            }
            else if (e.Key == Key.Down && search.IsKeyboardFocusWithin && list.SelectedIndex >= 0)
            {
                e.Handled = true;
                P4ListMenu.FocusSelection(list);
            }
        };
        dialog.Opened += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => search.Focus());
        Filter();
        return await P4FileReview.ShowAsync<int?>(owner, dialog, cancel, token);
    }
}
