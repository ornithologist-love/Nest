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
        var type = new ComboBox { Name = "RevisionKind", ItemsSource = undo ? new[] { Tr("files.undo.thisOnly"), Tr("files.undo.throughHead") } :
            file.IsFolder ? new[] { Tr("files.revision.cl"), Tr("files.revision.serverTime") } : new[] { Tr("files.revision.fileRev"), Tr("files.revision.cl"), Tr("files.revision.serverTime") },
            SelectedIndex = 0, MinWidth = 248 };
        int Mode() => file.IsFolder ? type.SelectedIndex + 1 : type.SelectedIndex;
        var input = new TextBox { Name = "RevisionInput", PlaceholderText = Tr("files.revision.positiveInt"), MinWidth = 235,
            Text = file.IsFolder ? "" : file.Head.ToString(CultureInfo.InvariantCulture) };
        var only = new CheckBox { Content = Tr("files.revision.onlyChange"), IsChecked = true };
        var hint = Note("");
        var cancel = Button(Tr("common.cancel"));
        var preview = Button(Tr("files.revision.preview"), true);
        var actions = Line(cancel, preview);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var panel = new StackPanel { Spacing = 12, Margin = new Thickness(18), Children =
        {
            Note(file.Path), Line(type, input), only, hint, actions,
        } };
        var dialog = Dialog(undo ? Tr("files.undo.title") : Tr("files.revision.title"), panel, 620, 326);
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
                    ? Tr("files.revision.timeHint", at)
                    : Tr("files.revision.timePrompt");
                return;
            }
            preview.IsEnabled = n > 0 && (change || n <= file.Head);
            hint.Text = change ? only.IsChecked == true ? Tr("files.revision.onlyChangeHint") :
                Tr("files.revision.toChangeHint") :
                !preview.IsEnabled ? Tr("files.revision.rangeHint", file.Head) :
                undo ? n == 1 ? Tr("files.undo.firstAdd") :
                    type.SelectedIndex == 1 || n == file.Head ? Tr("files.undo.restoreTo", n - 1) :
                    Tr("files.undo.thisRevHint", n) :
                Tr("files.revision.localHead", file.Have, file.Head);
        }
        type.SelectionChanged += (_, _) =>
        {
            input.PlaceholderText = Mode() == 2 ? "yyyy-MM-dd HH:mm:ss" : Tr("files.revision.positiveInt");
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

    Task<string?> ChooseRevisionAsync(P4LocalFile file) => RunAsync(Tr("files.revision.checkingVersion"), async (ws, token) =>
    {
        var choice = await AskVersionAsync(file, false, token);
        if (choice == null) return null;
        if (choice.At != null) return await SyncAsync(ws, [file], null, token, at: choice.At);
        if (choice.Change) return await SyncAsync(ws, [file], null, token, choice.Number, choice.Only);
        return await FetchRevisionAsync(ws, new(file.Depot, choice.Number), token);
    });

    internal Task<string?> GetHistoryLatestAsync(P4WorkspaceRecord ws, P4AssetRevision version)
    {
        if (workspace != ws) return Task.FromResult<string?>(Tr("common.workspaceSwitched"));
        return RunAsync(Tr("files.revision.checkingHead"), async (current, token) =>
        {
            // The selected history row may be old. Let the live sync preview pin today's head.
            var file = await ResolveHistoryFileAsync(current, version, token);
            if (file.Deleted && file.Have == 0 && !file.Open)
                return file.Exists ? Tr("files.revision.deletedKept") : Tr("files.revision.deletedGone");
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
        var cancel = Button(Tr("common.close"));
        var compare = Button(Tr("files.revision.compareLocal"));
        var save = Button(Tr("files.revision.saveAs"), true);
        compare.IsEnabled = file.Exists && CanPreview(file.Pending with { FileType = row.FileType }) && !row.IsAbsent && !row.IsPurged;
        save.IsEnabled = !row.IsAbsent && !row.IsPurged;
        var body = new StackPanel { Margin = new(18), Spacing = 12, Children =
        {
            Note(DisplayPath(version.Spec)),
            Note(Tr("files.revision.protectedDetail")),
            Line(cancel, compare, save),
        } };
        var dialog = Dialog(Tr("files.revision.protectedTitle"), body, 590, 240);
        compare.Click += (_, _) => dialog.Close("compare");
        save.Click += (_, _) => dialog.Close("save");
        switch (await ShowAsync<string>(owner, dialog, cancel, token))
        {
            case "compare":
                if (IsSubmittedAsset(row))
                    await DiffSessionView.ShowProtectedHistoryComparisonAsync(owner, source, ws, row, token);
                else
                    await P4RevisionPreview.ShowAsync(owner, ws, row, true, token, Tr("common.oldVsLocalReadOnly"));
                return Tr("files.revision.compared");
            case "save":
                return await SaveHistoryCopyAsync(owner, ws.Root, ws.ToConnection(), version, token) ?? Tr("files.revision.saveCanceled");
            default:
                return Tr("files.revision.protectedNoGet");
        }
    }

    internal static async Task<string?> SaveHistoryCopyAsync(Window owner, string workspace, P4WorkspaceConnection connection,
        P4AssetRevision version, CancellationToken token)
    {
        var name = Path.GetFileName(DisplayPath(version.DepotPath));
        var extension = Path.GetExtension(name);
        var options = new FilePickerSaveOptions
        {
            Title = Tr("files.revision.saveTitle", version.Revision),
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
            var path = destination.TryGetLocalPath() ?? throw new IOException(Tr("files.revision.needLocalFolder"));
            try { ValidateHistoryCopyPath(workspace, path); }
            catch (IOException error)
            {
                var retry = Button(Tr("files.revision.chooseAgain"), true);
                var cancel = Button(Tr("common.cancel"));
                var body = new StackPanel { Margin = new(18), Spacing = 12, Children =
                {
                    Note(error.Message), Note(path), Line(cancel, retry),
                } };
                var dialog = Dialog(Tr("files.revision.notWritten"), body, 540, 225);
                retry.Click += (_, _) => dialog.Close(true);
                if (!await ShowAsync<bool>(owner, dialog, cancel, token)) return null;
                continue;
            }

            using var saving = CancellationTokenSource.CreateLinkedTokenSource(token);
            var copy = WriteHistoryCopyAsync(workspace, connection, version, path, saving.Token);
            if (await Task.WhenAny(copy, Task.Delay(450, token)) != copy && !copy.IsCompleted && owner.IsVisible && !token.IsCancellationRequested)
            {
                var cancel = Button(Tr("files.revision.cancelSave"));
                var body = new StackPanel { Margin = new(18), Spacing = 12, Children =
                {
                    Note($"{name}  #{version.Revision}"), Note(path),
                    new ProgressBar { IsIndeterminate = true }, cancel,
                } };
                var progress = Dialog(Tr("files.revision.saving"), body, 540, 228);
                progress.Closed += (_, _) => { if (!copy.IsCompleted) saving.Cancel(); };
                var shown = ShowAsync<bool>(owner, progress, cancel, CancellationToken.None);
                await Task.WhenAny(copy, shown);
                if (progress.IsVisible) progress.Close();
                await shown;
            }
            try { await copy; }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && saving.IsCancellationRequested)
            { return null; }
            return Tr("files.revision.saved", version.Revision, path);
        }
    }

    internal Task<string?> GetChangeAsync(P4WorkspaceRecord ws, string directory, int change, bool only, bool beforeChange = false)
    {
        if (ws != workspace) return Task.FromResult<string?>(Tr("files.workspaceReselect"));
        return RunAsync(Tr("files.revision.checkingChange"), (current, token) =>
            SyncAsync(current, [new(directory, true, Directory.Exists(directory))], null, token, change, only, beforeChange: beforeChange));
    }

    Task<string?> ChooseUndoAsync(P4LocalFile file) => RunAsync(Tr("files.undo.checking"), async (ws, token) =>
    {
        var choice = await AskVersionAsync(file, true, token);
        if (choice == null) return null;
        return await UndoAsync(ws, file, choice.Number, choice.Change ? file.Head : choice.Number, token);
    });

    internal Task<string?> UndoRevisionAsync(P4WorkspaceRecord ws, P4AssetRevision version, bool restore)
    {
        if (ws != workspace) return Task.FromResult<string?>(Tr("files.workspaceReselect"));
        return RunAsync(Tr("files.undo.checking"), async (current, token) =>
        {
            var file = await ResolveHistoryFileAsync(current, version, token);
            if (restore && version.Revision >= file.Head) throw new IOException(Tr("files.undo.alreadyHead"));
            return restore ? await UndoAsync(current, file, version.Revision + 1, file.Head, token) :
                await UndoAsync(current, file, version.Revision, version.Revision, token);
        });
    }

    async Task<string?> UndoAsync(P4WorkspaceRecord ws, P4LocalFile file, int first, int last, CancellationToken token)
    {
        var plan = await PreviewUndoAsync(ws, file, first, last, TargetNumber, token);
        var range = first == last ? $"#{first}" : Tr("files.undo.range", first, last);
        var effect = plan.Action == "delete" ? Tr("files.undo.markDelete") : last == file.Head ? Tr("files.undo.restoreContent", last, first - 1) :
            Tr("files.undo.thisChange", first);
        var review = await ChooseAsync(Owner, Tr("files.undo.savePending"), Tr("files.undo.summary", range, Label(plan.Change)),
            Tr("files.undo.detail"), new[] { file },
            f => $"{Relative(ws, f.Path)}\n{effect}", token,
            reviewTools: PreviewSource is not { } source ? null : new(null, null, (owner, _, _, ct) =>
                PreviewAsync(owner, Tr("files.undo.preview"), 1, 0, (view, _) => view.ShowCorrection(source, ws, plan), ct)));
        if (review == null) return null;
        EnsureSaved([file.Path]);
        var result = await ApplyUndoAsync(ws, plan, token);
        return result.CanMergeLatest ? Tr("files.undo.savedMerge", Label(result.Change)) : Tr("files.undo.savedSubmit", Label(result.Change));
    }

    void OnResolve(object? sender, RoutedEventArgs e)
    {
        if (!ResolveButton.IsEnabled) return;
        var files = Selected().Where(f => f.Open && f.Unresolved).Select(f => f.Pending).ToArray();
        if (files.Length > 0) _ = ResolveAsync(files, conflictsOnly: true);
    }

    internal Task<string?> ResolveAsync(PendingFileItem[] pending, bool conflictsOnly = false) =>
        RunAsync(Tr("files.resolve.checking"), async (ws, token) =>
        {
            var files = await PendingSelectionAsync(ws, pending, token);
            var behind = files.Where(f => f.CanMergeLatest || IsStructuralConflict(f)).ToArray();
            if (!conflictsOnly && behind.Length > 0)
                return await SyncAsync(ws, behind, null, token, skippedOpened: files.Length - behind.Length);
            return await ReviewConflictsAsync(ws, files, token);
        });

    void ResolveFolder(P4LocalFile folder) => _ = RunAsync(Tr("files.resolve.checkingFolder"), async (ws, token) =>
        await ReviewConflictsAsync(ws, await OpenedInScopeAsync(ws, [folder], token), token));

    async Task<string?> ReviewConflictsAsync(P4WorkspaceRecord ws, P4LocalFile[] files, CancellationToken token)
    {
        var structural = files.Where(IsStructuralConflict).ToArray();
        if (structural.Length != 0)
            return await P4ConflictReview.ReviewStructuralAsync(Owner, ws, structural, Drafts, token);
        var pending = files.Where(f => f.Unresolved).ToArray();
        if (pending.Length == 0)
        {
            SetMessage(Tr("files.resolve.none"));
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
            SetMessage(Tr("files.resolve.noneResolved"));
            return null;
        }
        if (pending.Length == 1)
            return resolved > 0 ? Tr("files.resolve.one", Path.GetFileName(pending[0].Path), Label(pending[0].Change)) :
                Tr("files.resolve.stillConflict");
        return Tr("files.resolve.partial", resolved, pending.Length, pending.Length - resolved);
    }
}
