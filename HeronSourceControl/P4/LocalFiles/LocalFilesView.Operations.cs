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
        _ = RunAsync("正在预览拉新范围…", (ws, token) => SyncAsync(ws, files, null, token));
    }

    internal Task<string?> GetRevisionAsync(P4WorkspaceRecord ws, P4AssetRevision version)
    {
        if (workspace != ws) return Task.FromResult<string?>("工作区已切换，请重新选择文件。");
        return RunAsync("正在检查指定版本…", (current, token) => FetchRevisionAsync(current, version, token));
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
        if (workspace != ws) return Task.FromResult<string?>("工作区已切换，请重新选择文件。");
        if (latest && beforeChange || selection.Length == 0 || selection.Any(r => r.Change <= 0 ||
            r.Change != selection[0].Change || r.IsPurged || !IsHistoryPath(r.Version.DepotPath) ||
            r.Version.Revision <= 0 || r.Version.ShelvedChange != 0))
            return Task.FromResult<string?>("请选择同一次提交中仍可读取的文件。");
        if (latest && selection.Length == 1) return GetHistoryLatestAsync(ws, selection[0].Version);
        if (!latest && !beforeChange && selection is [{ IsAbsent: false } single]) return GetRevisionAsync(ws, single.Version);
        return GetSubmittedPathsAsync(ws, selection.Select(r => r.Version.DepotPath),
            latest ? null : selection[0].Change, beforeChange);
    }

    internal Task<string?> GetSubmittedPathsAsync(P4WorkspaceRecord ws, IEnumerable<string> depots, int? change,
        bool beforeChange)
    {
        if (workspace != ws) return Task.FromResult<string?>("工作区已切换，请重新选择文件。");
        var paths = depots.ToHashSet(StringComparer.Ordinal);
        if (paths.Count == 0 || paths.Any(path => !IsHistoryPath(path)) || change is <= 0 || beforeChange && change == null)
            return Task.FromResult<string?>("请重新选择提交和文件。");
        return RunAsync("正在检查所选文件…", async (current, token) =>
        {
            var files = await FileStatusAsync(current, paths.ToArray(), token);
            if (files.Length != paths.Count || !paths.SetEquals(files.Select(f => f.Depot)))
                throw new IOException("所选文件包含这个工作区未映射的路径，请重新选择。");
            return await SyncAsync(current, files, null, token, change, change != null,
                beforeChange: beforeChange);
        });
    }

    async Task<string?> SyncAsync(P4WorkspaceRecord ws, P4LocalFile[] files, int? revision, CancellationToken token,
        int? change = null, bool onlyChange = false, int skippedOpened = 0, DateTime? at = null, bool beforeChange = false)
    {
        var excluded = skippedOpened > 0 ? $" · {skippedOpened} 个其他签出文件未参与拉新" : "";
        if (revision == null && change == null && at == null)
        {
            // An older CL can contain paths that no longer exist at Head. Never sync an empty scope.
            static bool AlreadyRemoved(P4LocalFile file) =>
                !file.IsFolder && !file.Open && file.Deleted && file.Have == 0 && file.Depot.Length != 0;
            var removedAtHead = files.Count(AlreadyRemoved);
            if (removedAtHead > 0)
            {
                var note = $"跳过 {removedAtHead} 个已从仓库删除且本地未同步的文件，保留本地同名文件";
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
        var skipped = plan.Protected.Count > 0 ? $" · 保护并跳过 {plan.Protected.Count} 个文件" : "";
        var title = at != null ? FormattableString.Invariant($"同步到 {at:yyyy-MM-dd HH:mm:ss}") :
            beforeChange ? $"取 CL {change} 提交前的版本" :
            change != null ? onlyChange ? $"仅取 CL {change} 的改动" : $"同步到 CL {change}" :
            revision != null ? $"获取版本 #{revision}" : "拉新";
        if (plan.Files.Count == 0)
        {
            if (plan.Protected.Count == 0) return $"{title} · 没有文件需要更新" + excluded;
            return await ShowSyncResultAsync(ws, title, plan.Protected, token, excluded);
        }
        var detail = at != null ? "按服务器时间取回勾选的版本。晚于该时间新增的文件会从本地移除，请核对移除项。" :
            beforeChange ? "只把这次改动涉及的文件退回各自的前一版。这次新增的文件会从本地移除。拉新可恢复，其他人不受影响。" :
            change != null ? onlyChange ? "只更新此次提交涉及的文件。其他文件保持现状。" :
            "把所选范围同步到这次提交时的状态。晚于它新增的文件会从本地移除。" :
            revision != null ? "只替换本地工作区内的文件。拉新可回到最新版本。" :
            "仅更新勾选的文件。已签出的稿子会保留本地内容，拉新后需解决差异。";
        var removed = plan.Files.Count(f => f.Action == "deleted");
        var summary = $"{plan.Files.Count} 个文件 · {FormatSize(plan.Files.Sum(f => f.Bytes))}" +
            (removed > 0 ? $" · 预览含 {removed} 个移除项" : "") + skipped + excluded;
        static string ActionLabel(P4SyncFile f) => f.Action switch
        {
            "added" => "新增", "deleted" => "移除本地", "restore" => "补回",
            "resolve" => "保留本地稿，待合并", _ => "更新",
        };
        string Describe(P4SyncFile f)
        {
            var versions = f.Action == "deleted" ? $"#{f.Revision} → 无本地文件" :
                f.Action == "restore" || f.ExistedAtPreview == false ? $"本地缺失 → #{f.Revision}" :
                f.Have > 0 && f.Have != f.Revision ? $"#{f.Have} → #{f.Revision}" : $"#{f.Revision}";
            var size = f.Bytes > 0 ? $"   ·   {FormatSize(f.Bytes)}" : "";
            return $"{ActionLabel(f)}   {versions}   {Relative(ws, f.Path)}{size}";
        }
        Control? protectedList = plan.Protected.Count == 0 ? null : new Expander
        {
            Header = $"保护以下本地文件，暂不更新 ({plan.Protected.Count})",
            IsExpanded = true,
            Content = new ListBox { ItemsSource = plan.Protected.Select(f => DescribeSyncResult(ws, f)).ToArray(), MaxHeight = 100,
                ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<string>((s, _) => P4FileReview.Note(s ?? "")) },
        };
        var review = await P4FileReview.ChooseAsync(Owner, title, summary, detail, plan.Files, Describe, token, protectedList,
            blocked: f => f.Action == "deleted", uncheck: ("排除移除项", "将移除"),
            category: plan.Files.Select(f => f.Action).Distinct().Skip(1).Any() ? ActionLabel : null,
            byteSize: plan.Files.Any(f => f.Bytes > 0) ? f => f.Bytes : null,
            reviewTools: PreviewSource is not { } source ? null : new(null, null, (owner, rows, index, ct) =>
                P4FileReview.PreviewAsync(owner, "同步前查看差异", rows.Length, index,
                    (view, i) => view.ShowSyncTarget(source, ws, rows[i][0]), ct)));
        if (review == null) return null;
        EnsureSaved(review.Files.Select(f => f.Path));
        return await UpdateAndShowSyncAsync(ws, title, plan with { Files = review.Files }, token, excluded);
    }

    static string DescribeSyncResult(P4WorkspaceRecord ws, P4SyncEntry file)
    {
        var label = file.Outcome == P4SyncOutcome.Resolve ? "保留本地稿，待解决" : file.Action switch
        {
            "modified" => "未签出的本地改动", "exists" => "本地已有同名文件", "opened" => "已签出",
            "draft" => "应用中有未保存的编辑",
            "added" => "新增", "deleted" => "移除本地", "refreshed" => "补回", _ => "更新",
        };
        return $"{label}  ·  {Relative(ws, file.Path)}";
    }

    async Task<string> ShowSyncResultAsync(P4WorkspaceRecord ws, string title, IReadOnlyList<P4SyncEntry> result,
        CancellationToken token, string excluded, P4InterruptedSync? interrupted = null, string? interruption = null)
    {
        if (result.Count == 0 && interrupted == null) return $"{title} · 没有文件需要更新" + excluded;
        var groups = new[] { (P4SyncOutcome.Updated, "已更新"), (P4SyncOutcome.Protected, "保护并跳过"),
            (P4SyncOutcome.Resolve, "待解决") }
            .Select(g => (Label: g.Item2, Files: result.Where(f => f.Outcome == g.Item1).OrderBy(f => f.Path, LocalPaths).ToArray()))
            .ToArray();
        var summary = string.Join(" · ", groups.Select(g => $"{g.Label} {g.Files.Length}")) + excluded;
        var followUp = P4FileReview.Button("处理所选文件");
        var items = groups.Select(g => new TabItem
        {
            Header = $"{g.Label} ({g.Files.Length})",
            Content = g.Files.Length == 0 ? P4FileReview.Note("没有此类文件。") : new ListBox
            {
                ItemsSource = g.Files,
                SelectionMode = SelectionMode.Single,
                ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<P4SyncEntry>((f, _) =>
                    P4FileReview.Note(f == null ? "" : DescribeSyncResult(ws, f))),
            },
        }).ToList();
        if (interrupted != null)
        {
            summary += $" · 中断批待复验 {interrupted.Unconfirmed.Length} · 未开始 {interrupted.Remaining.Length}";
            TabItem Tab(string label, P4SyncFile[] files) => new()
            {
                Header = $"{label} ({files.Length})",
                Content = new ListBox { ItemsSource = files.Select(f => Relative(ws, f.Path)).ToArray() },
            };
            items.Add(Tab("中断批待复验", interrupted.Unconfirmed));
            items.Add(Tab("未开始", interrupted.Remaining));
        }
        var tabs = new TabControl { ItemsSource = items };
        tabs.SelectedIndex = interrupted != null ? interrupted.Unconfirmed.Length > 0 ? 3 : 4 :
            groups[1].Files.Length > 0 ? 1 : groups[2].Files.Length > 0 ? 2 : 0;
        var close = P4FileReview.Button("关闭", true);
        var panel = new Grid { RowDefinitions = new("Auto,*,Auto"), RowSpacing = 10, Margin = new Thickness(18) };
        Grid.SetRow(tabs, 1);
        var buttons = P4FileReview.Line(followUp, close);
        Grid.SetRow(buttons, 2);
        buttons.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        var detail = interruption == null ? summary : $"{interruption}\n{summary}";
        if (interrupted?.Unconfirmed.Length > 0)
            detail += "\n待复验文件可能已写入，请刷新核对后再操作。";
        panel.Children.Add(P4FileReview.Note(detail));
        panel.Children.Add(tabs);
        panel.Children.Add(buttons);
        var dialog = P4FileReview.Dialog($"{title}结果", panel, 840, 490);
        P4SyncEntry? Selection() => (tabs.SelectedItem as TabItem)?.Content is ListBox list ? list.SelectedItem as P4SyncEntry : null;
        void UpdateFollowUp()
        {
            var entry = Selection();
            followUp.IsVisible = tabs.SelectedIndex is 1 or 2;
            followUp.IsEnabled = entry?.Outcome is P4SyncOutcome.Protected or P4SyncOutcome.Resolve;
            followUp.Content = entry?.Outcome == P4SyncOutcome.Resolve ? "核对并解决所选文件…" : "定位到受保护文件";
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
            var message = token.IsCancellationRequested ? "操作已中断，已写入的文件保留。" : error.GetBaseException().Message;
            return await ShowSyncResultAsync(ws, title, interrupted.Confirmed, SyncViewLifetime, excluded, interrupted, message);
        }
        if (repair && result.All(f => f.Outcome == P4SyncOutcome.Updated))
            return $"已补回 {result.Count} 个文件，恢复到上次同步的版本。需要最新版本时请再拉新。";
        if (plan.Files is [var target] && plan.Protected.Count == 0 && excluded.Length == 0 &&
            result is [{ Outcome: P4SyncOutcome.Updated }])
        {
            var action = target.Action == "deleted" ? "已从本地移除" : $"已同步到 #{target.Revision}";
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
            var status = $"正在更新 {index} / {total}" + (path.Length == 0 ? "" : $" · {Path.GetFileName(path)}");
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
        var verb = add ? "添加" : "签出";
        _ = RunAsync($"正在检查{verb}范围…", async (ws, token) =>
        {
            var recursive = selected.Any(f => f.IsFolder);
            var scope = recursive ? await CheckoutCandidatesAsync(ws, selected, token) : selected;
            var files = scope.Where(f => add ? f.CanAdd : f.CanEdit).ToArray();
            if (files.Length == 0) throw new IOException("所选目录没有可签出的文件。请检查独占、只读和签出状态。");
            var stale = files.Count(f => f.Have < f.Head);
            var shared = files.Count(f => f.Others.Length != 0 || f.SubmitLock.Length != 0);
            var update = new CheckBox { Content = "先拉到最新版再签出。取消勾选可直接编辑本地旧版。", IsChecked = true };
            TargetPicker? picker = null;
            if (add || chooseTarget || recursive || files.Length > 1 || stale > 0 || shared > 0)
            {
                var note = scope.Length > files.Length ? $"跳过 {scope.Length - files.Length} 个已签出、独占、只读或缺失的文件。" : "";
                if (shared > 0) note += $"有 {shared} 个文件其他人也在修改。普通锁只限制提交，可能需要合并。";
                if (stale > 0) note += $"有 {stale} 个文件落后于最新版本。";
                if (!add && files.Any(f => f.Exclusive)) note += "独占文件签出后，其他人无法签出。";
                picker = new TargetPicker(this);
                if (stale > 0) picker.Children.Add(update);
                var review = await P4FileReview.ChooseAsync(Owner, verb, $"选择要{verb}的文件 · {files.Length} 个",
                    note.Length == 0 ? "只处理勾选的文件。" : note, files, f =>
                    $"{Relative(ws, f.Path)}  {(f.Have > 0 ? $"#{f.Have} / #{f.Head}" : "")}  {new LocalFileRow(f, "", true).Occupied}",
                    token, picker, blocked: f => !add && f.Exclusive, uncheck: ("排除独占文件", "独占"),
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
                    throw new IOException("存在未签出修改或服务器删除，已停止拉新。保留本地稿可直接签出旧版。");
                var result = await UpdateFilesAsync(ws, plan, token);
                if (result.Any(f => f.Outcome != P4SyncOutcome.Updated))
                    throw new IOException("有文件受保护或待解决，未继续签出，请核对本地稿。");
                var fresh = await FileStatusAsync(ws, files.Select(f => f.Depot).ToArray(), token);
                if (fresh.Length != files.Length) throw new IOException("拉新后文件状态有变化，请重新签出。");
                files = fresh;
            }
            if (picker != null) target = await picker.ResolveAsync(ws, token);
            EnsureSaved(files.Select(f => f.Path));
            await OpenLocalFilesAsync(ws, files, target, add, token, allowOlder: stale > 0 && update.IsChecked != true);
            targetAfterRefresh = target;
            return $"已{verb} {files.Length} 个文件到 {Label(target)}。";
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
        _ = RunAsync("正在查找工作区中缺失的文件…", async (ws, token) =>
        {
            var plan = await PreviewMissingAsync(ws, selection, token);
            if (plan.Files.Count == 0)
            {
                SetMessage("所选范围没有缺失的已同步文件。");
                return null;
            }
            var review = await P4FileReview.ChooseAsync(Owner, "补回缺失文件", $"恢复到上次同步的版本 · {plan.Files.Count} 个文件",
                "只补回勾选的缺失文件。已有文件、本地新增和签出稿都保留。如果已在别处改名，请取消并登记离线改动。",
                plan.Files, f => $"#{f.Revision}   {Relative(ws, f.Path)}", token, applyLabel: "补回所选");
            if (review == null) return null;
            EnsureSaved(review.Files.Select(f => f.Path));
            SetMessage("正在补回缺失文件…");
            return await UpdateAndShowSyncAsync(ws, "补回缺失文件", plan with { Files = review.Files }, token, "", repair: true);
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
        return RunAsync("正在更新提交锁…", async (ws, token) =>
        {
            var files = pending == null ? selected : await PendingSelectionAsync(ws, pending, token);
            if (files.Length == 0) return null;
            await SetSubmitLockAsync(ws, files, take, token);
            return take ? "已锁定提交，其他人仍可签出普通文件。" : "已释放提交锁，文件仍处于签出状态。";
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
        return RunAsync("正在检查还原范围…", async (ws, token) =>
        {
            var files = pending == null && selected.Any(f => f.IsFolder)
                ? await OpenedInScopeAsync(ws, selected, token)
                : await PendingSelectionAsync(ws, pending ?? selected.Select(f => f.Pending).ToArray(), token);
            files = unchangedOnly ? files.Where(f => f.Action == "edit").ToArray() : await IncludeMovedFilesAsync(ws, files, token);
            if (files.Length == 0) { SetMessage("没有可以还原的文件。"); return null; }
            var review = await P4FileReview.ChooseRevertAsync(Owner, ws, files, unchangedOnly, PreviewSource, token);
            if (review == null) return unchangedOnly ? "所选文件中没有未修改的签出。" : null;
            EnsureSaved(review.Files.Select(f => f.Path));
            if (review.KeepEdits)
            {
                restoredPath = await UndoMoveAsync(ws, review.Files, token);
                return $"已恢复 {Relative(ws, restoredPath)}，保留本地修改及 {Label(review.Files[0].Change)} 的签出。";
            }
            var count = await RevertLocalFilesAsync(ws, review.Files, unchangedOnly, token, review.GetLatest, review.Reopen, reverted);
            return $"已还原 {count} 个文件" + (review.GetLatest ? "，已拉新" : "") +
                (review.Reopen ? "，已重新签出" : "") + "。";
        }, () => restoredPath, reverted);
    }

    internal Task<string?> RestoreSummaryEditAsync(P4SummaryEdit edit, Action<P4SummaryEdit> save) =>
        RunAsync("正在核对本地差异…", async (ws, token) =>
        {
            if (ws != edit.Workspace) throw new IOException("工作区已切换，请重新查看差异。");
            EnsureSaved([edit.Path]);
            var block = edit.Block;
            var range = block.NewCount == 0 ? $"恢复被删除的 {block.OldCount} 行" :
                block.NewCount == 1 ? $"还原本地第 {block.NewStart + 1} 行" :
                $"还原本地第 {block.NewStart + 1} 至 {block.NewStart + block.NewCount} 行";
            var preview = new TextBox
            {
                Text = edit.Preview, IsReadOnly = true, AcceptsReturn = true, VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Top,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            };
            var cancel = P4FileReview.Button("取消");
            var confirm = P4FileReview.Button("还原此段", true);
            var path = P4FileReview.Note($"{range} · {Relative(ws, edit.Path)}");
            path.MaxLines = 2;
            path.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
            ToolTip.SetTip(path, path.Text);
            var panel = new Grid
            {
                RowDefinitions = new("Auto,Auto,*,Auto"), RowSpacing = 10, Margin = new Avalonia.Thickness(18),
                Children =
                {
                    path, P4FileReview.Note($"恢复 − 行，撤销 + 行。只写回这一段，保留其他改动和 {Label(edit.File.ChangeNumber)} 的签出。"),
                    preview, P4FileReview.Line(cancel, confirm),
                },
            };
            for (var i = 1; i < panel.Children.Count; i++) Grid.SetRow(panel.Children[i], i);
            var dialog = P4FileReview.Dialog("还原此段", panel, 670, 390);
            confirm.Click += (_, _) => dialog.Close(true);
            if (!await P4FileReview.ShowAsync<bool>(Owner, dialog, cancel, token)) return null;
            await VerifySummaryEditAsync(ws, edit.File, edit.Path, token);
            EnsureSaved([edit.Path]);
            await Task.Run(() => save(edit), token);
            return $"已{range} · 保留签出和其他改动。";
        });

    void EnsureSaved(IEnumerable<string> files) => P4FileReview.EnsureSaved(files, Drafts?.Invoke());

    internal async Task<string?> RunAsync(string status, Func<P4WorkspaceRecord, CancellationToken, Task<string?>> action,
        Func<string?>? locateAfter = null, HashSet<string>? reverted = null)
    {
        if (disposed || Busy || reading != null || workspace is not { } ws) return "工作区正忙，请稍后重试。";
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
            result = "操作已取消。已处理的文件会保留当前状态。";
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
        if (result == null && Message.Text == status) SetMessage("已取消，未执行操作。");
        return result ?? Message.Text;
    }

    internal Func<Window?>? WorkspaceWindow { get; set; }
    Window Owner => TopLevel.GetTopLevel(this) as Window ?? WorkspaceWindow?.Invoke()
        ?? throw new InvalidOperationException("无法打开确认窗口。");

    static string Label(int number) => number == 0 ? "default" : $"CL {number}";

    static string Relative(P4WorkspaceRecord ws, string path) => Path.GetRelativePath(ws.Root, path);

    internal static string DescribeOpen(P4WorkspaceRecord ws, P4LocalFile file)
    {
        var action = file.Action switch
        {
            "edit" => "编辑", "delete" => "删除", "add" => "新增", "integrate" => "合入",
            "move/delete" => "原名", "move/add" => "新名", _ => file.Action,
        };
        var version = file.Have > 0 ? $"  #{file.Have}" : "";
        var flag = file.SubmitIssue.Length > 0 ? $"  ·  {file.SubmitIssue}" : "";
        return $"{action}  {Relative(ws, file.Path)}{version}  ·  {Label(file.Change)}{flag}";
    }
}
