using HeronUAssetDiff;

namespace GitDeck.Desktop;

// The P4 workspace supplies the revision picker, toolbar and file contents.
// Use exactly the same native panes as Git history and My Changes.
internal sealed class WorkspaceTextComparison : TextComparisonView
{
    readonly List<(string Key, DiffView.Position Position)> anchors = [];
    readonly List<(Control? Tab, DiffView Editor)> drafts = [];
    DiffView? view;
    internal IEnumerable<string> DirtyPaths => drafts.Select(d => d.Editor).Append(view)
        .Where(d => d is { Dirty: true } or { Saving: true }).Select(d => d!.Working?.Path).OfType<string>();
    TextComparisonDocument? active;
    CancellationTokenSource? request;
    string? key;
    string fontName = TextDiffView.DefaultTextFontName;
    bool unified, hideUnchanged, disposed;

    internal override event Action<TextDiffStatistics>? DiffCompleted;
    internal override event Action? ComparisonPresented;
    internal override event Action<string>? ComparisonLoadFailed;
    internal override double? SplitBoundary => view?.SplitBoundary;

    internal override string TextFontName
    {
        get => fontName;
        set
        {
            fontName = TextDiffView.NormalizeTextFontName(value);
            view?.SetCodeFont(CodeFont);
        }
    }

    FontFamily CodeFont => fontName == TextDiffView.DefaultTextFontName ? CodeFonts.Mono : new FontFamily(fontName);

    internal override bool UnifiedLayout
    {
        get => unified;
        set
        {
            if (value == unified) return;
            unified = value;
            view?.SetLayout(value);
        }
    }

    internal override bool HideUnchanged
    {
        get => hideUnchanged;
        set
        {
            if (value == hideUnchanged) return;
            hideUnchanged = value;
            view?.SetFoldContext(value);
        }
    }

    internal override void SetComparison(TextComparisonDocument document)
    {
        if (disposed || key == document.Key) return;
        ClearComparison();
        key = document.Key;
        active = document;
        Content = Pad(Label(T("正在计算文本差异…", "Comparing text…"), Dim), 12, 8);
        _ = ShowAsync(document);
    }

    async Task ShowAsync(TextComparisonDocument document)
    {
        using var pending = new CancellationTokenSource();
        request = pending;
        var token = pending.Token;
        try
        {
            var pair = await Task.Run(() => TextDiffModel.ReadTextPair(document, token), token);
            if (token.IsCancellationRequested) return;
            var path = document.RightName ?? document.LeftName ?? "";
            var local = document.WorkingPath;
            var draft = local == null ? -1 : drafts.FindIndex(d => d.Tab == OwnerTab && Paths.Equals(d.Editor.Working?.Path, local));
            if (draft >= 0)
            {
                view = drafts[draft].Editor;
                drafts.RemoveAt(draft);
                document.RightText = view.SavedText;
            }
            else
            {
                var working = pair.After == document.RightText ? WorkingFile.Open(local, document.RightEncoding) : null;
                view = new DiffView(path, "", "", pair.Before, pair.After, null, null, null, embedded: true,
                    copyPath: local == null ? null : () => Task.FromResult(local), workingFile: working,
                    allowRestoreBlock: document.LeftText != null && document.WorkingPath != null);
            }
            var diff = view;
            diff.Saved += OnSaved;
            diff.Recalculated += ReportChanges;
            diff.SetLayout(unified);
            diff.SetCodeFont(CodeFont);
            if (draft < 0)
            {
                diff.SetFoldContext(hideUnchanged);
                if (anchors.FindLast(item => item.Key == document.Key).Position is { } anchor)
                    diff.RestorePosition(anchor);
                await diff.Compute(token);
            }
            if (token.IsCancellationRequested) return;
            Content = pair.Format == null ? diff : Rows("Auto,*", Pad(Label(pair.Format, Dim, 12), 12, 4), diff);
            ComparisonPresented?.Invoke();
            if (token.IsCancellationRequested) return;
            ReportChanges();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (token.IsCancellationRequested) return;
            ClearComparison();
            ComparisonLoadFailed?.Invoke(error is InvalidDataException ? error.Message :
                T("无法显示这两份文本的对比。", "Could not compare these files."));
        }
        finally
        {
            if (request == pending) request = null;
        }
    }

    void ReportChanges()
    {
        if (view == null) return;
        var stats = view.Statistics;
        DiffCompleted?.Invoke(new(stats.Changes, stats.Added, stats.Removed));
    }

    void OnSaved()
    {
        if (active != null && view != null) active.RightText = view.SavedText;
    }

    internal override async Task<bool> CanCloseAsync(Window owner, Control? tab)
    {
        var pending = drafts.Where(d => tab == null || d.Tab == tab).Select(d => d.Editor).ToList();
        if (view != null && (tab == null || OwnerTab == tab)) pending.Add(view);
        foreach (var diff in pending)
            if (!await diff.CanClose(owner)) return false;
        if (tab != null)
        {
            foreach (var diff in pending)
            {
                if (diff == view) view = null;
                diff.Dispose();
            }
            drafts.RemoveAll(d => d.Tab == tab);
        }
        return true;
    }

    internal override void ClearComparison()
    {
        if (!disposed && key != null && request == null && view != null)
        {
            anchors.RemoveAll(item => item.Key == key);
            anchors.Add((key, view.SavePosition()));
            if (anchors.Count > 16) anchors.RemoveAt(0);
        }
        request?.Cancel();
        request = null;
        key = null;
        active = null;
        if (view != null && Content is Grid wrapper && wrapper != view) wrapper.Children.Remove(view);
        Content = null;
        if (!disposed && view is { Dirty: true } or { Saving: true })
        {
            view.Saved -= OnSaved;
            view.Recalculated -= ReportChanges;
            drafts.Add((OwnerTab, view));
        }
        else view?.Dispose();
        view = null;
    }

    internal override void GoToDiff(bool next) => view?.Move(next ? 1 : -1);
    internal override void Find() => view?.Focused.Find(false);

    public override void Dispose()
    {
        disposed = true;
        ClearComparison();
        foreach (var draft in drafts) draft.Editor.Dispose();
        drafts.Clear();
        anchors.Clear();
        DiffCompleted = null;
        ComparisonPresented = null;
        ComparisonLoadFailed = null;
    }
}
