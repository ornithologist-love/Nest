using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using static HeronUAssetDiff.P4ChangelistSource;
using static HeronUAssetDiff.P4FileReview;

namespace HeronUAssetDiff;

public sealed partial class LocalFilesView
{
    private sealed record RevisionChoice(int Number, bool Change, bool Only, DateTime? At);

    async Task<RevisionChoice?> AskVersionAsync(P4LocalFile file, bool undo, CancellationToken token)
    {
        var type = new ComboBox { Name = "RevisionKind", ItemsSource = undo ? new[] { "仅撤销这一版", "从这一版开始，撤到最新版" } :
            file.IsFolder ? new[] { "提交编号 (CL)", "服务器时间" } : new[] { "文件版本号", "提交编号 (CL)", "服务器时间" },
            SelectedIndex = 0, MinWidth = 178 };
        int Mode() => file.IsFolder ? type.SelectedIndex + 1 : type.SelectedIndex;
        var input = new TextBox { Name = "RevisionInput", PlaceholderText = "正整数", MinWidth = 235,
            Text = file.IsFolder ? "" : file.Head.ToString(CultureInfo.InvariantCulture) };
        var only = new CheckBox { Content = "仅取这次提交改过的文件", IsChecked = true };
        var hint = Note("");
        var cancel = Button("取消");
        var preview = Button("预览范围", true);
        var actions = Line(cancel, preview);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var panel = new StackPanel { Spacing = 12, Margin = new Thickness(18), Children =
        {
            Note(file.Path), Line(type, input), only, hint, actions,
        } };
        var dialog = Dialog(undo ? "撤销已提交的修改" : "获取指定版本", panel, 620, 326);
        int Number()
        {
            var valid = !undo && Mode() == 1 ? P4Submission.TryNumber(input.Text, out var n)
                : DiffSessionView.TryHistoryNumber(input.Text, out n);
            return valid ? n : 0;
        }
        DateTime? Moment() => Mode() == 2 && DateTime.TryParseExact(input.Text?.Trim(),
            ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) ? dt : null;
        void Update()
        {
            var n = Number();
            var change = Mode() == 1 && !undo;
            only.IsVisible = change;
            if (Mode() == 2)
            {
                var at = Moment();
                preview.IsEnabled = at.HasValue;
                hint.Text = at.HasValue
                    ? FormattableString.Invariant($"取回服务器时间 {at:yyyy-MM-dd HH:mm:ss} 的版本。之后新增的文件会从本地移除，请先核对预览。")
                    : "请输入服务器时间，例如 2026-01-05 18:30 或 2026-01-05 18:30:20。";
                return;
            }
            preview.IsEnabled = n > 0 && (change || n <= file.Head);
            hint.Text = change ? only.IsChecked == true ? "只取指定 CL 的改动，保留范围内其余文件。" :
                "所选范围将回到该 CL 提交时的状态，之后新增的文件会从本地移除。" :
                !preview.IsEnabled ? $"请输入 1 到 {file.Head} 的版本号。" :
                undo ? n == 1 ? "撤销首次新增会登记删除。预览后再决定是否保存。" :
                    type.SelectedIndex == 1 || n == file.Head ? $"准备将内容恢复为 #{n - 1}，作为新的待提交修改。" :
                    $"只撤销 #{n} 的修改。后续版本需要拉新并合并。" :
                $"本地 #{file.Have}  ·  最新 #{file.Head}。获取旧版只影响这台机器。";
        }
        type.SelectionChanged += (_, _) =>
        {
            input.PlaceholderText = Mode() == 2 ? "yyyy-MM-dd HH:mm:ss" : "正整数";
            if (!undo) input.Text = Mode() == 0 ? file.Head.ToString(CultureInfo.InvariantCulture) : "";
            Update();
            input.Focus();
            input.SelectAll();
        };
        input.TextChanged += (_, _) => Update();
        only.IsCheckedChanged += (_, _) => Update();
        void Confirm()
        {
            Update();
            if (preview.IsEnabled) dialog.Close(new RevisionChoice(Number(), Mode() == 1, only.IsChecked == true, Moment()));
        }
        preview.Click += (_, _) => Confirm();
        input.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) { e.Handled = true; Confirm(); } };
        dialog.Opened += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!dialog.IsVisible) return;
            input.Focus();
            input.SelectAll();
        });
        Update();
        return await ShowAsync<RevisionChoice>(Owner, dialog, cancel, token);
    }

    Task<string?> ChooseRevisionAsync(P4LocalFile file) => RunAsync("正在检查版本…", async (ws, token) =>
    {
        var choice = await AskVersionAsync(file, false, token);
        if (choice == null) return null;
        if (choice.At != null) return await SyncAsync(ws, [file], null, token, at: choice.At);
        if (choice.Change) return await SyncAsync(ws, [file], null, token, choice.Number, choice.Only);
        return await FetchRevisionAsync(ws, new(file.Depot, choice.Number), token);
    });

    internal Task<string?> GetHistoryLatestAsync(P4WorkspaceRecord ws, P4AssetRevision version)
    {
        if (workspace != ws) return Task.FromResult<string?>("工作区已切换，请重新选择文件。");
        return RunAsync("正在检查最新版本…", async (current, token) =>
        {
            // The selected history row may be old. Let the live sync preview pin today's head.
            var file = await ResolveHistoryFileAsync(current, version, token);
            if (file.Deleted && file.Have == 0 && !file.Open)
                return file.Exists ? "仓库已删除此路径，已保留本地同名文件。" : "仓库已删除此路径，本地无需拉新。";
            return await SyncAsync(current, [file], null, token);
        });
    }

    private P4SyncPreview ProtectEditorDrafts(P4SyncPreview plan)
    {
        if (Drafts?.Invoke()?.ToHashSet(LocalPaths) is not { Count: > 0 } drafts) return plan;
        var skipped = plan.Files.Where(f => drafts.Contains(f.Path))
            .Select(f => new P4SyncEntry(f.Path, P4SyncOutcome.Protected, "draft")).ToArray();
        return skipped.Length == 0 ? plan : plan with
        {
            Files = plan.Files.Where(f => !drafts.Contains(f.Path)).ToArray(),
            Protected = [.. plan.Protected, .. skipped],
        };
    }

    // null means the candidate was not blocked. Closing the protection dialog
    // deliberately returns a message, never permission to run sync.
    private static async Task<string?> OfferProtectedRevisionAsync(P4WorkspaceRecord ws, P4LocalFile file,
        P4AssetRevision version, Window owner, CancellationToken token, bool hasUnsavedDraft = false)
    {
        if (!await RequiresRevisionProtectionAsync(ws, file, version, hasUnsavedDraft, token)) return null;

        using var source = new P4ChangelistSource();
        var row = await source.ReadHistoryRevisionAsync(ws.Root, ws.ToConnection(), version, token);
        var cancel = Button("关闭");
        var compare = Button("与本地稿只读对比");
        var save = Button("另存旧版…", true);
        compare.IsEnabled = file.Exists && CanPreview(file.Pending with { FileType = row.FileType }) && !row.IsAbsent && !row.IsPurged;
        save.IsEnabled = !row.IsAbsent && !row.IsPurged;
        var body = new StackPanel { Margin = new(18), Spacing = 12, Children =
        {
            Note(DisplayPath(version.Spec)),
            Note("检测到本地改动或签出，已停止取回。只读对比使用磁盘上已保存的内容。另存不会改动原稿、已同步版本或签出状态。"),
            Line(cancel, compare, save),
        } };
        var dialog = Dialog("已保护本地稿", body, 590, 240);
        compare.Click += (_, _) => dialog.Close("compare");
        save.Click += (_, _) => dialog.Close("save");
        switch (await ShowAsync<string>(owner, dialog, cancel, token))
        {
            case "compare":
                if (IsSubmittedAsset(row))
                    await DiffSessionView.ShowProtectedHistoryComparisonAsync(owner, source, ws, row, token);
                else
                    await P4RevisionPreview.ShowAsync(owner, ws, row, true, token, "旧版与本地稿 · 只读");
                return "已只读对比，未改动本地稿或同步记录。";
            case "save":
                return await SaveHistoryCopyAsync(owner, ws.Root, ws.ToConnection(), version, token) ?? "已取消另存，本地稿保持不变。";
            default:
                return "已保护本地稿，未取版。";
        }
    }

    internal static async Task<string?> SaveHistoryCopyAsync(Window owner, string workspace, P4WorkspaceConnection connection,
        P4AssetRevision version, CancellationToken token)
    {
        var name = Path.GetFileName(DisplayPath(version.DepotPath));
        var extension = Path.GetExtension(name);
        var options = new FilePickerSaveOptions
        {
            Title = $"另存 #{version.Revision}（工作区外的新文件）",
            SuggestedFileName = $"{Path.GetFileNameWithoutExtension(name)}-rev{version.Revision}{extension}",
            DefaultExtension = extension.TrimStart('.'),
            ShowOverwritePrompt = false,
        };
        while (true)
        {
            token.ThrowIfCancellationRequested();
            using var destination = await owner.StorageProvider.SaveFilePickerAsync(options);
            if (destination == null) return null;
            token.ThrowIfCancellationRequested();
            var path = destination.TryGetLocalPath() ?? throw new IOException("请选择本机文件夹。");
            try { ValidateHistoryCopyPath(workspace, path); }
            catch (IOException error)
            {
                var retry = Button("重新选择…", true);
                var cancel = Button("取消");
                var body = new StackPanel { Margin = new(18), Spacing = 12, Children =
                {
                    Note(error.Message), Note(path), Line(cancel, retry),
                } };
                var dialog = Dialog("未写入文件", body, 540, 225);
                retry.Click += (_, _) => dialog.Close(true);
                if (!await ShowAsync<bool>(owner, dialog, cancel, token)) return null;
                continue;
            }

            using var saving = CancellationTokenSource.CreateLinkedTokenSource(token);
            var copy = WriteHistoryCopyAsync(workspace, connection, version, path, saving.Token);
            if (await Task.WhenAny(copy, Task.Delay(450, token)) != copy && !copy.IsCompleted && owner.IsVisible && !token.IsCancellationRequested)
            {
                var cancel = Button("取消另存");
                var body = new StackPanel { Margin = new(18), Spacing = 12, Children =
                {
                    Note($"{name}  #{version.Revision}"), Note(path),
                    new ProgressBar { IsIndeterminate = true }, cancel,
                } };
                var progress = Dialog("正在另存历史版本", body, 540, 228);
                progress.Closed += (_, _) => { if (!copy.IsCompleted) saving.Cancel(); };
                var shown = ShowAsync<bool>(owner, progress, cancel, CancellationToken.None);
                await Task.WhenAny(copy, shown);
                if (progress.IsVisible) progress.Close();
                await shown;
            }
            try { await copy; }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && saving.IsCancellationRequested)
            { return null; }
            return $"已另存 #{version.Revision} 到 {path}，原稿和工作区状态保持不变。";
        }
    }

    internal Task<string?> GetChangeAsync(P4WorkspaceRecord ws, string directory, int change, bool only, bool beforeChange = false)
    {
        if (ws != workspace) return Task.FromResult<string?>("工作区已切换，请重新选择。");
        return RunAsync("正在检查提交涉及的版本…", (current, token) =>
            SyncAsync(current, [new(directory, true, Directory.Exists(directory))], null, token, change, only, beforeChange: beforeChange));
    }

    Task<string?> ChooseUndoAsync(P4LocalFile file) => RunAsync("正在检查更正范围…", async (ws, token) =>
    {
        var choice = await AskVersionAsync(file, true, token);
        if (choice == null) return null;
        return await UndoAsync(ws, file, choice.Number, choice.Change ? file.Head : choice.Number, token);
    });

    internal Task<string?> UndoRevisionAsync(P4WorkspaceRecord ws, P4AssetRevision version, bool restore)
    {
        if (ws != workspace) return Task.FromResult<string?>("工作区已切换，请重新选择。");
        return RunAsync("正在检查更正范围…", async (current, token) =>
        {
            var file = await ResolveHistoryFileAsync(current, version, token);
            if (restore && version.Revision >= file.Head) throw new IOException("所选版本已经是最新版。");
            return restore ? await UndoAsync(current, file, version.Revision + 1, file.Head, token) :
                await UndoAsync(current, file, version.Revision, version.Revision, token);
        });
    }

    async Task<string?> UndoAsync(P4WorkspaceRecord ws, P4LocalFile file, int first, int last, CancellationToken token)
    {
        var plan = await PreviewUndoAsync(ws, file, first, last, TargetNumber, token);
        var range = first == last ? $"#{first}" : $"#{first} 至 #{last}";
        var effect = plan.Action == "delete" ? "登记删除文件" : last == file.Head ? $"把内容从 #{last} 恢复到 #{first - 1}" :
            $"撤销 #{first} 的改动，后续版本需要拉新并合并";
        var review = await ChooseAsync(Owner, "保存到待提交列表", $"撤销 {range} · {Label(plan.Change)}",
            "生成一份待提交的更正，保留所有历史版本。提交后才会影响团队。", new[] { file },
            f => $"{Relative(ws, f.Path)}\n{effect}", token,
            reviewTools: PreviewSource is not { } source ? null : new(null, null, (owner, _, _, ct) =>
                PreviewAsync(owner, "核对更正方向", 1, 0, (view, _) => view.ShowCorrection(source, ws, plan), ct)));
        if (review == null) return null;
        EnsureSaved([file.Path]);
        var result = await ApplyUndoAsync(ws, plan, token);
        return $"更正已保存到 {Label(result.Change)}。请核对差异" + (result.CanMergeLatest ? "并拉新合并后再提交。" : "后再提交。");
    }

    void OnResolve(object? sender, RoutedEventArgs e)
    {
        if (!ResolveButton.IsEnabled) return;
        var files = Selected().Where(f => f.Open && f.Unresolved).Select(f => f.Pending).ToArray();
        if (files.Length > 0) _ = ResolveAsync(files, conflictsOnly: true);
    }

    internal Task<string?> ResolveAsync(PendingFileItem[] pending, bool conflictsOnly = false) =>
        RunAsync("正在检查待解决项…", async (ws, token) =>
        {
            var files = await PendingSelectionAsync(ws, pending, token);
            var behind = files.Where(f => f.CanMergeLatest || IsStructuralConflict(f)).ToArray();
            if (!conflictsOnly && behind.Length > 0)
                return await SyncAsync(ws, behind, null, token, skippedOpened: files.Length - behind.Length);
            return await ReviewConflictsAsync(ws, files, token);
        });

    void ResolveFolder(P4LocalFile folder) => _ = RunAsync("正在检查目录里的待解决项…", async (ws, token) =>
        await ReviewConflictsAsync(ws, await OpenedInScopeAsync(ws, [folder], token), token));

    async Task<string?> ReviewConflictsAsync(P4WorkspaceRecord ws, P4LocalFile[] files, CancellationToken token)
    {
        var structural = files.Where(IsStructuralConflict).ToArray();
        if (structural.Length != 0)
            return await P4ConflictReview.ReviewStructuralAsync(Owner, ws, structural, Drafts, token);
        var pending = files.Where(f => f.Unresolved).ToArray();
        if (pending.Length == 0)
        {
            SetMessage("所选范围没有待解决项。");
            return null;
        }
        var resolved = 0;
        var attempted = false;
        for (var i = 0; i < pending.Length; i++)
        {
            var file = pending[i];
            var result = await P4ConflictReview.ResolveAsync(Owner, ws, file, PreviewSource, Drafts, token,
                i + 1, pending.Length, fullDiff: true);
            if (result == P4Resolution.Compare) PreviewRequested?.Invoke(file, false);
            if (result is P4Resolution.Stop or P4Resolution.Compare) break;
            if (result == P4Resolution.Skip) continue;
            attempted = true;
            if (result == P4Resolution.Resolved) resolved++;
        }
        if (!attempted)
        {
            SetMessage("未解决任何文件，已保留本地稿。");
            return null;
        }
        if (pending.Length == 1)
            return resolved > 0 ? $"已解决 {Path.GetFileName(pending[0].Path)}，请核对 {Label(pending[0].Change)} 中的差异。" :
                "仍有冲突，已保留本地稿。请对比后选择保留哪一份。";
        return $"已解决 {resolved} / {pending.Length} 个文件，仍待解决 {pending.Length - resolved} 个。请在待提交列表核对。";
    }
}
