namespace GitDeck.Desktop;

internal sealed partial class WorkspaceView
{
    sealed class Listener(Action<ReviewEvent> handler) : ReviewListener
    {
        public void OnEvent(ReviewEvent @event) => Dispatcher.UIThread.Post(() => handler(@event));
    }
    AiTask? reviewTask, messageTask;
    ReviewResult? result;
    ReviewScope? scope;
    Root? reviewed;
    string? reviewedHead, reviewError;
    readonly HashSet<ReviewFinding> applied = [];
    readonly StackPanel findings = Stack(10);
    readonly TextBlock usage = Label("", Dim, 11);
    readonly SelectableTextBlock activityLog = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Dim };
    TaskCompletionSource<ReviewResult?>? completion;
    int reviewGeneration;

    void ShowAI(bool show)
    {
        main.ColumnDefinitions[4].MinWidth = show ? 240 : 0;
        main.ColumnDefinitions[4].Width = new(show ? rightWidth : 0);
        right.IsVisible = rightSplitter.IsVisible = show;
        FitSidebars();
        HighlightRail();
        if (!show || right.Child != null) return;
        var bar = Line(2, Tool(IconId.Sparkles, Tr("ai.action.reviewLocal"), ReviewLocal),
            Tool(IconId.Refresh, Tr("ai.action.rerun"), async () =>
            {
                if (scope != null && reviewed != null && Roots.Contains(reviewed)) await Review(reviewed, scope);
            }),
            Tool(IconId.Stop, Tr("ai.action.stop"), StopReview),
            Tool(IconId.ClearAll, Tr("ai.action.clear"), () =>
            {
                StopReview();
                result = null;
                findings.Children.Clear();
                activityLog.Text = "";
                usage.Text = "";
                MarkFindings();
            }),
            Tool(IconId.Gear, Tr("ai.action.settings"), () => host.PreferencesAI()),
            Tool(IconId.Close, T("隐藏", "Hide"), () => ShowAI(false)));
        if (scope == null) findings.Children.Add(Wrap(Tr("ai.empty"), Dim));
        right.Child = Card(Rows("Auto,*,Auto", Bar(Columns("*,Auto", Label(Tr("toolwindow.aiReview"), Ink, 13, true), bar)),
            Scroll(Pad(Stack(10, findings, activityLog), 12, 10)), Pad(usage)));
    }

    async Task<(AiProviderConfig Config, string Key)?> PrepareHTTP(Root root)
    {
        if (AISettings.Current() is not { } provider)
        {
            if (await Forms.Confirm(host, Tr("ai.notConfigured.title"), Tr("ai.notConfigured.message"), Tr("ai.notConfigured.open")))
                await host.PreferencesAI();
            return null;
        }
        var config = provider.Config;
        if (!AISettings.HasConsent(root.Folder, config))
        {
            string server = AISettings.Host(config.BaseUrl);
            if (!await Forms.Confirm(host, Tr("ai.consent.title", server), Tr("ai.consent.message", root.Name, server), Tr("ai.consent.allow"))) return null;
            AISettings.GrantConsent(root.Folder, config);
        }
        return provider;
    }
    async Task<AiCliConfig?> PrepareCLI(Root root)
    {
        var cli = AISettings.CLIConfig();
        var tool = await Task.Run(() => CoreApi.ResolveAiCli(cli.Id, cli.Executable));
        var identity = tool.Id + "@" + tool.Path + (cli.WritePermission ? ":write" : "");
        if (!AISettings.HasConsent(root.Folder, identity))
        {
            var prompt = Tr("ai.consent.cli.message", root.Name, tool.DisplayName) + "\n\n" + tool.Path;
            if (cli.WritePermission) prompt += "\n" + T("已允许 CLI 写入文件。", "File writes are allowed.");
            if (!await Forms.Confirm(host, Tr("ai.consent.cli.title", tool.DisplayName), prompt, Tr("ai.consent.allow"))) return null;
            AISettings.GrantConsent(root.Folder, identity);
        }
        return cli with { Executable = tool.Path };
    }

    async Task ReviewLocal()
    {
        var chosen = Included;
        var owners = chosen.Select(e => e.Root).Distinct().ToArray();
        var root = owners.Length > 1 ? await Forms.Pick(host, Tr("ai.pickRepository"), owners, r => r.Name) : owners.FirstOrDefault() ?? Target;
        if (root == null) return;
        if (root.State.Changes.Length == 0) { Notice(Tr("ai.nothingToReview")); return; }
        await Review(root, staging && chosen.Length > 0 ? new ReviewScope.StagedChanges()
            : new ReviewScope.LocalChanges(chosen.Where(e => e.Root == root).Select(e => e.Path).ToArray()));
    }
    async Task<ReviewResult?> Review(Root root, ReviewScope target)
    {
        ShowAI(true);
        if (completion != null) return null;
        AiCliConfig? cli = null;
        (AiProviderConfig Config, string Key)? http = null;
        if (AISettings.ReviewUsesCLI) cli = await PrepareCLI(root);
        else http = await PrepareHTTP(root);
        if (cli == null && http == null) return null;
        int generation = ++reviewGeneration;
        var ready = completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new ReviewOptions(AISettings.ReviewLanguage.PromptName(), [.. AISettings.SensitivePatterns], 0, 0);
        reviewed = root;
        reviewedHead = root.State.Branch.Oid;
        scope = target;
        result = null;
        reviewError = null;
        applied.Clear();
        findings.Children.Clear();
        MarkFindings();
        activityLog.Text = root.Name + "    ·    " + (cli?.Id ?? http?.Config.Model) + "\n";
        usage.Text = Tr("ai.status.running");
        var listener = new Listener(e =>
        {
            if (disposed || generation != reviewGeneration || ready.Task.IsCompleted) return;
            switch (e)
            {
                case ReviewEvent.Started s:
                    activityLog.Text += Tr("ai.activity.files", s.Files.Length) + "\n";
                    if (s.Excluded.Length != 0) activityLog.Text += Tr("ai.activity.excluded", string.Join(", ", s.Excluded)) + "\n";
                    if (s.Truncated) activityLog.Text += Tr("ai.activity.truncated") + "\n";
                    break;
                case ReviewEvent.Text t: activityLog.Text += t.TextValue; break;
                case ReviewEvent.ToolCall t: activityLog.Text += $"\n{t.Name}    {t.Detail}\n"; break;
                case ReviewEvent.Thinking t: usage.Text = Tr("ai.status.turn", t.Turn); break;
                case ReviewEvent.Usage u: usage.Text = Tr("ai.status.tokens", u.InputTokens, u.OutputTokens); break;
                case ReviewEvent.Failed f:
                    reviewError = L10n.Message(f.Error);
                    findings.Children.Add(Wrap(reviewError, Red));
                    usage.Text = Tr("ai.failed");
                    ready.TrySetResult(null);
                    break;
                case ReviewEvent.Finished f:
                    result = f.Result;
                    ShowReviewResult();
                    ready.TrySetResult(result);
                    break;
            }
            if (activityLog.Text?.Length > 40000) activityLog.Text = activityLog.Text[^32000..];
        });
        try
        {
            var handle = await Task.Run(() => cli != null
                ? root.Repo.StartAiCliReview(cli, target, options, listener)
                : root.Repo.StartAiReview(http!.Value.Config, http.Value.Key, target, options, listener));
            if (generation != reviewGeneration) { handle.Cancel(); handle.Dispose(); return null; }
            reviewTask = handle;
            return await ready.Task;
        }
        finally
        {
            reviewTask?.Dispose();
            reviewTask = null;
            completion = null;
        }
    }
    void StopReview()
    {
        if (completion == null) return;
        reviewGeneration++;
        reviewTask?.Cancel();
        completion.TrySetResult(null);
        usage.Text = Tr("ai.status.cancelled");
    }
    void StopAI() { StopReview(); messageTask?.Cancel(); }

    bool CanApply(ReviewFinding finding)
    {
        if (reviewed == null || result == null || !Roots.Contains(reviewed)) return false;
        if (result.Revision is not string revision) return true;
        var head = reviewed.State.Branch.Oid;
        return head != null && head == reviewedHead && (revision == "HEAD" || head.StartsWith(revision, StringComparison.Ordinal))
            && !reviewed.State.Changes.Any(f => f.Path == finding.File);
    }
    void ShowReviewResult()
    {
        if (result == null) return;
        findings.Children.Clear();
        findings.Children.Add(Wrap(result.Summary));
        if (result.Incomplete) findings.Children.Add(Wrap(Tr("ai.incomplete"), Yellow));
        foreach (var finding in result.Findings)
        {
            var color = finding.Severity switch { ReviewSeverity.Error => Red, ReviewSeverity.Warning => Yellow, _ => Jade };
            var buttons = Line(5, Btn(Tr("ai.finding.open"), () => OpenFinding(finding)));
            if (applied.Contains(finding)) buttons.Children.Add(Label(Tr("ai.finding.applied"), Green, 12));
            else if (finding.Suggestion != null && CanApply(finding))
                buttons.Children.Add(Btn(Tr("ai.finding.apply"), () => ApplySuggestion(finding)));
            var title = Wrap(finding.Title, color);
            title.FontWeight = FontWeight.SemiBold;
            var content = Pad(Stack(7, title, Wrap($"{finding.File}:{finding.Line}", Dim), Wrap(finding.Explanation), buttons), 10, 10, Chrome);
            content.Tag = finding;
            findings.Children.Add(content);
        }
        usage.Text = Tr("ai.status.tokens", result.InputTokens, result.OutputTokens);
        Notice(result.Findings.Length == 0 ? Tr("ai.done.none") : Tr("ai.done.some", result.Findings.Length));
        MarkFindings();
    }
    void MarkFindings()
    {
        foreach (var doc in openDocs)
        {
            if (doc.Code == null || doc.File == null) continue;
            doc.Code.Findings.Clear();
            if (doc.Owner == reviewed && result != null)
                foreach (var f in result.Findings.Where(f => f.File == doc.File && CanApply(f) && !applied.Contains(f)))
                    doc.Code.Findings[Math.Max(0, (int)f.Line - 1)] = f;
            doc.Code.Redraw();
        }
    }
    void ShowFinding(ReviewFinding finding)
    {
        ShowAI(true);
        Dispatcher.UIThread.Post(() => findings.Children.FirstOrDefault(x => Equals(x.Tag, finding))?.BringIntoView());
    }
    async Task OpenFinding(ReviewFinding f)
    {
        if (reviewed == null || !Roots.Contains(reviewed)) return;
        if (CanApply(f)) await OpenFile(reviewed, f.File, Math.Max(0, (int)f.Line - 1));
        else if (scope is ReviewScope.StagedChanges && result?.Revision is string tree)
        {
            var root = reviewed;
            var (before, after) = await Task.Run(() => (reviewedHead == null ? "" : root.Repo.FileAtRevision(reviewedHead, f.File),
                root.Repo.FileAtRevision(tree, f.File)));
            await OpenDiff(root, f.File, tree, ShortId(reviewedHead), T("评审时的暂存区", "Reviewed Index"), before ?? "", after ?? "");
        }
        else if (result?.Revision is string rev) await CommitDiff(reviewed, rev, rev + "^", new(f.File, null, ChangeKind.Modified));
    }

    async Task ApplySuggestion(ReviewFinding finding)
    {
        if (reviewed == null || finding.Suggestion is not { } change || !CanApply(finding)) return;
        var root = reviewed;
        var path = root.Resolve(finding.File);
        for (var part = new FileInfo(path) as FileSystemInfo; part != null && !Paths.Equals(part.FullName, root.Folder);
            part = part is FileInfo file ? file.Directory : ((DirectoryInfo)part).Parent)
        {
            if (part.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException(T("请手动处理链接指向的文件。", "Edit linked files manually."));
        }
        await OpenFile(root, finding.File, (int)finding.Line - 1);
        if (FindDoc(root, path) is not { Code: { } code } doc) return;
        string before = code.Text;
        var after = CoreApi.ApplyReviewSuggestion(before, finding.Line, change.Original, change.Replacement);
        if (after == null) { await Forms.Alert(host, Tr("ai.apply.notFound"), Tr("ai.apply.notFound.message")); return; }
        using var preview = new DiffView(finding.File, Tr("ai.apply.before"), Tr("ai.apply.after"), before, after,
            null, null, _ => Task.CompletedTask);
        await preview.Compute();
        if (!await Forms.Show(host, Tr("ai.apply.title", doc.Title), Rows("36,*", Label(finding.Title), preview),
            Tr("ai.apply.confirm"), 1050, 675)) return;
        if (code.Text != before) throw new InvalidOperationException(Tr("ai.apply.notFound.message"));
        bool save = !doc.Dirty;
        code.Editor.Document.Replace(0, before.Length, after);
        if (save && !await Save(doc)) return;
        applied.Add(finding);
        ShowReviewResult();
    }
    async Task<bool> PreCommitReview(Root root, string[] paths, bool fromIndex)
    {
        var answer = await Review(root, fromIndex ? new ReviewScope.StagedChanges() : new ReviewScope.LocalChanges(paths));
        if (answer == null)
            return reviewError != null && await Forms.Confirm(host, Tr("ai.precommit.failed"), reviewError, Tr("ai.precommit.commitAnyway"));
        int issues = answer.Findings.Count(f => f.Severity != ReviewSeverity.Suggestion);
        return issues == 0 || await Forms.Confirm(host, Tr("ai.precommit.problems", issues),
            Tr("ai.precommit.problems.message"), Tr("ai.precommit.commitAnyway"));
    }

    async Task GenerateMessage()
    {
        if (messageTask != null) { messageTask.Cancel(); return; }
        var fromIndex = staging;
        var selected = Included;
        var roots = selected.Select(e => e.Root).Distinct().ToArray();
        var root = roots.Length > 1 ? await Forms.Pick(host, Tr("ai.pickRepository"), roots, r => r.Name) : roots.FirstOrDefault();
        if (root == null || await PrepareHTTP(root) is not { } provider) return;
        var paths = selected.Where(f => f.Root == root).Select(f => f.Path).ToArray();
        var options = new CommitMessageOptions(AISettings.ReviewLanguage.PromptName(), [.. AISettings.SensitivePatterns],
            Settings.GetString("ai.commitTemplate") ?? CoreApi.DefaultCommitMessagePrompt());
        using var task = messageTask = new AiTask();
        var prior = message.Text;
        generate.Content = Icons.Create(IconId.Stop, 16, Red);
        try
        {
            var response = await Task.Run(() => fromIndex
                ? root.Repo.GenerateStagedCommitMessage(provider.Config, provider.Key, options, task)
                : root.Repo.GenerateCommitMessageWithOptions(provider.Config, provider.Key, paths, options, task));
            if (!disposed && message.Text == prior) message.Text = response;
        }
        catch (CoreException.AiCancelled) { }
        finally
        {
            messageTask = null;
            generate.Content = Icons.Create(IconId.Wand);
        }
    }
}
