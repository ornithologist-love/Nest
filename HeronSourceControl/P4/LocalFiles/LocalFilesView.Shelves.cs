using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using static HeronUAssetDiff.P4ChangelistSource;
using static HeronUAssetDiff.P4FileReview;

namespace HeronUAssetDiff;

public sealed partial class LocalFilesView
{
    private Button? sharedShelfButton;

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        if (sharedShelfButton != null) return;
        sharedShelfButton = Button("按单号取回搁置…");
        sharedShelfButton.Click += (_, _) => _ = TakeSharedShelfAsync();
        Commands.Children.Add(sharedShelfButton);
    }

    internal Task<string?> TakeSharedShelfAsync(int? preferredTarget = null, Action<int, string[]>? completed = null) =>
        RunAsync("正在查询搁置…", async (ws, token) =>
        {
            if (string.IsNullOrWhiteSpace(ws.Stream)) throw new IOException("请先选择与来源相同的流工作区。");
            var input = new TextBox { Name = "SharedShelfNumber", PlaceholderText = "粘贴搁置单号，例如 12345 或 CL 12345" };
            var cancel = Button("取消");
            var query = Button("查询并预览", true);
            query.IsEnabled = false;
            var panel = new StackPanel { Margin = new(18), Spacing = 10, Children =
                { Note("输入同事发来的单号，先看文件和差异。取回后保留对方的搁置。"), input, Line(cancel, query) } };
            var dialog = Dialog("按单号取回搁置", panel, 540, 240);
            dialog.Opened += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (dialog.IsVisible) input.Focus();
            });
            int Number()
            {
                var text = input.Text?.Trim() ?? "";
                if (text.StartsWith("CL", StringComparison.OrdinalIgnoreCase)) text = text[2..].TrimStart();
                if (text.StartsWith('#')) text = text[1..];
                return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
            }
            void Confirm() { if (Number() is > 0 and var n) dialog.Close(n); }
            input.TextChanged += (_, _) => query.IsEnabled = Number() > 0;
            input.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Confirm(); } };
            query.Click += (_, _) => Confirm();
            var number = await ShowAsync<int>(Owner, dialog, cancel, token);
            if (number <= 0) return null;

            using var source = new P4ChangelistSource();
            var shelf = await source.ReadSharedShelfAsync(ws, number, token);
            var plan = await source.PreviewSharedUnshelveAsync(ws, shelf, token);
            var choices = Target.Items.OfType<LocalChangeChoice>().Where(c => c.Number != number);
            var preferred = preferredTarget ?? (TargetNumber == number ? 0 : TargetNumber);
            if (preferred == number) throw new IOException("取回同事的搁置时，请另选一份目标待提交单。");
            return await TakeShelfFilesAsync(ws, source, plan, new TargetPicker(choices, preferred), completed, token, shelf);
        });

    internal Task<string?> ShelveAsync(P4ChangelistSource source, P4PendingService service, PendingFileItem[] pending,
        Action<int, string[]>? completed = null) =>
        RunAsync("正在核对搁置范围…", async (ws, token) =>
        {
            var opened = await PendingSelectionAsync(ws, pending, token);
            var files = await IncludeMovedFilesAsync(ws, opened, token);
            if (files.Length == 0 || files.Any(f => f.Change != files[0].Change))
                throw new IOException("请先选择同一待提交单内的文件。");
            var number = files[0].Change;
            var description = new TextBox { PlaceholderText = "填写新 CL 的说明", IsVisible = number == 0 };
            var revert = new CheckBox { Content = "搁置成功后还原所选文件并释放签出" };
            var existing = number == 0 ? new Dictionary<string, PendingFileItem>(StringComparer.Ordinal) :
                (await source.ReadShelfFilesAsync(number, ws.Root, ws.ToConnection(), token))
                    .ToDictionary(f => f.DepotPath, StringComparer.Ordinal);
            bool Replaces(P4LocalFile file) => existing.ContainsKey(file.Depot);
            var confirm = new CheckBox { Content = "允许覆盖勾选文件的旧搁置内容", IsVisible = files.Any(Replaces) };
            var options = new StackPanel { Spacing = 6, Children = { description, confirm, revert } };
            var hint = (number == 0 ? "从 default 把勾选项移到新 CL，再搁置。" : "只搁置勾选项。") +
                (confirm.IsVisible ? "「更新」行可对比旧搁置和本地稿，覆盖后旧稿无法从搁置中取回。" : "默认保留本地修改和签出。");
            static bool Unavailable(P4LocalFile file) => file.Unresolved || !file.Exists && !file.Pending.IsRemoved;
            bool CanStore(P4LocalFile file) => !Unavailable(file) &&
                (!existing.TryGetValue(file.Depot, out var stored) || !file.Move && CanChangeShelfFile(stored));
            var blockedGroups = files.Where(f => !CanStore(f)).Select(Group).ToHashSet(StringComparer.Ordinal);
            bool Eligible(P4LocalFile file) => !blockedGroups.Contains(Group(file));
            if (blockedGroups.Count > 0)
                hint += " 已排除文件缺失、待解决或需要在 P4V 核对的操作。";
            Button? apply = null;
            P4LocalFile[] selected = [];
            void UpdateAction()
            {
                if (apply == null) return;
                var replacing = selected.Count(Replaces);
                confirm.IsEnabled = replacing != 0;
                apply.IsEnabled = selected.Length > 0 && selected.All(Eligible) &&
                    (number > 0 || !string.IsNullOrWhiteSpace(description.Text)) && (replacing == 0 || confirm.IsChecked == true);
                apply.Content = replacing == 0 ? "搁置文件" : $"搁置并覆盖 {replacing} 个文件";
            }
            description.TextChanged += (_, _) => UpdateAction();
            confirm.IsCheckedChanged += (_, _) => UpdateAction();
            var review = await ChooseAsync(Owner, "搁置文件", number == 0 ? "新建 CL 并搁置" : $"搁置到 CL {number}",
                hint, files, f => (!Eligible(f) ? "暂不能搁置   " : Replaces(f) ? "更新   " : "") + DescribeOpen(ws, f), token, options,
                initial: Eligible, group: Group, applyLabel: "搁置文件", blocked: Replaces, uncheck: ("排除已有搁置", "将覆盖"),
                reviewTools: new(
                    files.Any(f => f.Action == "edit") ? (picked, ct) => UnchangedEditsAsync(ws, picked, ct) : null, null,
                    (owner, rows, index, ct) => PreviewAsync(owner, "搁置前查看差异", rows.Length, index, (view, i) =>
                    {
                        var file = rows[i].FirstOrDefault(f => f.Action != "move/delete") ?? rows[i][0];
                        if (existing.TryGetValue(file.Depot, out var stored)) view.ShowShelf(source, ws, stored, file.Pending);
                        else view.ShowPending(source, ws, file.Pending, showPath: true);
                    }, ct)),
                selectedItemsChanged: (picked, button) =>
                {
                    // Overwriting a shelf or releasing a checkout applies only to the reviewed set.
                    if (!selected.SequenceEqual(picked)) confirm.IsChecked = revert.IsChecked = false;
                    (apply, selected) = (button, picked);
                    UpdateAction();
                });
            if (review == null) return null;
            EnsureSaved(review.Files.Select(f => f.Path));
            var release = revert.IsChecked == true;
            var prior = review.Files.Where(Replaces).Select(f => existing[f.Depot]).ToArray();
            if (prior.Length > 0 && confirm.IsChecked != true) throw new IOException("请先确认是否覆盖勾选的旧搁置。");
            var result = await source.ShelveFilesAsync(ws, service, review.Files, description.Text, release, token, prior);
            completed?.Invoke(result, review.Files.Select(f => f.Depot).ToArray());
            return $"已将 {review.Files.Length} 个文件搁置到 CL {result}。" +
                (release ? "已还原所选文件。" : "保留本地修改和签出。");
        });

    internal Task<string?> ReviewShelfAsync(P4ChangelistSource source, PendingSnapshot snapshot, PendingChangelistItem shelf,
        IReadOnlyList<PendingTreeNode> nodes, string? filter, bool remove, int? preferredTarget = null,
        Action<int, string[]>? completed = null) =>
        RunAsync(remove ? "正在核对要移除的搁置文件…" : "正在预览取回范围…", async (ws, token) =>
        {
            if (snapshot.Workspace != ws) throw new IOException("工作区已切换，请重新选择搁置。");
            if (shelf.ShelfFiles == null)
                shelf = shelf with { ShelfFiles = await source.ReadShelfFilesAsync(shelf.Number, ws.Root, ws.ToConnection(), token) };
            var visible = PendingPathTreeBuilder.VisibleShelfFiles(shelf, filter);
            var paths = nodes.Where(n => n.File != null).Select(n => n.File!.DepotPath).ToHashSet(StringComparer.Ordinal);
            var folders = nodes.Where(n => n.Kind == PendingNodeKind.Folder).Select(n => "//" + n.FullPath.Trim('/') + "/").ToArray();
            var all = nodes.Any(n => n.IsChangelist || n.Kind == PendingNodeKind.Shelf);
            var files = visible.Where(f => all || paths.Contains(f.DepotPath) ||
                folders.Any(folder => f.DepotPath.StartsWith(folder, StringComparison.Ordinal))).ToArray();
            if (files.Length == 0) throw new IOException("没有符合当前筛选的搁置文件。");
            if (remove)
            {
                var removal = await ChooseAsync(Owner, "移除搁置文件", $"从 CL {shelf.Number} 的搁置中移除",
                    "所选搁置内容将被删除，无法从搁置中找回。本地文件、签出和未勾选的搁置仍保留。",
                    files, f => (CanChangeShelfFile(f) ? "" : "请在 P4V 核对 · ") + DescribeShelf(f), token,
                    initial: CanChangeShelfFile, blocked: f => !CanChangeShelfFile(f), applyLabel: "确认移除搁置",
                    uncheck: ("排除无法移除项", "无法移除"),
                    selectionChanged: (count, issues, apply, _) => apply.IsEnabled = count > 0 && issues == 0,
                    reviewTools: new(null, null, (owner, rows, index, ct) =>
                        PreviewAsync(owner, "移除前查看差异", rows.Length, index,
                            (view, i) => view.ShowShelf(source, ws, rows[i][0]), ct)));
                if (removal == null) return null;
                await source.DeleteShelfFilesAsync(ws, removal.Files, token);
                return $"已从 CL {shelf.Number} 移除 {removal.Files.Length} 个搁置文件。本地内容和签出保持不变。";
            }
            var changes = snapshot.Changelists.Where(c => c.IsDefault || OwnsChange(ws, c))
                .Select(c => new LocalChangeChoice(c.Number, c.IsDefault ? "default" : $"CL {c.Number}  {c.SingleLineDescription}"));
            var target = new TargetPicker(changes, preferredTarget ?? shelf.Number);
            var plan = await source.PreviewUnshelveAsync(ws, files, shelf.Number, token);
            return await TakeShelfFilesAsync(ws, source, plan, target, completed, token);
        });

    private static string DescribeShelf(PendingFileItem file)
    {
        var action = file.Action switch { "add" => "新增", "edit" => "编辑", "delete" => "删除", _ => file.Action };
        return $"{action}   {DisplayPath(file.DepotPath)}  {file.RevisionText}";
    }

    private async Task<string?> TakeShelfFilesAsync(P4WorkspaceRecord ws, P4ChangelistSource source,
        P4ShelfTarget[] plan, TargetPicker target, Action<int, string[]>? completed, CancellationToken token,
        P4SharedShelf? shared = null)
    {
        var removeAfter = new CheckBox { Content = "确认取回成功且没有待解决项后，删除勾选文件的搁置副本" };
        ToolTip.SetTip(removeAfter, "删除后不能再从这个搁置取回所选文件。不影响未勾选的搁置文件。");
        if (shared == null)
        {
            target.Children.Add(removeAfter);
            target.DestinationChanged += () => removeAfter.IsChecked = false;
        }
        var title = shared == null ? "取回搁置" : "取回同事的搁置";
        var summary = shared == null ? $"从 CL {plan[0].File.ChangeNumber} 取回 · {plan.Length} 个文件" :
            $"从 {shared.User} 的 CL {shared.Number} 取回 · {plan.Length} 个文件";
        var note = (shared == null ? "取回后在目标单中签出，默认保留搁置。" : "只取回勾选项，同事的搁置始终保留。") +
            "已签出、含本地修改或无法映射的文件将跳过。" +
            (shared == null ? "" : "若来源变化或无法核对内容，请先检查目标单，暂勿提交。");
        if (plan.Any(f => f.RestoreAdd)) note += " 标有「恢复新增登记」的文件与搁置完全一致，只恢复登记，不会改写原文件。";
        P4ShelfTarget[] selected = [];
        var review = await ChooseAsync(Owner, title, summary, note, plan,
            item => (item.Issue.Length != 0 ? $"跳过 · {item.Issue}   " : item.RestoreAdd ? "恢复新增登记 · " : "") + DescribeShelf(item.File),
            token, target, applyLabel: shared == null ? title : "取回勾选文件",
            initial: f => f.Issue.Length == 0, blocked: f => f.Issue.Length != 0,
            uncheck: ("排除无法取回项", "无法取回"), validate: target.Validate,
            selectionChanged: (count, issues, button, _) => button.IsEnabled = count > 0 && issues == 0,
            reviewTools: new(null, null, (owner, rows, index, ct) =>
                PreviewAsync(owner, "取回前查看差异", rows.Length, index,
                    (view, i) => view.ShowShelf(source, ws, rows[i][0].File, shared: shared), ct)),
            selectedItemsChanged: shared != null ? null : (picked, _) =>
            {
                if (!selected.SequenceEqual(picked)) removeAfter.IsChecked = false;
                selected = picked;
                removeAfter.IsEnabled = selected.Length != 0 && selected.All(item => CanChangeShelfFile(item.File));
            });
        if (review == null) return null;
        var files = review.Files;
        var creating = target.CreatesChange;
        EnsureSaved(files.Select(f => f.Path));
        if (creating)
        {
            await source.VerifyUnshelvePlanAsync(ws, files, 0, token, shared);
            EnsureSaved(files.Select(f => f.Path));
        }
        var number = await target.ResolveAsync(ws, token);
        P4UnshelveResult result;
        try
        {
            EnsureSaved(files.Select(f => f.Path));
            result = shared == null
                ? await source.UnshelveFilesAsync(ws, files, number, removeAfter.IsChecked == true, token)
                : await source.UnshelveSharedFilesAsync(ws, shared, files, number, token);
        }
        catch (Exception error) when (creating && error is (IOException or UnauthorizedAccessException or TimeoutException or InvalidOperationException or OperationCanceledException))
        {
            throw new IOException($"已创建 CL {number}，请刷新并核对取回结果。{error.GetBaseException().Message}");
        }
        completed?.Invoke(number, files.Select(f => f.File.DepotPath).ToArray());
        return $"已取回 {files.Length} 个文件到 {Label(number)}。" +
            (result.Unresolved > 0 ? $"还有 {result.Unresolved} 个文件需要解决冲突。" : "") +
            (result.CleanupWarning ?? (result.ShelfRemoved ? "已删除所选文件的搁置副本。" :
                shared == null ? "原搁置已保留。" : "源搁置已保留。"));
    }
}
