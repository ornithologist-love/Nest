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
                    ? new[] { Tr("files.conflict.skip"), Tr("files.conflict.carry") }
                    : new[] { Tr("files.conflict.skip"), Tr("files.conflict.keepAdd"), Tr("files.conflict.acceptDelete") } };
                var details = move
                    ? Tr("files.conflict.moveDetail", path, Path.GetRelativePath(ws.Root, plan.Destination!.Path))
                    : Tr("files.conflict.deleteDetail", path);
                rows.Children.Add(new StackPanel { Spacing = 4, Children = { Note(details), choice } });
                choices.Add((plan, choice));
            }
            catch (IOException error) { rows.Children.Add(Note(Tr("files.conflict.skipped", path, error.Message))); }
        }
        var apply = Button(Tr("files.conflict.applySelected"), true);
        var cancel = Button(Tr("common.cancel"));
        var buttons = Line(cancel, apply);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var panel = new Grid { Margin = new Thickness(18), RowDefinitions = new("Auto,*,Auto"), RowSpacing = 10 };
        panel.Children.Add(Note(Tr("files.conflict.reviewHint")));
        var scroll = new ScrollViewer { Content = rows };
        Grid.SetRow(scroll, 1); Grid.SetRow(buttons, 2);
        panel.Children.Add(scroll); panel.Children.Add(buttons);
        var dialog = Dialog(Tr("files.conflict.structuralTitle"), panel, 800, 540);
        void Update() => apply.IsEnabled = choices.Any(row => row.Choice.SelectedIndex > 0);
        foreach (var row in choices) row.Choice.SelectionChanged += (_, _) => Update();
        Update();
        apply.Click += (_, _) => { if (apply.IsEnabled) dialog.Close(true); };
        if (!await ShowAsync<bool>(owner, dialog, cancel, token)) return null;

        var selected = choices.Where(row => row.Choice.SelectedIndex > 0).Select(row =>
            (row.Plan, row.Choice.SelectedIndex == 1 ? P4StructuralChoice.KeepDraft : P4StructuralChoice.AcceptDeletion)).ToArray();
        EnsureSaved(selected.SelectMany(row => row.Plan.Paths), drafts?.Invoke());
        await ApplyStructuralSelectionAsync(ws, selected, token);
        return Tr("files.conflict.structuralDone", selected.Length, files.Length - selected.Length);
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
            (Mode.LeaveUnresolved, Tr("files.resolve.leave")), (Mode.KeepLocal, Tr("files.resolve.keepLocal")),
            (Mode.TakeSource, Tr("files.resolve.takeSource")),
        };
        if (conflict.CanMerge) modes.Add((Mode.SafeMerge, Tr("files.resolve.safeMerge")));
        if (CanReviewHunks(conflict)) modes.Add((Mode.Hunks, Tr("files.resolve.hunks")));
        var choices = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch, Name = "ConflictChoice",
            ItemsSource = modes.Select(m => m.Label).ToArray(), SelectedIndex = 0,
        };
        Mode SelectedMode() => choices.SelectedIndex < 0 ? Mode.LeaveUnresolved : modes[choices.SelectedIndex].Mode;
        var note = Note("");
        var apply = Button(Tr("files.resolve.confirm"), true);
        var cancel = Button(total > 1 ? Tr("files.resolve.stop") : Tr("common.cancel"));
        var skip = Button(Tr("files.resolve.skipThis"));
        skip.IsVisible = total > 1;
        var actions = Line(skip, cancel, apply);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var path = Note(Tr("files.resolve.pathNote", (total == 1 ? "" : $"{position} / {total}   ·   "), Path.GetRelativePath(ws.Root, file.Path), conflict.Source.Spec));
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
        var dialog = Dialog(Tr("files.resolve.title"), panel, 780, preview.IsVisible ? 562 : 324);
        if (preview.IsVisible)
        {
            if (fullDiff) preview.OpenFull += () => dialog.Close("compare");
            dialog.Opened += (_, _) => preview.ShowPending(source!, ws, file.Pending);
        }
        void Update()
        {
            var mode = SelectedMode();
            apply.IsEnabled = mode != Mode.LeaveUnresolved;
            apply.Content = mode == Mode.Hunks ? Tr("files.resolve.viewHunks") : Tr("files.resolve.confirm");
            note.Text = mode switch
            {
                Mode.KeepLocal => Tr("files.resolve.keepLocalHint"),
                Mode.TakeSource => Tr("files.resolve.takeSourceHint"),
                Mode.SafeMerge => Tr("files.resolve.safeMergeHint"),
                Mode.Hunks => Tr("files.resolve.hunksHint"),
                _ => Tr("files.resolve.chooseHint"),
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
            _ => throw new InvalidOperationException(Tr("files.resolve.needChoice")),
        };
        return await ResolveConflictAsync(ws, conflict, choice, token) ? P4Resolution.Resolved : P4Resolution.Remaining;
    }

    private static Task<P4HunkChoice?[]?> ChooseHunksAsync(Window owner, string path, P4ConflictHunkPlan plan, CancellationToken token)
    {
        var list = new StackPanel { Spacing = 16 };
        var selected = new P4HunkChoice?[plan.Hunks.Count];
        var progress = Note("");
        var apply = Button(Tr("files.resolve.saveResolved"), true);
        var cancel = Button(Tr("common.cancel"));
        var actions = Line(cancel, apply);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var scroll = new ScrollViewer { Content = list };
        var panel = new Grid
        {
            Margin = new Thickness(18), RowSpacing = 10, RowDefinitions = new("Auto,Auto,*,Auto,Auto"),
            Children = { Note(path), Note(Tr("files.resolve.hunkHint")),
                scroll, progress, actions },
        };
        for (var row = 1; row < panel.Children.Count; row++) Grid.SetRow(panel.Children[row], row);
        var dialog = Dialog(Tr("files.resolve.hunkTitle"), panel, 900, 660);

        for (var i = 0; i < plan.Hunks.Count; i++)
        {
            var index = i;
            var hunk = plan.Hunks[i];
            var where = hunk.Base.Length switch
            {
                0 => Tr("files.hunk.insertBefore", hunk.BaseStart + 1),
                1 => Tr("files.hunk.baseLine", hunk.BaseStart + 1),
                _ => Tr("files.hunk.baseRange", hunk.BaseStart + 1, hunk.BaseStart + hunk.Base.Length),
            };
            var sides = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 10 };
            var local = TextSide(Tr("common.myLocalCopy"), hunk.Local);
            var source = TextSide(Tr("files.hunk.theirs"), hunk.Source);
            Grid.SetColumn(source, 1);
            sides.Children.Add(local);
            sides.Children.Add(source);
            var choice = new ComboBox
            {
                ItemsSource = new[] { Tr("files.hunk.choose"), Tr("files.hunk.takeLocal"), Tr("files.hunk.takeTheirs"), Tr("files.hunk.keepBoth") }, SelectedIndex = 0,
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
                Children = { Note(Tr("files.hunk.section", i + 1, where)), sides,
                    new Expander { Header = Tr("files.hunk.viewBase"), Content = TextSide(Tr("files.hunk.base"), hunk.Base) }, choice },
            });
        }
        if (plan.Hunks.Count == 0) list.Children.Add(Note(Tr("files.hunk.noOverlap")));
        Update();
        apply.Click += (_, _) => { if (apply.IsEnabled) dialog.Close(selected); };
        return ShowAsync<P4HunkChoice?[]>(owner, dialog, cancel, token);

        void Update()
        {
            var remaining = selected.Count(c => c == null);
            apply.IsEnabled = remaining == 0;
            progress.Text = remaining > 0 ? Tr("files.hunk.remaining", remaining) : Tr("files.hunk.ready");
        }

        static Control TextSide(string title, string[] lines) => new StackPanel
        {
            Spacing = 4,
            Children = { Note(title), new TextBox
            {
                IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 160,
                FontFamily = new FontFamily("Consolas"),
                Text = lines.Length == 0 ? Tr("files.hunk.empty") : string.Concat(lines) +
                    (lines[^1].EndsWith('\n') ? "" : Tr("files.hunk.noNewline")),
            } },
        };
    }
}
