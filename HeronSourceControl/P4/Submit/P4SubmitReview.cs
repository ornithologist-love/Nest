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
        if (files.Length == 0) throw new ArgumentException(Tr("submit.selectPendingFiles"));
        files = await P4ChangelistSource.IncludeMovedFilesAsync(workspace, files, token);
        var snapshot = await pendingService.LoadPendingAsync(workspace, token);
        var original = snapshot.Changelists.SingleOrDefault(c => c.Number == files[0].Change);
        if (original == null) throw new IOException(Tr("submit.pendingGone"));
        var singleChange = files.All(f => f.Change == original.Number);
        var initial = files.Select(f => f.Depot).ToHashSet(StringComparer.Ordinal);
        if (singleChange && !initial.IsSubsetOf(original.Files.Select(f => f.DepotPath)))
            throw new IOException(Tr("submit.pendingChanged"));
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
            PlaceholderText = Tr("submit.descriptionPlaceholder"), AcceptsReturn = true, MinHeight = 82, MaxHeight = 116,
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
            release.Content = Tr("submit.releaseUnchanged", unchanged.Length);
            ToolTip.SetTip(release, string.Join("\n", unchanged.Take(16).Select(f => Path.GetRelativePath(workspace.Root, f.Path))) +
                (unchanged.Length > 16 ? Tr("submit.moreFiles", unchanged.Length - 16) : ""));
        }
        var options = new StackPanel { Spacing = 4, Children = { release, description, effect } };
        void Changed(int count, int issues, Button go, Button save)
        {
            var releasing = release.IsChecked == true ? excluded.Length : 0;
            var split = !complete || count + releasing != files.Length;
            var create = split || original.IsDefault && !string.IsNullOrWhiteSpace(description.Text);
            go.Content = create ? Tr("submit.createAndOpen") : Tr("submit.openSubmitPage");
            go.IsEnabled = issues == 0 && count > 0 && (!split && original.IsDefault || !string.IsNullOrWhiteSpace(description.Text));
            save.IsEnabled = count > 0 && !string.IsNullOrWhiteSpace(description.Text);
            effect.Text = (releasing == 0 ? "" : Tr("submit.releaseFirst", releasing)) + (issues > 0 ? Tr("submit.cannotSubmitCount", issues) :
                split ? Tr("submit.splitHint") :
                original.IsDefault ? Tr("submit.defaultHint") :
                Tr("submit.saveToCl", original.Number));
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
        static string? ActionLabel(P4LocalFile file) => file.CanMergeLatest ? Tr("common.syncEllipsis") :
            file.Unresolved && !file.Move && file.Exists ? Tr("common.resolveEllipsis") : null;
        async Task<(P4LocalFile, string)?> UpdateAsync(Window dialog, P4LocalFile file, CancellationToken ct)
        {
            if (file.CanMergeLatest)
            {
                var plan = await P4ChangelistSource.PreviewLocalSyncAsync(workspace, [file], null, ct);
                if (plan.Files is not [{ Opened: { } opened }] || opened.Depot != file.Depot ||
                    opened.Change != file.Change || opened.Have != file.Have || opened.Head != file.Head)
                    throw new IOException(Tr("submit.stateChanged"));
                var confirmed = await P4FileReview.ChooseAsync(dialog, Tr("submit.syncBeforeSubmit"), Tr("submit.syncThisFile"),
                    Tr("submit.syncKeepLocal"),
                    plan.Files, f => $"{Path.GetRelativePath(workspace.Root, f.Path)}   #{f.Have} → #{f.Revision}", ct,
                    applyLabel: Tr("common.sync"));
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
                ? fresh.Unresolved ? Tr("submit.syncedNeedResolve") : Tr("submit.syncedReviewDiff")
                : fresh.Unresolved ? Tr("submit.stillConflicted") :
                    Tr("submit.resolvedKeep");
            return (fresh, message);
        }
        var choice = await P4FileReview.ChooseAsync(owner, Tr("submit.reviewPendingFiles"), Tr("submit.chooseFiles"),
            Tr("submit.saveOnlyHint"),
            files, f => LocalFilesView.DescribeOpen(workspace, f), token, options, Tr("submit.saveOnly"),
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
                (dialog, rows, index, ct) => P4FileReview.PreviewAsync(dialog, Tr("submit.previewBeforeSubmit"), source, workspace, rows, index, ct),
                ActionLabel, UpdateAsync),
            uncheck: (Tr("submit.excludeUnsubmittable"), Tr("submit.cannotSubmit")));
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
                throw new IOException(Tr("submit.unchangedScopeChanged"));
            var count = await P4ChangelistSource.RevertLocalFilesAsync(workspace, Release, true, token);
            if (count != Release.Length) throw new IOException(Tr("submit.releasedPartial", count));
            released = Tr("submit.releasedCount", count);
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
        if (SaveOnly) return Tr("submit.savedNotSubmitted", prepared.Number, prepared.Files.Count);
        token.ThrowIfCancellationRequested();
        if (track != null) track(await P4ChangelistSource.BeginSubmitCheckAsync(workspace, prepared, token));
        var target = await P4SubmitCommand.OpenAsync(workspace, prepared.Number, directory, token);
        return target switch
        {
            P4SubmitTarget.Dialog => Tr("submit.openedDialog", prepared.DisplayNumber, prepared.Files.Count),
            P4SubmitTarget.Pending => Tr("submit.openPendingSubmit", prepared.DisplayNumber),
            _ => Tr("submit.requestedP4V", prepared.DisplayNumber)
        };
    }
}
