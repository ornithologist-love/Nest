using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using static HeronUAssetDiff.P4ChangelistSource;

namespace HeronUAssetDiff;

public sealed partial class LocalFilesView
{
    internal CancellationToken SyncViewLifetime { get; set; }
    internal event Action<P4WorkspaceRecord, P4SyncEntry>? SyncFollowUpRequested;
    private P4SyncEntry? syncFollowUp;

    void OnSync(object? sender, RoutedEventArgs e)
    {
        if (!SyncButton.IsEnabled) return;
        var files = Selected();
        if (files.Length == 0) files = [new(folder, true, Directory.Exists(folder))];
        RequestSync(files);
    }

    void RequestSync(P4LocalFile[] files)
    {
        _ = RunAsync(Tr("files.sync.previewing"), (ws, token) => SyncAsync(ws, files, null, token));
    }

    internal Task<string?> GetRevisionAsync(P4WorkspaceRecord ws, P4AssetRevision version)
    {
        if (workspace != ws) return Task.FromResult<string?>(Tr("common.workspaceSwitched"));
        return RunAsync(Tr("files.revision.checking"), (current, token) => FetchRevisionAsync(current, version, token));
    }

    private async Task<string?> FetchRevisionAsync(P4WorkspaceRecord ws, P4AssetRevision version, CancellationToken token)
    {
        var file = await ResolveHistoryFileAsync(ws, version, token);
        return await OfferProtectedRevisionAsync(ws, file, version, Owner, token,
            hasUnsavedDraft: Drafts?.Invoke()?.Contains(file.Path, LocalPaths) == true) ??
            await SyncAsync(ws, [file], version.Revision, token);
    }

    internal Task<string?> GetSubmittedFilesAsync(P4WorkspaceRecord ws, P4HistoryRevision[] selection, bool latest,
        bool beforeChange = false)
    {
        if (workspace != ws) return Task.FromResult<string?>(Tr("common.workspaceSwitched"));
        if (latest && beforeChange || selection.Length == 0 || selection.Any(r => r.Change <= 0 ||
            r.Change != selection[0].Change || r.IsPurged || !IsHistoryPath(r.Version.DepotPath) ||
            r.Version.Revision <= 0 || r.Version.ShelvedChange != 0))
            return Task.FromResult<string?>(Tr("files.revision.sameChange"));
        if (latest && selection.Length == 1) return GetHistoryLatestAsync(ws, selection[0].Version);
        if (!latest && !beforeChange && selection is [{ IsAbsent: false } single]) return GetRevisionAsync(ws, single.Version);
        return GetSubmittedPathsAsync(ws, selection.Select(r => r.Version.DepotPath),
            latest ? null : selection[0].Change, beforeChange);
    }

    internal Task<string?> GetSubmittedPathsAsync(P4WorkspaceRecord ws, IEnumerable<string> depots, int? change,
        bool beforeChange)
    {
        if (workspace != ws) return Task.FromResult<string?>(Tr("common.workspaceSwitched"));
        var paths = depots.ToHashSet(StringComparer.Ordinal);
        if (paths.Count == 0 || paths.Any(path => !IsHistoryPath(path)) || change is <= 0 || beforeChange && change == null)
            return Task.FromResult<string?>(Tr("files.revision.reselect"));
        return RunAsync(Tr("files.revision.checkingFiles"), async (current, token) =>
        {
            var files = await FileStatusAsync(current, paths.ToArray(), token);
            if (files.Length != paths.Count || !paths.SetEquals(files.Select(f => f.Depot)))
                throw new IOException(Tr("files.revision.unmapped"));
            return await SyncAsync(current, files, null, token, change, change != null,
                beforeChange: beforeChange);
        });
    }

    async Task<string?> SyncAsync(P4WorkspaceRecord ws, P4LocalFile[] files, int? revision, CancellationToken token,
        int? change = null, bool onlyChange = false, int skippedOpened = 0, DateTime? at = null, bool beforeChange = false)
    {
        var excluded = skippedOpened > 0 ? Tr("files.sync.skippedOpened", skippedOpened) : "";
        if (revision == null && change == null && at == null)
        {
            // An older CL can contain paths that no longer exist at Head. Never sync an empty scope.
            static bool AlreadyRemoved(P4LocalFile file) =>
                !file.IsFolder && !file.Open && file.Deleted && file.Have == 0 && file.Depot.Length != 0;
            var removedAtHead = files.Count(AlreadyRemoved);
            if (removedAtHead > 0)
            {
                var note = Tr("files.sync.skippedRemoved", removedAtHead);
                if (files.Length == removedAtHead) return note + excluded;
                files = files.Where(f => !AlreadyRemoved(f)).ToArray();
                excluded += " · " + note;
            }
        }
        var structural = await FindStructuralConflictsAsync(ws, files, revision, change, onlyChange, at, beforeChange, token);
        if (structural.Length != 0)
            return await P4ConflictReview.ReviewStructuralAsync(Owner, ws, structural, Drafts, token);
        var plan = ProtectEditorDrafts(await PreviewLocalSyncAsync(ws, files, revision, token, change, onlyChange, at, beforeChange));
        if ((change != null || at != null) && files is [{ IsFolder: false } single] &&
            plan.Files.Count == 0 && plan.Protected.Any(f => LocalPaths.Equals(f.Path, single.Path)))
        {
            var version = await ProtectedRevisionTargetAsync(ws, single.Depot, change, onlyChange, at, beforeChange, token);
            if (version != null)
            {
                var current = await ResolveHistoryFileAsync(ws, version, token);
                var message = await OfferProtectedRevisionAsync(ws, current, version, Owner, token, hasUnsavedDraft: true);
                if (message != null) return message;
            }
        }
        var skipped = plan.Protected.Count > 0 ? Tr("files.sync.protectedSkip", plan.Protected.Count) : "";
        var title = at != null ? Tr("files.sync.toTime", at) :
            beforeChange ? Tr("files.sync.beforeChange", change) :
            change != null ? onlyChange ? Tr("files.sync.onlyChange", change) : Tr("files.sync.toChange", change) :
            revision != null ? Tr("files.sync.getRevision", revision) : Tr("common.sync");
        if (plan.Files.Count == 0)
        {
            if (plan.Protected.Count == 0) return excluded.Length == 0 ? Tr("files.sync.nothing", title) : Tr("files.sync.nothingExtra", title, excluded);
            return await ShowSyncResultAsync(ws, title, plan.Protected, token, excluded);
        }
        var detail = at != null ? Tr("files.sync.detailTime") :
            beforeChange ? Tr("files.sync.detailBefore") :
            change != null ? onlyChange ? Tr("files.sync.detailOnly") :
            Tr("files.sync.detailToChange") :
            revision != null ? Tr("files.sync.detailRevision") :
            Tr("files.sync.detailDefault");
        var removed = plan.Files.Count(f => f.Action == "deleted");
        var summary = Tr("files.sync.summaryAll", plan.Files.Count, FormatSize(plan.Files.Sum(f => f.Bytes)),
            removed > 0 ? Tr("files.sync.previewRemoved", removed) : "", skipped, excluded);
        static string ActionLabel(P4SyncFile f) => f.Action switch
        {
            "added" => Tr("common.added"), "deleted" => Tr("files.sync.removeLocal"), "restore" => Tr("files.sync.restore"),
            "resolve" => Tr("files.sync.keepResolve"), _ => Tr("files.sync.update"),
        };
        string Describe(P4SyncFile f)
        {
            var versions = f.Action == "deleted" ? Tr("files.sync.deletedVersions", f.Revision) :
                f.Action == "restore" || f.ExistedAtPreview == false ? Tr("files.sync.missingVersions", f.Revision) :
                f.Have > 0 && f.Have != f.Revision ? $"#{f.Have} → #{f.Revision}" : $"#{f.Revision}";
            var size = f.Bytes > 0 ? $"   ·   {FormatSize(f.Bytes)}" : "";
            return $"{ActionLabel(f)}   {versions}   {Relative(ws, f.Path)}{size}";
        }
        Control? protectedList = plan.Protected.Count == 0 ? null : new Expander
        {
            Header = Tr("files.sync.protectHeader", plan.Protected.Count),
            IsExpanded = true,
            Content = new ListBox { ItemsSource = plan.Protected.Select(f => DescribeSyncResult(ws, f)).ToArray(), MaxHeight = 100,
                ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<string>((s, _) => P4FileReview.Note(s ?? "")) },
        };
        var review = await P4FileReview.ChooseAsync(Owner, title, summary, detail, plan.Files, Describe, token, protectedList,
            blocked: f => f.Action == "deleted", uncheck: (Tr("files.sync.excludeRemovals"), Tr("files.sync.willRemove")),
            category: plan.Files.Select(f => f.Action).Distinct().Skip(1).Any() ? ActionLabel : null,
            byteSize: plan.Files.Any(f => f.Bytes > 0) ? f => f.Bytes : null,
            reviewTools: PreviewSource is not { } source ? null : new(null, null, (owner, rows, index, ct) =>
                P4FileReview.PreviewAsync(owner, Tr("files.sync.previewDiff"), rows.Length, index,
                    (view, i) => view.ShowSyncTarget(source, ws, rows[i][0]), ct)));
        if (review == null) return null;
        EnsureSaved(review.Files.Select(f => f.Path));
        return await UpdateAndShowSyncAsync(ws, title, plan with { Files = review.Files }, token, excluded);
    }

    static string DescribeSyncResult(P4WorkspaceRecord ws, P4SyncEntry file)
    {
        var label = file.Outcome == P4SyncOutcome.Resolve ? Tr("files.sync.keepUnresolved") : file.Action switch
        {
            "modified" => Tr("files.sync.unopenedEdit"), "exists" => Tr("common.localFileExists"), "opened" => Tr("common.checkedOut"),
            "draft" => Tr("files.sync.unsavedDraft"),
            "added" => Tr("common.added"), "deleted" => Tr("files.sync.removeLocal"), "refreshed" => Tr("files.sync.restore"), _ => Tr("files.sync.update"),
        };
        return $"{label}  ·  {Relative(ws, file.Path)}";
    }

    async Task<string> ShowSyncResultAsync(P4WorkspaceRecord ws, string title, IReadOnlyList<P4SyncEntry> result,
        CancellationToken token, string excluded, P4InterruptedSync? interrupted = null, string? interruption = null)
    {
        if (result.Count == 0 && interrupted == null) return excluded.Length == 0 ? Tr("files.sync.nothing", title) : Tr("files.sync.nothingExtra", title, excluded);
        var groups = new[] { (P4SyncOutcome.Updated, Tr("files.sync.updated")), (P4SyncOutcome.Protected, Tr("files.sync.protected")),
            (P4SyncOutcome.Resolve, Tr("files.unresolved")) }
            .Select(g => (Label: g.Item2, Files: result.Where(f => f.Outcome == g.Item1).OrderBy(f => f.Path, LocalPaths).ToArray()))
            .ToArray();
        var summary = string.Join(" · ", groups.Select(g => $"{g.Label} {g.Files.Length}")) + excluded;
        var followUp = P4FileReview.Button(Tr("files.sync.handleSelected"));
        var items = groups.Select(g => new TabItem
        {
            Header = $"{g.Label} ({g.Files.Length})",
            Content = g.Files.Length == 0 ? P4FileReview.Note(Tr("files.sync.noneOfKind")) : new ListBox
            {
                ItemsSource = g.Files,
                SelectionMode = SelectionMode.Single,
                ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<P4SyncEntry>((f, _) =>
                    P4FileReview.Note(f == null ? "" : DescribeSyncResult(ws, f))),
            },
        }).ToList();
        if (interrupted != null)
        {
            summary += Tr("files.sync.interruptedSummary", interrupted.Unconfirmed.Length, interrupted.Remaining.Length);
            TabItem Tab(string label, P4SyncFile[] files) => new()
            {
                Header = $"{label} ({files.Length})",
                Content = new ListBox { ItemsSource = files.Select(f => Relative(ws, f.Path)).ToArray() },
            };
            items.Add(Tab(Tr("files.sync.unconfirmed"), interrupted.Unconfirmed));
            items.Add(Tab(Tr("files.sync.notStarted"), interrupted.Remaining));
        }
        var tabs = new TabControl { ItemsSource = items };
        tabs.SelectedIndex = interrupted != null ? interrupted.Unconfirmed.Length > 0 ? 3 : 4 :
            groups[1].Files.Length > 0 ? 1 : groups[2].Files.Length > 0 ? 2 : 0;
        var close = P4FileReview.Button(Tr("common.close"), true);
        var panel = new Grid { RowDefinitions = new("Auto,*,Auto"), RowSpacing = 10, Margin = new Thickness(18) };
        Grid.SetRow(tabs, 1);
        var buttons = P4FileReview.Line(followUp, close);
        Grid.SetRow(buttons, 2);
        buttons.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        var detail = interruption == null ? summary : $"{interruption}\n{summary}";
        if (interrupted?.Unconfirmed.Length > 0)
            detail += Tr("files.sync.unconfirmedHint");
        panel.Children.Add(P4FileReview.Note(detail));
        panel.Children.Add(tabs);
        panel.Children.Add(buttons);
        var dialog = P4FileReview.Dialog(Tr("files.sync.resultTitle", title), panel, 840, 490);
        P4SyncEntry? Selection() => (tabs.SelectedItem as TabItem)?.Content is ListBox list ? list.SelectedItem as P4SyncEntry : null;
        void UpdateFollowUp()
        {
            var entry = Selection();
            followUp.IsVisible = tabs.SelectedIndex is 1 or 2;
            followUp.IsEnabled = entry?.Outcome is P4SyncOutcome.Protected or P4SyncOutcome.Resolve;
            followUp.Content = entry?.Outcome == P4SyncOutcome.Resolve ? Tr("files.sync.resolveSelected") : Tr("files.sync.locateProtected");
        }
        tabs.SelectionChanged += (_, _) => UpdateFollowUp();
        foreach (var item in items.Take(groups.Length))
            if (item.Content is ListBox list)
            {
                list.SelectionChanged += (_, _) => UpdateFollowUp();
                list.DoubleTapped += (_, e) => { if (P4ListMenu.IsRow(e)) Navigate(); };
            }
        void Navigate()
        {
            if (!followUp.IsEnabled || Selection() is not { } entry) return;
            syncFollowUp = entry;
            dialog.Close(true);
        }
        followUp.Click += (_, _) => Navigate();
        UpdateFollowUp();
        await P4FileReview.ShowAsync<bool>(Owner, dialog, close, token);
        var reason = interruption?.ReplaceLineEndings("\n").Split('\n', 2)[0].Trim();
        return string.IsNullOrEmpty(reason) ? $"{title} · {summary}" : $"{title} · {reason} · {summary}";
    }

    async Task<string> UpdateAndShowSyncAsync(P4WorkspaceRecord ws, string title, P4SyncPreview plan, CancellationToken token,
        string excluded, bool repair = false)
    {
        var journal = new P4SyncJournal();
        IReadOnlyList<P4SyncEntry> result;
        try { result = await UpdateFilesAsync(ws, plan, token, journal); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException ||
            error is OperationCanceledException && token.IsCancellationRequested)
        {
            if (disposed || workspace != ws || SyncViewLifetime.IsCancellationRequested) throw;
            var verified = new List<P4SyncEntry>();
            try
            {
                using var verify = CancellationTokenSource.CreateLinkedTokenSource(SyncViewLifetime);
                verify.CancelAfter(TimeSpan.FromSeconds(8));
                await VerifyInterruptedSyncAsync(ws, journal, verified, verify.Token);
            }
            catch (Exception probe) when (probe is IOException or OperationCanceledException or System.ComponentModel.Win32Exception)
            { /* Keep unverified paths visible; no writes are attempted. */ }
            if (disposed || workspace != ws || SyncViewLifetime.IsCancellationRequested) throw;
            var interrupted = journal.Report(plan, verified);
            var message = token.IsCancellationRequested ? Tr("files.sync.interrupted") : error.GetBaseException().Message;
            return await ShowSyncResultAsync(ws, title, interrupted.Confirmed, SyncViewLifetime, excluded, interrupted, message);
        }
        if (repair && result.All(f => f.Outcome == P4SyncOutcome.Updated))
            return Tr("files.repair.done", result.Count);
        if (plan.Files is [var target] && plan.Protected.Count == 0 && excluded.Length == 0 &&
            result is [{ Outcome: P4SyncOutcome.Updated }])
        {
            var action = target.Action == "deleted" ? Tr("files.sync.removedLocal") : Tr("files.sync.syncedTo", target.Revision);
            return $"{Path.GetFileName(target.Path)} · {action}";
        }
        return await ShowSyncResultAsync(ws, title, result, SyncViewLifetime, excluded);
    }

    async Task<IReadOnlyList<P4SyncEntry>> UpdateFilesAsync(P4WorkspaceRecord ws, P4SyncPreview plan, CancellationToken token,
        P4SyncJournal? journal = null)
    {
        var total = plan.Files.Count;
        var start = System.Diagnostics.Stopwatch.StartNew();
        long last = -200;
        var active = true;
        void Show(int index, string path)
        {
            if (disposed || workspace != ws || !active || token.IsCancellationRequested) return;
            Progress.IsIndeterminate = false;
            Progress.Maximum = total;
            Progress.Value = Math.Min(index, total);
            var status = path.Length == 0 ? Tr("files.sync.updating", index, total) : Tr("files.sync.updatingFile", index, total, Path.GetFileName(path));
            SetMessage(status);
            SyncStatus?.Invoke(status);
        }
        void Report(int index, string path)
        {
            var now = start.ElapsedMilliseconds;
            if (index < total && now - last < 120) return;
            last = now;
            Avalonia.Threading.Dispatcher.UIThread.Post(() => Show(index, path));
        }
        Show(0, "");
        try
        {
            return await Task.Run(() => SyncLocalAsync(ws, plan, token, Report, journal), token);
        }
        finally
        {
            active = false;
            Progress.Value = 0;
            Progress.IsIndeterminate = true;
            SyncStatus?.Invoke(null);
        }
    }

    internal static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.##} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.##} MB",
        >= 1024 => $"{bytes / 1024d:0.##} KB",
        _ => $"{bytes} B",
    };

    void OnCheckout(object? sender, RoutedEventArgs e) => OpenFiles(false);
    void OnAdd(object? sender, RoutedEventArgs e) => OpenFiles(true);

    void OpenFiles(bool add, P4LocalFile[]? selection = null, bool chooseTarget = false)
    {
        if (selection == null && !(add ? AddButton : CheckoutButton).IsEnabled) return;
        var selected = selection ?? Selected();
        var target = TargetNumber;
        var verb = add ? Tr("files.add") : Tr("files.checkout");
        _ = RunAsync(add ? Tr("files.add.checking") : Tr("files.checkout.checking"), async (ws, token) =>
        {
            var recursive = selected.Any(f => f.IsFolder);
            var scope = recursive ? await CheckoutCandidatesAsync(ws, selected, token) : selected;
            var files = scope.Where(f => add ? f.CanAdd : f.CanEdit).ToArray();
            if (files.Length == 0) throw new IOException(Tr("files.checkout.none"));
            var stale = files.Count(f => f.Have < f.Head);
            var shared = files.Count(f => f.Others.Length != 0 || f.SubmitLock.Length != 0);
            var update = new CheckBox { Content = Tr("files.checkout.getLatestFirst"), IsChecked = true };
            TargetPicker? picker = null;
            if (add || chooseTarget || recursive || files.Length > 1 || stale > 0 || shared > 0)
            {
                var note = scope.Length > files.Length ? Tr("files.checkout.skipped", scope.Length - files.Length) : "";
                if (shared > 0) note += Tr("files.checkout.shared", shared);
                if (stale > 0) note += Tr("files.checkout.stale", stale);
                if (!add && files.Any(f => f.Exclusive)) note += Tr("files.checkout.exclusiveHint");
                picker = new TargetPicker(this);
                if (stale > 0) picker.Children.Add(update);
                var review = await P4FileReview.ChooseAsync(Owner, verb, add ? Tr("files.add.choose", files.Length) : Tr("files.checkout.choose", files.Length),
                    note.Length == 0 ? Tr("files.open.checkedOnly") : note, files, f =>
                    $"{Relative(ws, f.Path)}  {(f.Have > 0 ? $"#{f.Have} / #{f.Head}" : "")}  {new LocalFileRow(f, "", true).Occupied}",
                    token, picker, blocked: f => !add && f.Exclusive, uncheck: (Tr("files.checkout.excludeExclusive"), Tr("files.exclusive")),
                    validate: picker.Validate);
                if (review == null) return null;
                files = review.Files;
            }
            EnsureSaved(files.Select(f => f.Path));
            if (stale > 0 && update.IsChecked == true && files.Any(f => f.Have < f.Head))
            {
                var old = files.Where(f => f.Have < f.Head).ToArray();
                var plan = await PreviewLocalSyncAsync(ws, old, null, token);
                if (plan.Protected.Count > 0 || plan.Files.Any(f => f.Action == "deleted" || f.Opened != null))
                    throw new IOException(Tr("files.checkout.stoppedSync"));
                var result = await UpdateFilesAsync(ws, plan, token);
                if (result.Any(f => f.Outcome != P4SyncOutcome.Updated))
                    throw new IOException(Tr("files.checkout.protected"));
                var fresh = await FileStatusAsync(ws, files.Select(f => f.Depot).ToArray(), token);
                if (fresh.Length != files.Length) throw new IOException(Tr("files.checkout.stateChanged"));
                files = fresh;
            }
            if (picker != null) target = await picker.ResolveAsync(ws, token);
            EnsureSaved(files.Select(f => f.Path));
            await OpenLocalFilesAsync(ws, files, target, add, token, allowOlder: stale > 0 && update.IsChecked != true);
            targetAfterRefresh = target;
            return add ? Tr("files.add.done", files.Length, Label(target)) : Tr("files.checkout.done", files.Length, Label(target));
        });
    }

    void OnRepair(object? sender, RoutedEventArgs e)
    {
        if (!RepairButton.IsEnabled) return;
        var selected = Selected();
        RepairMissing(selected.Length == 0 ? [new(folder, true, Directory.Exists(folder))] : selected);
    }

    void RepairMissing(P4LocalFile[] selection)
    {
        _ = RunAsync(Tr("files.repair.searching"), async (ws, token) =>
        {
            var plan = await PreviewMissingAsync(ws, selection, token);
            if (plan.Files.Count == 0)
            {
                SetMessage(Tr("files.repair.none"));
                return null;
            }
            var review = await P4FileReview.ChooseAsync(Owner, Tr("files.repair.title"), Tr("files.repair.summary", plan.Files.Count),
                Tr("files.repair.detail"),
                plan.Files, f => $"#{f.Revision}   {Relative(ws, f.Path)}", token, applyLabel: Tr("files.repair.apply"));
            if (review == null) return null;
            EnsureSaved(review.Files.Select(f => f.Path));
            SetMessage(Tr("files.repair.working"));
            return await UpdateAndShowSyncAsync(ws, Tr("files.repair.title"), plan with { Files = review.Files }, token, "", repair: true);
        });
    }

    void OnReconcile(object? sender, RoutedEventArgs e)
    {
        if (!ReconcileButton.IsEnabled) return;
        var scope = Selected();
        Reconcile(scope.Length == 0 ? [new(folder, true, true)] : scope);
    }

    void SetSubmitLock(bool take)
    {
        _ = ChangeLockAsync(take);
    }

    internal Task<string?> ChangeLockAsync(bool take, PendingFileItem[]? pending = null)
    {
        var selected = pending == null ? Selected() : [];
        return RunAsync(Tr("files.lock.updating"), async (ws, token) =>
        {
            var files = pending == null ? selected : await PendingSelectionAsync(ws, pending, token);
            if (files.Length == 0) return null;
            await SetSubmitLockAsync(ws, files, take, token);
            return take ? Tr("files.lock.taken") : Tr("files.lock.released");
        });
    }

    internal P4ChangelistSource? PreviewSource { get; set; }

    void OnRevert(object? sender, RoutedEventArgs e) => _ = RevertAsync(false);

    internal Task<string?> RevertAsync(bool unchangedOnly, PendingFileItem[]? pending = null, P4LocalFile[]? scope = null)
    {
        var selected = scope ?? (pending == null ? Selected() : []);
        if (scope == null && pending == null && (!RevertButton.IsEnabled || selected.Length == 0)) return Task.FromResult<string?>(null);
        string? restoredPath = null;
        var reverted = unchangedOnly && pending != null ? new HashSet<string>(StringComparer.Ordinal) : null;
        return RunAsync(Tr("common.checkingRevert"), async (ws, token) =>
        {
            var files = pending == null && selected.Any(f => f.IsFolder)
                ? await OpenedInScopeAsync(ws, selected, token)
                : await PendingSelectionAsync(ws, pending ?? selected.Select(f => f.Pending).ToArray(), token);
            files = unchangedOnly ? files.Where(f => f.Action == "edit").ToArray() : await IncludeMovedFilesAsync(ws, files, token);
            if (files.Length == 0) { SetMessage(Tr("files.revert.none")); return null; }
            var review = await P4FileReview.ChooseRevertAsync(Owner, ws, files, unchangedOnly, PreviewSource, token);
            if (review == null) return unchangedOnly ? Tr("files.revert.noUnchanged") : null;
            EnsureSaved(review.Files.Select(f => f.Path));
            if (review.KeepEdits)
            {
                restoredPath = await UndoMoveAsync(ws, review.Files, token);
                return Tr("files.revert.restoredMove", Relative(ws, restoredPath), Label(review.Files[0].Change));
            }
            var count = await RevertLocalFilesAsync(ws, review.Files, unchangedOnly, token, review.GetLatest, review.Reopen, reverted);
            return review.GetLatest && review.Reopen ? Tr("files.revert.doneSyncedReopened", count) :
                review.GetLatest ? Tr("files.revert.doneSynced", count) :
                review.Reopen ? Tr("files.revert.doneReopened", count) :
                Tr("files.revert.donePlain", count);
        }, () => restoredPath, reverted);
    }

    internal Task<string?> RestoreSummaryEditAsync(P4SummaryEdit edit, Action<P4SummaryEdit> save) =>
        RunAsync(Tr("files.revert.checkingDiff"), async (ws, token) =>
        {
            if (ws != edit.Workspace) throw new IOException(Tr("files.revert.workspaceDiff"));
            EnsureSaved([edit.Path]);
            var block = edit.Block;
            var range = block.NewCount == 0 ? Tr("files.revert.restoreDeleted", block.OldCount) :
                block.NewCount == 1 ? Tr("files.revert.line", block.NewStart + 1) :
                Tr("files.revert.lines", block.NewStart + 1, block.NewStart + block.NewCount);
            var preview = new TextBox
            {
                Text = edit.Preview, IsReadOnly = true, AcceptsReturn = true, VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Top,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            };
            var cancel = P4FileReview.Button(Tr("common.cancel"));
            var confirm = P4FileReview.Button(Tr("files.revert.block"), true);
            var path = P4FileReview.Note($"{range} · {Relative(ws, edit.Path)}");
            path.MaxLines = 2;
            path.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
            ToolTip.SetTip(path, path.Text);
            var panel = new Grid
            {
                RowDefinitions = new("Auto,Auto,*,Auto"), RowSpacing = 10, Margin = new Avalonia.Thickness(18),
                Children =
                {
                    path, P4FileReview.Note(Tr("files.revert.blockHint", Label(edit.File.ChangeNumber))),
                    preview, P4FileReview.Line(cancel, confirm),
                },
            };
            for (var i = 1; i < panel.Children.Count; i++) Grid.SetRow(panel.Children[i], i);
            var dialog = P4FileReview.Dialog(Tr("files.revert.block"), panel, 670, 390);
            confirm.Click += (_, _) => dialog.Close(true);
            if (!await P4FileReview.ShowAsync<bool>(Owner, dialog, cancel, token)) return null;
            await VerifySummaryEditAsync(ws, edit.File, edit.Path, token);
            EnsureSaved([edit.Path]);
            await Task.Run(() => save(edit), token);
            return Tr("files.revert.blockDone", range);
        });

    void EnsureSaved(IEnumerable<string> files) => P4FileReview.EnsureSaved(files, Drafts?.Invoke());

    internal async Task<string?> RunAsync(string status, Func<P4WorkspaceRecord, CancellationToken, Task<string?>> action,
        Func<string?>? locateAfter = null, HashSet<string>? reverted = null)
    {
        if (disposed || Busy || reading != null || workspace is not { } ws) return Tr("files.busy");
        using var request = new CancellationTokenSource();
        syncFollowUp = null;
        operation = request;
        BusyChanged?.Invoke(true);
        UpdateCommands();
        SetMessage(status);
        string? result = null;
        bool failed = false;
        try { result = await action(ws, request.Token); }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            failed = true;
            result = Tr("files.canceledKeep");
        }
        catch (Exception e)
        {
            failed = true;
            result = e.GetBaseException().Message;
        }
        finally
        {
            if (!disposed && workspace == ws && result != null)
            {
                if (IsVisible)
                {
                    if (!failed && locateAfter?.Invoke() is { } location)
                        await NavigateAsync(Path.GetDirectoryName(location)!, focus: location);
                    else await NavigateAsync(folder, query);
                }
                if (!disposed && Edited != null)
                {
                    if (failed || reverted == null || ApplyRevertedEdits?.Invoke(ws, reverted) != true)
                        await Edited();
                }
            }
            operation = null;
            if (!disposed)
            {
                BusyChanged?.Invoke(false);
                UpdateCommands();
                if (workspace == ws && result != null) SetMessage(result, failed);
                if (workspace == ws && syncFollowUp is { } followUp)
                {
                    syncFollowUp = null;
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => SyncFollowUpRequested?.Invoke(ws, followUp));
                }
            }
        }
        if (result == null && Message.Text == status) SetMessage(Tr("files.canceled"));
        return result ?? Message.Text;
    }

    internal Func<Window?>? WorkspaceWindow { get; set; }
    Window Owner => TopLevel.GetTopLevel(this) as Window ?? WorkspaceWindow?.Invoke()
        ?? throw new InvalidOperationException(Tr("files.dialogFailed"));

    static string Label(int number) => number == 0 ? "default" : $"CL {number}";

    static string Relative(P4WorkspaceRecord ws, string path) => Path.GetRelativePath(ws.Root, path);

    internal static string DescribeOpen(P4WorkspaceRecord ws, P4LocalFile file)
    {
        var action = file.Action switch
        {
            "edit" => Tr("common.edited"), "delete" => Tr("common.deleted"), "add" => Tr("common.added"), "integrate" => Tr("common.integrated"),
            "move/delete" => Tr("common.oldName"), "move/add" => Tr("common.newName"), _ => file.Action,
        };
        var version = file.Have > 0 ? $"  #{file.Have}" : "";
        var flag = file.SubmitIssue.Length > 0 ? $"  ·  {file.SubmitIssue}" : "";
        return $"{action}  {Relative(ws, file.Path)}{version}  ·  {Label(file.Change)}{flag}";
    }
}
