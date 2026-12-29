using Avalonia.Controls;
using Avalonia.Media;

namespace HeronUAssetDiff;

internal sealed record P4SubmitReview(P4LocalFile[] Files, PendingChangelistItem? Whole, string Description, bool SaveOnly)
{
    P4LocalFile[] Release { get; init; } = [];

    internal static async Task<P4SubmitReview?> ChooseAsync(Window owner, P4WorkspaceRecord workspace,
        P4PendingService pendingService, P4ChangelistSource source, P4LocalFile[] files, bool includeOtherFiles,
        Func<IEnumerable<string>>? drafts, Action workspaceChanged, CancellationToken token)
    {
        if (files.Length == 0) throw new ArgumentException("请选择待提交的文件。");
        files = await P4ChangelistSource.IncludeMovedFilesAsync(workspace, files, token);
        var snapshot = await pendingService.LoadPendingAsync(workspace, token);
        var original = snapshot.Changelists.SingleOrDefault(c => c.Number == files[0].Change);
        if (original == null) throw new IOException("已找不到这份待提交单，请刷新。");
        var singleChange = files.All(f => f.Change == original.Number);
        var initial = files.Select(f => f.Depot).ToHashSet(StringComparer.Ordinal);
        if (singleChange && !initial.IsSubsetOf(original.Files.Select(f => f.DepotPath)))
            throw new IOException("文件所属的待提交单有变化，请刷新后重试。");
        var complete = original.Files.Count == initial.Count && singleChange;
        // For small, single-CL file picks show the other entries unchecked,
        // exactly as in the native form. A folder stays scoped to that folder.
        if (!complete && singleChange && original.Files.Count <= 500 && includeOtherFiles &&
            original.Files.Count > files.Length)
        {
            files = await P4ChangelistSource.PendingSelectionAsync(workspace, original.Files, token);
            complete = true;
        }
        var description = new TextBox
        {
            Text = complete && !original.IsDefault ? original.Description.Trim() : "",
            PlaceholderText = "填写这次改动的说明", AcceptsReturn = true, MinHeight = 82, MaxHeight = 116,
            TextWrapping = TextWrapping.Wrap,
        };
        var effect = P4FileReview.Note("");
        var release = new CheckBox { IsVisible = false };
        P4LocalFile[] excluded = [];
        void UpdateExcluded(P4LocalFile[] unchanged)
        {
            if (excluded.SequenceEqual(unchanged)) return;
            excluded = unchanged;
            release.IsChecked = false;
            release.IsVisible = unchanged.Length > 0;
            release.Content = $"保存或打开提交页前，释放这 {unchanged.Length} 个未修改的签出";
            ToolTip.SetTip(release, string.Join("\n", unchanged.Take(16).Select(f => Path.GetRelativePath(workspace.Root, f.Path))) +
                (unchanged.Length > 16 ? $"\n另有 {unchanged.Length - 16} 个文件" : ""));
        }
        var options = new StackPanel { Spacing = 4, Children = { release, description, effect } };
        void Changed(int count, int issues, Button go, Button save)
        {
            var releasing = release.IsChecked == true ? excluded.Length : 0;
            var split = !complete || count + releasing != files.Length;
            var create = split || original.IsDefault && !string.IsNullOrWhiteSpace(description.Text);
            go.Content = create ? "新建单并打开提交页" : "打开提交页";
            go.IsEnabled = issues == 0 && count > 0 && (!split && original.IsDefault || !string.IsNullOrWhiteSpace(description.Text));
            save.IsEnabled = count > 0 && !string.IsNullOrWhiteSpace(description.Text);
            effect.Text = (releasing == 0 ? "" : $"先释放 {releasing} 个签出。") + (issues > 0 ? $"勾选的文件里有 {issues} 个暂时无法提交。可取消勾选，或填写说明后仅保存。" :
                split ? "只把勾选的文件移入新待提交单，未选文件留在原处。请填写说明。" :
                original.IsDefault ? "填写说明会新建编号单。留空可直接打开 default 的提交页。" :
                $"保存到 CL {original.Number}。关闭 P4V 后，已保存的说明仍然保留。");
        }
        Button? launch = null, saveOnly = null;
        var selected = 0;
        var problems = 0;
        void UpdateActions()
        {
            if (launch != null && saveOnly != null) Changed(selected, problems, launch, saveOnly);
        }
        description.TextChanged += (_, _) => UpdateActions();
        release.IsCheckedChanged += (_, _) => UpdateActions();
        static string? ActionLabel(P4LocalFile file) => file.CanMergeLatest ? "拉新…" :
            file.Unresolved && !file.Move && file.Exists ? "解决冲突…" : null;
        async Task<(P4LocalFile, string)?> UpdateAsync(Window dialog, P4LocalFile file, CancellationToken ct)
        {
            if (file.CanMergeLatest)
            {
                var plan = await P4ChangelistSource.PreviewLocalSyncAsync(workspace, [file], null, ct);
                if (plan.Files is not [{ Opened: { } opened }] || opened.Depot != file.Depot ||
                    opened.Change != file.Change || opened.Have != file.Have || opened.Head != file.Head)
                    throw new IOException("签出状态或最新版本已变化，请重新核对。");
                var confirmed = await P4FileReview.ChooseAsync(dialog, "提交前拉新", "只拉新这一份已签出的文件",
                    "保留本地稿和签出，拉新后请核对冲突。取消提交仍会保留这次拉新。",
                    plan.Files, f => $"{Path.GetRelativePath(workspace.Root, f.Path)}   #{f.Have} → #{f.Revision}", ct,
                    applyLabel: "拉新");
                if (confirmed == null) return null;
                P4FileReview.EnsureSaved([file.Path], drafts?.Invoke());
                await P4ChangelistSource.CheckOpenedAsync(workspace, [file], ct, checkDisk: true);
                await P4ChangelistSource.SyncLocalAsync(workspace, plan, ct);
            }
            else
            {
                var result = await P4ConflictReview.ResolveAsync(dialog, workspace, file, source, drafts, ct);
                if (result == P4Resolution.Stop) return null;
            }
            workspaceChanged();
            var fresh = (await P4ChangelistSource.PendingSelectionAsync(workspace, [file.Pending], ct)).Single();
            var message = file.CanMergeLatest
                ? fresh.Unresolved ? "已拉新并保留本地稿，点「解决冲突」核对两份内容。" : "已拉新，请核对差异。"
                : fresh.Unresolved ? "仍有冲突。已保留本地稿，可重新选择处理方式。" :
                    "已解决此文件的冲突。请核对差异，取消提交仍保留已解决的内容。";
            return (fresh, message);
        }
        var choice = await P4FileReview.ChooseAsync(owner, "核对待提交文件", "选择本次要交的文件",
            "仅保存会留在待提交列表。项目检查、提交后继续签出和最终确认在 P4V 完成。",
            files, f => LocalFilesView.DescribeOpen(workspace, f), token, options, "仅保存",
            initial: f => initial.Contains(f.Depot), group: P4FileReview.Group, blocked: f => f.SubmitIssue.Length > 0,
            selectionChanged: (count, issues, go, save) =>
            {
                (selected, problems, launch, saveOnly) = (count, issues, go, save);
                Changed(count, issues, go, save);
            },
            reviewTools: new(
                files.Any(f => f.Action == "edit")
                    ? (picked, ct) => P4ChangelistSource.UnchangedEditsAsync(workspace, picked, ct) : null,
                UpdateExcluded,
                (dialog, rows, index, ct) => P4FileReview.PreviewAsync(dialog, "提交前查看差异", source, workspace, rows, index, ct),
                ActionLabel, UpdateAsync),
            uncheck: ("排除无法提交的文件", "无法提交"));
        if (choice == null) return null;
        var releases = release.IsChecked == true ? excluded : [];
        var remove = releases.Select(f => f.Depot).ToHashSet(StringComparer.Ordinal);
        var whole = complete && choice.Files.Length + remove.Count == files.Length
            ? original with { Files = original.Files.Where(f => !remove.Contains(f.DepotPath)).ToArray() } : null;
        return new(choice.Files, whole, description.Text ?? "", choice.Alternative) { Release = releases };
    }

    internal async Task<string> ApplyAsync(P4WorkspaceRecord workspace, P4PendingService pendingService,
        string directory, IEnumerable<string>? draftPaths, CancellationToken token, Action<P4SubmitCheck>? track = null)
    {
        P4FileReview.EnsureSaved(Files.Concat(Release).Select(f => f.Path), draftPaths);
        var released = "";
        if (Release.Length > 0)
        {
            await P4ChangelistSource.CheckOpenedAsync(workspace, Files, token, checkDisk: true);
            var unchanged = await P4ChangelistSource.UnchangedEditsAsync(workspace, Release, token);
            if (unchanged.Length != Release.Length || Release.IntersectBy(Files.Select(f => f.Depot), f => f.Depot).Any())
                throw new IOException("未修改文件的范围已变化，已停止释放。请重新核对。");
            var count = await P4ChangelistSource.RevertLocalFilesAsync(workspace, Release, true, token);
            if (count != Release.Length) throw new IOException($"已释放 {count} 个未修改签出，其余文件请刷新核对。");
            released = $"已释放 {count} 个未修改签出。";
        }
        try { return released + await SaveOrOpenAsync(workspace, pendingService, directory, token, track); }
        catch (Exception error) when (released.Length > 0)
        {
            throw new IOException(released + error.GetBaseException().Message);
        }
    }

    async Task<string> SaveOrOpenAsync(P4WorkspaceRecord workspace, P4PendingService pendingService,
        string directory, CancellationToken token, Action<P4SubmitCheck>? track)
    {
        var prepared = await P4ChangelistSource.PrepareSubmitAsync(workspace, pendingService, Files, Whole,
            Description, SaveOnly, token);
        if (SaveOnly) return $"已保存 CL {prepared.Number} · {prepared.Files.Count} 个文件，尚未提交。";
        token.ThrowIfCancellationRequested();
        if (track != null) track(await P4ChangelistSource.BeginSubmitCheckAsync(workspace, prepared, token));
        var target = await P4SubmitCommand.OpenAsync(workspace, prepared.Number, directory, token);
        return target switch
        {
            P4SubmitTarget.Dialog => $"已打开 {prepared.DisplayNumber} 的提交窗口，请核对 {prepared.Files.Count} 个文件并确认。",
            P4SubmitTarget.Pending => $"请在 P4V 的 Pending 中选择 {prepared.DisplayNumber}，右键 Submit…",
            _ => $"已请求 P4V 打开 {prepared.DisplayNumber}，完成后请刷新。"
        };
    }
}
