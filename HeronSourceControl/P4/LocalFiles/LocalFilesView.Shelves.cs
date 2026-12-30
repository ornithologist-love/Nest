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
        sharedShelfButton = Button(Tr("common.unshelveByNumber"));
        sharedShelfButton.Click += (_, _) => _ = TakeSharedShelfAsync();
        Commands.Children.Add(sharedShelfButton);
    }

    internal Task<string?> TakeSharedShelfAsync(int? preferredTarget = null, Action<int, string[]>? completed = null) =>
        RunAsync(Tr("files.shelf.querying"), async (ws, token) =>
        {
            if (string.IsNullOrWhiteSpace(ws.Stream)) throw new IOException(Tr("files.shelf.needStream"));
            var input = new TextBox { Name = "SharedShelfNumber", PlaceholderText = Tr("files.shelf.pasteNumber") };
            var cancel = Button(Tr("common.cancel"));
            var query = Button(Tr("files.shelf.queryPreview"), true);
            query.IsEnabled = false;
            var panel = new StackPanel { Margin = new(18), Spacing = 10, Children =
                { Note(Tr("files.shelf.sharedHint")), input, Line(cancel, query) } };
            var dialog = Dialog(Tr("files.shelf.byNumberTitle"), panel, 540, 240);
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
            if (preferred == number) throw new IOException(Tr("files.shelf.needOtherTarget"));
            return await TakeShelfFilesAsync(ws, source, plan, new TargetPicker(choices, preferred), completed, token, shelf);
        });

    internal Task<string?> ShelveAsync(P4ChangelistSource source, P4PendingService service, PendingFileItem[] pending,
        Action<int, string[]>? completed = null) =>
        RunAsync(Tr("files.shelf.checkingScope"), async (ws, token) =>
        {
            var opened = await PendingSelectionAsync(ws, pending, token);
            var files = await IncludeMovedFilesAsync(ws, opened, token);
            if (files.Length == 0 || files.Any(f => f.Change != files[0].Change))
                throw new IOException(Tr("files.shelf.sameChange"));
            var number = files[0].Change;
            var description = new TextBox { PlaceholderText = Tr("files.shelf.newDesc"), IsVisible = number == 0 };
            var revert = new CheckBox { Content = Tr("files.shelf.revertAfter") };
            var existing = number == 0 ? new Dictionary<string, PendingFileItem>(StringComparer.Ordinal) :
                (await source.ReadShelfFilesAsync(number, ws.Root, ws.ToConnection(), token))
                    .ToDictionary(f => f.DepotPath, StringComparer.Ordinal);
            bool Replaces(P4LocalFile file) => existing.ContainsKey(file.Depot);
            var confirm = new CheckBox { Content = Tr("files.shelf.allowOverwrite"), IsVisible = files.Any(Replaces) };
            var options = new StackPanel { Spacing = 6, Children = { description, confirm, revert } };
            var hint = (number == 0 ? Tr("files.shelf.fromDefault") : Tr("files.shelf.checkedOnly")) +
                (confirm.IsVisible ? Tr("files.shelf.updateHint") : Tr("files.shelf.keepLocal"));
            static bool Unavailable(P4LocalFile file) => file.Unresolved || !file.Exists && !file.Pending.IsRemoved;
            bool CanStore(P4LocalFile file) => !Unavailable(file) &&
                (!existing.TryGetValue(file.Depot, out var stored) || !file.Move && CanChangeShelfFile(stored));
            var blockedGroups = files.Where(f => !CanStore(f)).Select(Group).ToHashSet(StringComparer.Ordinal);
            bool Eligible(P4LocalFile file) => !blockedGroups.Contains(Group(file));
            if (blockedGroups.Count > 0)
                hint += Tr("files.shelf.excluded");
            Button? apply = null;
            P4LocalFile[] selected = [];
            void UpdateAction()
            {
                if (apply == null) return;
                var replacing = selected.Count(Replaces);
                confirm.IsEnabled = replacing != 0;
                apply.IsEnabled = selected.Length > 0 && selected.All(Eligible) &&
                    (number > 0 || !string.IsNullOrWhiteSpace(description.Text)) && (replacing == 0 || confirm.IsChecked == true);
                apply.Content = replacing == 0 ? Tr("files.shelf.title") : Tr("files.shelf.overwrite", replacing);
            }
            description.TextChanged += (_, _) => UpdateAction();
            confirm.IsCheckedChanged += (_, _) => UpdateAction();
            var review = await ChooseAsync(Owner, Tr("files.shelf.title"), number == 0 ? Tr("files.shelf.newAndShelve") : Tr("files.shelf.toChange", number),
                hint, files, f => (!Eligible(f) ? Tr("files.shelf.cannot") : Replaces(f) ? Tr("files.shelf.updatePrefix") : "") + DescribeOpen(ws, f), token, options,
                initial: Eligible, group: Group, applyLabel: Tr("files.shelf.title"), blocked: Replaces, uncheck: (Tr("files.shelf.excludeExisting"), Tr("files.shelf.willOverwrite")),
                reviewTools: new(
                    files.Any(f => f.Action == "edit") ? (picked, ct) => UnchangedEditsAsync(ws, picked, ct) : null, null,
                    (owner, rows, index, ct) => PreviewAsync(owner, Tr("files.shelf.previewDiff"), rows.Length, index, (view, i) =>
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
            if (prior.Length > 0 && confirm.IsChecked != true) throw new IOException(Tr("files.shelf.confirmOverwrite"));
            var result = await source.ShelveFilesAsync(ws, service, review.Files, description.Text, release, token, prior);
            completed?.Invoke(result, review.Files.Select(f => f.Depot).ToArray());
            return release ? Tr("files.shelf.doneReverted", review.Files.Length, result) : Tr("files.shelf.doneKept", review.Files.Length, result);
        });

    internal Task<string?> ReviewShelfAsync(P4ChangelistSource source, PendingSnapshot snapshot, PendingChangelistItem shelf,
        IReadOnlyList<PendingTreeNode> nodes, string? filter, bool remove, int? preferredTarget = null,
        Action<int, string[]>? completed = null) =>
        RunAsync(remove ? Tr("files.shelf.checkingRemove") : Tr("files.shelf.previewUnshelve"), async (ws, token) =>
        {
            if (snapshot.Workspace != ws) throw new IOException(Tr("files.shelf.workspaceChanged"));
            if (shelf.ShelfFiles == null)
                shelf = shelf with { ShelfFiles = await source.ReadShelfFilesAsync(shelf.Number, ws.Root, ws.ToConnection(), token) };
            var visible = PendingPathTreeBuilder.VisibleShelfFiles(shelf, filter);
            var paths = nodes.Where(n => n.File != null).Select(n => n.File!.DepotPath).ToHashSet(StringComparer.Ordinal);
            var folders = nodes.Where(n => n.Kind == PendingNodeKind.Folder).Select(n => "//" + n.FullPath.Trim('/') + "/").ToArray();
            var all = nodes.Any(n => n.IsChangelist || n.Kind == PendingNodeKind.Shelf);
            var files = visible.Where(f => all || paths.Contains(f.DepotPath) ||
                folders.Any(folder => f.DepotPath.StartsWith(folder, StringComparison.Ordinal))).ToArray();
            if (files.Length == 0) throw new IOException(Tr("files.shelf.noneMatch"));
            if (remove)
            {
                var removal = await ChooseAsync(Owner, Tr("files.shelf.removeTitle"), Tr("files.shelf.removeSummary", shelf.Number),
                    Tr("files.shelf.removeDetail"),
                    files, f => (CanChangeShelfFile(f) ? "" : Tr("files.shelf.checkP4V")) + DescribeShelf(f), token,
                    initial: CanChangeShelfFile, blocked: f => !CanChangeShelfFile(f), applyLabel: Tr("files.shelf.confirmRemove"),
                    uncheck: (Tr("files.shelf.excludeUnremovable"), Tr("files.shelf.cannotRemove")),
                    selectionChanged: (count, issues, apply, _) => apply.IsEnabled = count > 0 && issues == 0,
                    reviewTools: new(null, null, (owner, rows, index, ct) =>
                        PreviewAsync(owner, Tr("files.shelf.previewRemove"), rows.Length, index,
                            (view, i) => view.ShowShelf(source, ws, rows[i][0]), ct)));
                if (removal == null) return null;
                await source.DeleteShelfFilesAsync(ws, removal.Files, token);
                return Tr("files.shelf.removed", shelf.Number, removal.Files.Length);
            }
            var changes = snapshot.Changelists.Where(c => c.IsDefault || OwnsChange(ws, c))
                .Select(c => new LocalChangeChoice(c.Number, c.IsDefault ? "default" : $"CL {c.Number}  {c.SingleLineDescription}"));
            var target = new TargetPicker(changes, preferredTarget ?? shelf.Number);
            var plan = await source.PreviewUnshelveAsync(ws, files, shelf.Number, token);
            return await TakeShelfFilesAsync(ws, source, plan, target, completed, token);
        });

    private static string DescribeShelf(PendingFileItem file)
    {
        var action = file.Action switch { "add" => Tr("common.added"), "edit" => Tr("common.edited"), "delete" => Tr("common.deleted"), _ => file.Action };
        return $"{action}   {DisplayPath(file.DepotPath)}  {file.RevisionText}";
    }

    private async Task<string?> TakeShelfFilesAsync(P4WorkspaceRecord ws, P4ChangelistSource source,
        P4ShelfTarget[] plan, TargetPicker target, Action<int, string[]>? completed, CancellationToken token,
        P4SharedShelf? shared = null)
    {
        var removeAfter = new CheckBox { Content = Tr("files.shelf.deleteAfter") };
        ToolTip.SetTip(removeAfter, Tr("files.shelf.deleteAfterTip"));
        if (shared == null)
        {
            target.Children.Add(removeAfter);
            target.DestinationChanged += () => removeAfter.IsChecked = false;
        }
        var title = shared == null ? Tr("files.shelf.unshelve") : Tr("files.shelf.unshelveShared");
        var summary = shared == null ? Tr("files.shelf.fromChange", plan[0].File.ChangeNumber, plan.Length) :
            Tr("files.shelf.fromUser", shared.User, shared.Number, plan.Length);
        var restoreAdd = plan.Any(f => f.RestoreAdd);
        var note = shared == null
            ? restoreAdd ? Tr("files.shelf.unshelveNoteRestore") : Tr("files.shelf.unshelveNote")
            : restoreAdd ? Tr("files.shelf.unshelveNoteSharedRestore") : Tr("files.shelf.unshelveNoteShared");
        P4ShelfTarget[] selected = [];
        var review = await ChooseAsync(Owner, title, summary, note, plan,
            item => (item.Issue.Length != 0 ? Tr("files.shelf.skipIssue", item.Issue) : item.RestoreAdd ? Tr("files.shelf.restoreAdd") : "") + DescribeShelf(item.File),
            token, target, applyLabel: shared == null ? title : Tr("files.shelf.unshelveChecked"),
            initial: f => f.Issue.Length == 0, blocked: f => f.Issue.Length != 0,
            uncheck: (Tr("files.shelf.excludeBlocked"), Tr("files.shelf.cannotUnshelve")), validate: target.Validate,
            selectionChanged: (count, issues, button, _) => button.IsEnabled = count > 0 && issues == 0,
            reviewTools: new(null, null, (owner, rows, index, ct) =>
                PreviewAsync(owner, Tr("files.shelf.previewUnshelveDiff"), rows.Length, index,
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
            throw new IOException(Tr("files.shelf.createdNeedRefresh", number, error.GetBaseException().Message));
        }
        completed?.Invoke(number, files.Select(f => f.File.DepotPath).ToArray());
        return Tr("files.shelf.unshelved", files.Length, Label(number)) +
            (result.Unresolved > 0 ? Tr("files.shelf.needResolve", result.Unresolved) : "") +
            (result.CleanupWarning ?? (result.ShelfRemoved ? Tr("files.shelf.copiesDeleted") :
                shared == null ? Tr("files.shelf.kept") : Tr("files.shelf.sourceKept")));
    }
}
