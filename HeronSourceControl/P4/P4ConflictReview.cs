using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using static HeronUAssetDiff.P4ChangelistSource;
using static HeronUAssetDiff.P4FileReview;

namespace HeronUAssetDiff;

internal enum P4Resolution { Stop, Skip, Compare, Resolved, Remaining }

internal static class P4ConflictReview
{
    private enum Mode { LeaveUnresolved, KeepLocal, TakeSource, SafeMerge, Hunks }

    internal static async Task<string?> ReviewStructuralAsync(Window owner, P4WorkspaceRecord ws, P4LocalFile[] files,
        Func<IEnumerable<string>>? drafts, CancellationToken token)
    {
        var choices = new List<(P4StructuralConflict Plan, ComboBox Choice)>();
        var rows = new StackPanel { Spacing = 14 };
        foreach (var file in files)
        {
            var path = Path.GetRelativePath(ws.Root, file.Path);
            try
            {
                var plan = await InspectStructuralConflictAsync(ws, file, token);
                var move = plan.Destination != null;
                var choice = new ComboBox { SelectedIndex = 0, ItemsSource = move
                    ? new[] { "跳过", "携带我的本地稿到新路径" }
                    : new[] { "跳过", "保留本地稿并登记为新增", "采用同事的删除，移除本地稿" } };
                var details = move
                    ? $"旧路径：{path}\n新路径：{Path.GetRelativePath(ws.Root, plan.Destination!.Path)}\n确认后移除旧路径，在新路径保留整份本地稿和签出，不合入同事的内容。"
                    : $"删除路径：{path}\n可保留原路径的本地稿并登记为新增，或移除本地文件并释放签出。";
                rows.Children.Add(new StackPanel { Spacing = 4, Children = { Note(details), choice } });
                choices.Add((plan, choice));
            }
            catch (IOException error) { rows.Children.Add(Note($"{path} · 本次不处理\n{error.Message}")); }
        }
        var apply = Button("只处理已选择的文件", true);
        var cancel = Button("取消");
        var buttons = Line(cancel, apply);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var panel = new Grid { Margin = new Thickness(18), RowDefinitions = new("Auto,*,Auto"), RowSpacing = 10 };
        panel.Children.Add(Note("先核对每条路径和结果。默认全部跳过；取消不修改文件、同步记录或签出。其他文件不在本次操作范围内。"));
        var scroll = new ScrollViewer { Content = rows };
        Grid.SetRow(scroll, 1); Grid.SetRow(buttons, 2);
        panel.Children.Add(scroll); panel.Children.Add(buttons);
        var dialog = Dialog("核对改名与删除冲突", panel, 800, 540);
        void Update() => apply.IsEnabled = choices.Any(row => row.Choice.SelectedIndex > 0);
        foreach (var row in choices) row.Choice.SelectionChanged += (_, _) => Update();
        Update();
        apply.Click += (_, _) => { if (apply.IsEnabled) dialog.Close(true); };
        if (!await ShowAsync<bool>(owner, dialog, cancel, token)) return null;

        var selected = choices.Where(row => row.Choice.SelectedIndex > 0).Select(row =>
            (row.Plan, row.Choice.SelectedIndex == 1 ? P4StructuralChoice.KeepDraft : P4StructuralChoice.AcceptDeletion)).ToArray();
        EnsureSaved(selected.SelectMany(row => row.Plan.Paths), drafts?.Invoke());
        await ApplyStructuralSelectionAsync(ws, selected, token);
        return $"已处理 {selected.Length} 个路径冲突 · 跳过或未处理 {files.Length - selected.Length} 个。其他文件未同步；请核对后再拉新。";
    }

    public static async Task<P4Resolution> ResolveAsync(Window owner, P4WorkspaceRecord ws, P4LocalFile file,
        P4ChangelistSource? source, Func<IEnumerable<string>>? drafts, CancellationToken token,
        int position = 1, int total = 1, bool fullDiff = false)
    {
        if (IsStructuralConflict(file))
            return await ReviewStructuralAsync(owner, ws, [file], drafts, token) == null ? P4Resolution.Skip : P4Resolution.Resolved;
        var conflict = await InspectConflictAsync(ws, file, token);
        var modes = new List<(Mode Mode, string Label)>
        {
            (Mode.LeaveUnresolved, "保持现状（稍后解决）"), (Mode.KeepLocal, "保留我的整份本地稿 (Target)"),
            (Mode.TakeSource, "采用同事的整份版本 (Source)"),
        };
        if (conflict.CanMerge) modes.Add((Mode.SafeMerge, "自动合并无冲突的修改"));
        if (CanReviewHunks(conflict)) modes.Add((Mode.Hunks, "按段解决文本冲突…"));
        var choices = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch, Name = "ConflictChoice",
            ItemsSource = modes.Select(m => m.Label).ToArray(), SelectedIndex = 0,
        };
        Mode SelectedMode() => choices.SelectedIndex < 0 ? Mode.LeaveUnresolved : modes[choices.SelectedIndex].Mode;
        var note = Note("");
        var apply = Button("确认解决", true);
        var cancel = Button(total > 1 ? "停止处理" : "取消");
        var skip = Button("跳过此份");
        skip.IsVisible = total > 1;
        var actions = Line(skip, cancel, apply);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var path = Note($"{(total == 1 ? "" : $"{position} / {total}   ·   ")}我的本地稿   {Path.GetRelativePath(ws.Root, file.Path)}\n合并来源   {conflict.Source.Spec}");
        path.MaxLines = 4;
        path.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(path, path.Text);
        var preview = new P4DiffSummary();
        var sameSource = file.CanCompare && file.Depot == conflict.Source.DepotPath && file.Have == conflict.Source.Revision;
        preview.IsVisible = sameSource && source != null;
        var panel = new Grid
        {
            Margin = new Thickness(18), RowSpacing = 10, RowDefinitions = new("Auto,*,Auto,Auto,Auto"),
            Children = { path, preview, choices, note, actions },
        };
        for (var i = 1; i < panel.Children.Count; i++) Grid.SetRow(panel.Children[i], i);
        var dialog = Dialog("解决冲突", panel, 780, preview.IsVisible ? 562 : 324);
        if (preview.IsVisible)
        {
            if (fullDiff) preview.OpenFull += () => dialog.Close("compare");
            dialog.Opened += (_, _) => preview.ShowPending(source!, ws, file.Pending);
        }
        void Update()
        {
            var mode = SelectedMode();
            apply.IsEnabled = mode != Mode.LeaveUnresolved;
            apply.Content = mode == Mode.Hunks ? "查看冲突段" : "确认解决";
            note.Text = mode switch
            {
                Mode.KeepLocal => "整份保留本地稿，忽略来源中的全部修改。",
                Mode.TakeSource => "整份替换本地文件。当前未提交的内容将丢失。",
                Mode.SafeMerge => "同一处发生冲突时保留本地稿，文件继续标为待解决。",
                Mode.Hunks => "逐段核对冲突并手动选择；确认前不会改动本地稿。",
                _ => "不改动磁盘或待解决状态。请先选择一种解决方式。",
            };
        }
        choices.SelectionChanged += (_, _) => Update();
        Update();
        skip.Click += (_, _) => dialog.Close("skip");
        apply.Click += (_, _) => dialog.Close("resolve");
        var answer = await ShowAsync<string>(owner, dialog, cancel, token);
        if (answer == "compare") return P4Resolution.Compare;
        if (answer == "skip") return P4Resolution.Skip;
        if (answer != "resolve") return P4Resolution.Stop;
        EnsureSaved([file.Path], drafts?.Invoke());
        if (SelectedMode() == Mode.Hunks)
        {
            var review = await PreviewConflictHunksAsync(ws, conflict, token);
            var selected = await ChooseHunksAsync(owner, path.Text ?? file.Path, review.Plan, token);
            if (selected == null) return P4Resolution.Stop;
            EnsureSaved([file.Path], drafts?.Invoke());
            return await ResolveConflictHunksAsync(ws, review, selected, token) ? P4Resolution.Resolved : P4Resolution.Remaining;
        }
        var choice = SelectedMode() switch
        {
            Mode.KeepLocal => P4MergeChoice.KeepLocal, Mode.TakeSource => P4MergeChoice.TakeSource,
            Mode.SafeMerge => P4MergeChoice.SafeMerge,
            _ => throw new InvalidOperationException("请选择解决方式。"),
        };
        return await ResolveConflictAsync(ws, conflict, choice, token) ? P4Resolution.Resolved : P4Resolution.Remaining;
    }

    private static Task<P4HunkChoice?[]?> ChooseHunksAsync(Window owner, string path, P4ConflictHunkPlan plan, CancellationToken token)
    {
        var list = new StackPanel { Spacing = 16 };
        var selected = new P4HunkChoice?[plan.Hunks.Count];
        var progress = Note("");
        var apply = Button("保存并标记已解决", true);
        var cancel = Button("取消");
        var actions = Line(cancel, apply);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var scroll = new ScrollViewer { Content = list };
        var panel = new Grid
        {
            Margin = new Thickness(18), RowSpacing = 10, RowDefinitions = new("Auto,Auto,*,Auto,Auto"),
            Children = { Note(path), Note("无冲突的修改会合入；有冲突的段必须逐段选择。「保留两边」按本地、同事的顺序保留整段。保存不会提交 P4。"),
                scroll, progress, actions },
        };
        for (var row = 1; row < panel.Children.Count; row++) Grid.SetRow(panel.Children[row], row);
        var dialog = Dialog("按段解决文本冲突", panel, 900, 660);

        for (var i = 0; i < plan.Hunks.Count; i++)
        {
            var index = i;
            var hunk = plan.Hunks[i];
            var where = hunk.Base.Length switch
            {
                0 => $"基线第 {hunk.BaseStart + 1} 行前插入",
                1 => $"基线第 {hunk.BaseStart + 1} 行",
                _ => $"基线第 {hunk.BaseStart + 1}–{hunk.BaseStart + hunk.Base.Length} 行",
            };
            var sides = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 10 };
            var local = TextSide("我的本地稿", hunk.Local);
            var source = TextSide("同事版本", hunk.Source);
            Grid.SetColumn(source, 1);
            sides.Children.Add(local);
            sides.Children.Add(source);
            var choice = new ComboBox
            {
                ItemsSource = new[] { "请选择…", "采用本地", "采用同事", "保留两边（本地 → 同事）" }, SelectedIndex = 0,
                Name = $"HunkChoice{i + 1}",
            };
            choice.SelectionChanged += (_, _) =>
            {
                selected[index] = choice.SelectedIndex switch
                {
                    1 => P4HunkChoice.Local, 2 => P4HunkChoice.Source, 3 => P4HunkChoice.Both, _ => null,
                };
                Update();
            };
            list.Children.Add(new StackPanel
            {
                Spacing = 6,
                Children = { Note($"第 {i + 1} 段 · {where}"), sides,
                    new Expander { Header = "查看共同基线", Content = TextSide("共同基线", hunk.Base) }, choice },
            });
        }
        if (plan.Hunks.Count == 0) list.Children.Add(Note("没有重叠冲突，确认后保存合并结果。"));
        Update();
        apply.Click += (_, _) => { if (apply.IsEnabled) dialog.Close(selected); };
        return ShowAsync<P4HunkChoice?[]>(owner, dialog, cancel, token);

        void Update()
        {
            var remaining = selected.Count(c => c == null);
            apply.IsEnabled = remaining == 0;
            progress.Text = remaining > 0 ? $"还有 {remaining} 段未选择。" : "可保存合并结果。";
        }

        static Control TextSide(string title, string[] lines) => new StackPanel
        {
            Spacing = 4,
            Children = { Note(title), new TextBox
            {
                IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 160,
                FontFamily = new FontFamily("Consolas"),
                Text = lines.Length == 0 ? "（无内容）" : string.Concat(lines) +
                    (lines[^1].EndsWith('\n') ? "" : "\n（文件末尾无换行）"),
            } },
        };
    }
}
