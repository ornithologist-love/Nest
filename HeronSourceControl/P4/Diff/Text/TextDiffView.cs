using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit.Document;

namespace HeronUAssetDiff;

internal sealed class TextDiffView : TextComparisonView
{
    internal static string DefaultTextFontName => Heron.ClientControls.Text.CodeFonts.DefaultName;
    private const int SplitterWidth = 8;
    private const int MinimumPaneWidth = 136;
    private const int RememberedAnchorCount = 16;
    private static readonly string? ProfilePath = Environment.GetEnvironmentVariable("HERON_ASSET_DIFF_PROFILE_PATH");
    private static readonly string[] CommonTextFonts =
    [
        DefaultTextFontName, "Cascadia Mono", "Cascadia Code", "Lucida Console", "Courier New",
    ];
    private static readonly Lazy<IReadOnlyList<string>> AvailableFonts = new(() =>
    {
        var installed = FontManager.Current.SystemFonts.Select(family => family.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return CommonTextFonts.Where(name => name == DefaultTextFontName || installed.Contains(name)).ToArray();
    });
    private readonly long profileStart = string.IsNullOrWhiteSpace(ProfilePath) ? 0 : Stopwatch.GetTimestamp();
    private readonly Thread uiThread = Thread.CurrentThread;
    private readonly SemaphoreSlim worker = new(1, 1);
    private readonly List<(string Key, (int? Left, int? Right) Lines)> anchors = [];
    private readonly TextDiffPane left = new();
    private readonly TextDiffPane right = new();
    private readonly TextDiffMinimap minimap = new();
    private readonly Grid panes = new() { ColumnDefinitions = new("*,8,*"), IsVisible = false };
    private readonly Border splitLine = new() { Width = 1, HorizontalAlignment = HorizontalAlignment.Center, IsHitTestVisible = false };
    private readonly GridSplitter splitter;
    private readonly TextBlock status = new() { Margin = new Thickness(10, 6), Classes = { "textMeta" }, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private (GridLength Left, GridLength Right) splitWidths = (new(1, GridUnitType.Star), new(1, GridUnitType.Star));
    private TextComparisonDocument? comparison;
    private TextDiffModel? displayed;
    private TextDiffProjection? projection;
    private CancellationTokenSource? request;
    private int? navigationRow;
    private string textFontName = DefaultTextFontName;
    private bool unifiedLayout;
    private bool hideUnchanged;
    private bool synchronizing;
    private bool disposed;
    private bool profileStarted;
    private bool profileFrameQueued;
    private Task profileWrites = Task.CompletedTask;

    internal TextDiffView()
    {
        panes.ColumnDefinitions[0].MinWidth = panes.ColumnDefinitions[2].MinWidth = MinimumPaneWidth;
        splitLine.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BorderDefaultBrush"));
        splitter = new GridSplitter
        {
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            ResizeDirection = GridResizeDirection.Columns,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            Cursor = new Cursor(StandardCursorType.SizeWestEast),
        };
        AutomationProperties.SetName(splitter, Tr("diff.resizeText"));
        ToolTip.SetTip(splitter, Tr("diff.resizeTextTip"));
        splitter.PointerEntered += (_, _) => splitLine.Width = 3;
        splitter.PointerExited += (_, _) => splitLine.Width = 1;
        Grid.SetColumn(splitLine, 1);
        Grid.SetColumn(splitter, 1);
        Grid.SetColumn(right, 2);
        panes.Children.Add(left);
        panes.Children.Add(splitter);
        panes.Children.Add(splitLine);
        panes.Children.Add(right);
        var layout = new Grid { RowDefinitions = new("Auto,*") };
        var body = new Grid { ColumnDefinitions = new("*,Auto") };
        Grid.SetRow(body, 1);
        Grid.SetColumn(minimap, 1);
        body.Children.Add(panes);
        body.Children.Add(minimap);
        layout.Children.Add(status);
        layout.Children.Add(body);
        Content = layout;
        left.TextArea.TextView.ScrollOffsetChanged += (_, _) => { SynchronizeScroll(left, right); UpdateMinimapViewport(); };
        right.TextArea.TextView.ScrollOffsetChanged += (_, _) => { SynchronizeScroll(right, left); UpdateMinimapViewport(); };
        minimap.ViewportTopRequested += ScrollToViewportTop;
        AddHandler(KeyDownEvent, OnEditorKeyDown, RoutingStrategies.Tunnel);
    }

    internal override event Action<TextDiffStatistics>? DiffCompleted;
    internal override event Action? ComparisonPresented;
    internal override event Action<string>? ComparisonLoadFailed;

    internal override double? SplitBoundary
    {
        get
        {
            var columns = panes.ColumnDefinitions;
            return panes.IsVisible && splitter.IsVisible && columns[1].ActualWidth > 0
                ? columns[0].ActualWidth + columns[1].ActualWidth / 2
                : null;
        }
    }

    internal static IReadOnlyList<string> TextFontNames => AvailableFonts.Value;

    internal static string NormalizeTextFontName(string? value)
    {
        var candidate = value?.Trim();
        if (string.IsNullOrEmpty(candidate) || string.Equals(candidate, DefaultTextFontName, StringComparison.OrdinalIgnoreCase))
            return DefaultTextFontName;
        return TextFontNames.FirstOrDefault(name => string.Equals(name, candidate, StringComparison.OrdinalIgnoreCase))
            ?? DefaultTextFontName;
    }

    internal override string TextFontName
    {
        get => textFontName;
        set
        {
            var name = NormalizeTextFontName(value);
            if (textFontName == name) return;
            var visible = projection;
            var pane = FocusedPane;
            var line = visible == null ? null : pane.TextArea.TextView.GetDocumentLineByVisualTop(pane.ContentVerticalOffset);

            textFontName = name;
            synchronizing = true;
            try
            {
                left.SetTextFont(name);
                right.SetTextFont(name);
            }
            finally
            {
                synchronizing = false;
            }

            if (line == null) return;
            var lineNumber = line.LineNumber;
            Dispatcher.UIThread.Post(() =>
            {
                if (disposed || textFontName != name || projection != visible) return;
                synchronizing = true;
                try
                {
                    if (left.IsVisible) left.SetVerticalOffset(left.TextArea.TextView.GetVisualTopByDocumentLine(lineNumber));
                    right.SetVerticalOffset(right.TextArea.TextView.GetVisualTopByDocumentLine(lineNumber));
                }
                finally
                {
                    synchronizing = false;
                }
            }, DispatcherPriority.Loaded);
        }
    }

    internal override bool UnifiedLayout
    {
        get => unifiedLayout;
        set
        {
            if (unifiedLayout == value) return;
            unifiedLayout = value;
            Reproject();
        }
    }

    internal override bool HideUnchanged
    {
        get => hideUnchanged;
        set
        {
            if (hideUnchanged == value) return;
            hideUnchanged = value;
            Reproject();
        }
    }

    internal override void SetComparison(TextComparisonDocument document)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (disposed || comparison?.Key == document.Key) return;
        ClearComparison();
        comparison = document;
        status.Text = Tr("diff.computingTextDiff");
        status.IsVisible = true;
        if (profileStart != 0 && !profileStarted)
        {
            profileStarted = true;
            RecordProfile("native-comparison-start");
        }
        _ = PrepareAsync(document);
    }

    internal override void ClearComparison()
    {
        Dispatcher.UIThread.VerifyAccess();
        SaveAnchor();
        request?.Cancel();
        request = null;
        comparison = null;
        displayed = null;
        projection = null;
        navigationRow = null;
        panes.IsVisible = false;
        minimap.IsVisible = false;
        minimap.SetProjection(null);
        SetCurrentRow(null);
        status.IsVisible = false;
        left.ReleaseDocument();
        right.ReleaseDocument();
    }

    private void SetCurrentRow(int? row)
    {
        minimap.SetCurrentRow(row);
        left.SetCurrentRow(row);
        right.SetCurrentRow(row);
    }

    private void Reproject()
    {
        if (comparison == null || displayed == null) return;
        SaveAnchor();
        _ = PrepareAsync(comparison, displayed);
    }

    private async Task PrepareAsync(TextComparisonDocument document, TextDiffModel? existingModel = null)
    {
        request?.Cancel();
        using var current = new CancellationTokenSource();
        request = current;
        var token = current.Token;
        var unified = unifiedLayout;
        var compact = hideUnchanged;
        try
        {
            var prepared = await Task.Run(async () =>
            {
                await worker.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var started = Stopwatch.GetTimestamp();
                    var model = existingModel ?? TextDiffModel.Build(document, token);
                    var modelMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    token.ThrowIfCancellationRequested();
                    var rows = model.Project(unified, compact, token);
                    var leftDocument = unified ? null : BuildDocument(rows, takeLeft: true, unified: false, token);
                    var rightDocument = BuildDocument(rows, takeLeft: false, unified, token);
                    return new PreparedComparison(model, rows, leftDocument, rightDocument, unified, modelMs);
                }
                finally
                {
                    worker.Release();
                }
            }, token);
            if (disposed || request != current || comparison?.Key != document.Key) return;
            if (unified != unifiedLayout || compact != hideUnchanged)
            {
                _ = PrepareAsync(document, prepared.Model);
                return;
            }
            Present(document, prepared);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (disposed || request != current) return;
            Trace.WriteLine($"Asset Diff native text error: {error.GetType().Name}");
            panes.IsVisible = false;
            var message = error is InvalidDataException ? error.Message : Tr("diff.cannotShowTextDiff");
            status.Text = message;
            status.IsVisible = true;
            ComparisonLoadFailed?.Invoke(message);
        }
        finally
        {
            if (request == current) request = null;
        }
    }

    private TextDocument BuildDocument(TextDiffProjection rows, bool takeLeft, bool unified, CancellationToken token)
    {
        var document = new TextDocument(rows.GetText(takeLeft, unified, token));
        document.SetOwnerThread(uiThread);
        return document;
    }

    private void Present(TextComparisonDocument document, PreparedComparison prepared)
    {
        displayed = prepared.Model;
        projection = prepared.Projection;
        navigationRow = null;
        synchronizing = true;
        try
        {
            ApplySplitLayout(prepared.Unified);
            if (prepared.Left != null) left.SetDocument(prepared.Left, projection, false, true, document.LeftName);
            else left.ReleaseDocument();
            right.SetDocument(prepared.Right, projection, prepared.Unified, false,
                prepared.Unified ? document.RightName ?? document.LeftName : document.RightName);
            panes.IsVisible = true;
            minimap.IsVisible = true;
            minimap.SetProjection(projection);
        }
        finally
        {
            synchronizing = false;
        }

        var note = new[] { displayed.FormatDifference, displayed.CoverageNote };
        status.Text = string.Join(" · ", note.Where(value => !string.IsNullOrEmpty(value)));
        status.IsVisible = !string.IsNullOrEmpty(status.Text);
        var anchor = anchors.FindLast(item => item.Key == document.Key).Lines;
        if (anchor.Left != null || anchor.Right != null)
        {
            var row = projection.FindAnchorRow(anchor.Left, anchor.Right);
            Dispatcher.UIThread.Post(() =>
            {
                if (projection == prepared.Projection && row >= 0) ScrollTo(row, moveCaret: false);
            }, DispatcherPriority.Loaded);
        }

        ProfileFrame(document.Key, prepared.ModelMilliseconds);
        UpdateMinimapViewport();
        ComparisonPresented?.Invoke();
        if (!disposed && comparison?.Key == document.Key) DiffCompleted?.Invoke(prepared.Model.Statistics);
    }

    private void ApplySplitLayout(bool unified)
    {
        if (left.IsVisible == !unified) return;
        var columns = panes.ColumnDefinitions;
        if (unified)
            splitWidths = (columns[0].Width, columns[2].Width);

        left.IsVisible = splitter.IsVisible = splitLine.IsVisible = !unified;
        columns[0].MinWidth = unified ? 0 : MinimumPaneWidth;
        columns[0].Width = unified ? new GridLength(0) : splitWidths.Left;
        columns[1].Width = new GridLength(unified ? 0 : SplitterWidth);
        columns[2].Width = unified ? new GridLength(1, GridUnitType.Star) : splitWidths.Right;
    }

    private void SaveAnchor()
    {
        if (comparison is not { } document || displayed == null || projection == null || projection.RowCount == 0) return;
        var pane = FocusedPane;
        var line = pane.TextArea.TextView.GetDocumentLineByVisualTop(pane.ContentVerticalOffset)?.LineNumber ?? 1;
        for (var row = line - 1; row >= 0 && row < projection.RowCount; row--)
        {
            var item = projection.GetRow(row);
            if (item.Left == null && item.Right == null) continue;
            anchors.RemoveAll(anchor => anchor.Key == document.Key);
            anchors.Add((document.Key, (item.Left?.SourceLine, item.Right?.SourceLine)));
            if (anchors.Count > RememberedAnchorCount) anchors.RemoveAt(0);
            return;
        }
    }

    private TextDiffPane FocusedPane => left.IsVisible && left.IsKeyboardFocusWithin ? left : right;

    private void UpdateMinimapViewport()
    {
        if (projection == null || !panes.IsVisible) return;
        var pane = FocusedPane;
        var total = pane.ScrollExtentHeight;
        if (total <= 0 || pane.ScrollViewportHeight <= 0) return;
        minimap.SetViewport(pane.ContentVerticalOffset / total, pane.ScrollViewportHeight / total);
    }

    /// <summary>
    /// Scrolls by pixel offset rather than by line so a minimap drag tracks the pointer without stepping.
    /// The thumb position is left to ScrollOffsetChanged, which reports the offset the editor actually settled on.
    /// </summary>
    private void ScrollToViewportTop(double normalized)
    {
        if (projection == null || !panes.IsVisible) return;
        var pane = FocusedPane;
        var total = pane.ScrollExtentHeight;
        if (total <= 0 || pane.ScrollViewportHeight <= 0) return;
        pane.SetVerticalOffset(normalized * total);
        if (left.IsVisible) SynchronizeScroll(pane, ReferenceEquals(pane, left) ? right : left);
    }

    private void SynchronizeScroll(TextDiffPane source, TextDiffPane target)
    {
        if (synchronizing || !panes.IsVisible || !left.IsVisible
            || Math.Abs(target.ContentVerticalOffset - source.ContentVerticalOffset) < 0.1) return;
        synchronizing = true;
        try { target.SetVerticalOffset(source.ContentVerticalOffset); }
        finally { synchronizing = false; }
    }

    internal override void GoToDiff(bool next)
    {
        if (projection?.ChangeRows is not { Count: > 0 } changes) return;
        var pane = FocusedPane;
        var line = pane.TextArea.TextView.GetDocumentLineByVisualTop(pane.ContentVerticalOffset)?.LineNumber ?? 1;
        var visibleRow = line - 1;
        var row = next
            ? changes.FirstOrDefault(candidate => navigationRow is int last ? candidate > last : candidate >= visibleRow, changes[0])
            : changes.LastOrDefault(candidate => navigationRow is int last ? candidate < last : candidate <= visibleRow, changes[^1]);
        navigationRow = row;
        SetCurrentRow(row);
        ScrollTo(row, moveCaret: true);
    }

    private void ScrollTo(int row, bool moveCaret)
    {
        var pane = FocusedPane;
        if (moveCaret)
        {
            pane.TextArea.Focus();
            pane.TextArea.Caret.Line = row + 1;
        }
        pane.ScrollToLine(row + 1);
        if (left.IsVisible) SynchronizeScroll(pane, ReferenceEquals(pane, left) ? right : left);
    }

    internal override void Find()
    {
        if (projection == null) return;
        var pane = FocusedPane;
        pane.TextArea.Focus();
        pane.SearchPanel.Open();
        pane.SearchPanel.Reactivate();
    }

    private void OnEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F7 && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift)
        {
            GoToDiff(e.KeyModifiers == KeyModifiers.None);
            e.Handled = true;
        }
        else if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
        {
            Find();
            e.Handled = true;
        }
    }

    private void ProfileFrame(string key, double modelMilliseconds)
    {
        if (profileStart == 0 || profileFrameQueued || TopLevel.GetTopLevel(this) is not { } topLevel) return;
        profileFrameQueued = true;
        RecordProfile("native-document-ready", modelMilliseconds);
        topLevel.RequestAnimationFrame(_ => topLevel.RequestAnimationFrame(_ =>
        {
            if (comparison?.Key == key) RecordProfile("first-diff-frame");
            else profileFrameQueued = false;
        }));
    }

    private void RecordProfile(string phase, double? modelMilliseconds = null)
    {
        var path = ProfilePath;
        if (string.IsNullOrWhiteSpace(path)) return;
        var entry = new TextProfileEntry(Environment.ProcessId, phase,
            phase == "native-comparison-start" ? 0 : Math.Round(Stopwatch.GetElapsedTime(profileStart).TotalMilliseconds, 3),
            modelMilliseconds is double measured ? Math.Round(measured, 3) : null);
        profileWrites = profileWrites.ContinueWith(_ =>
        {
            try { File.AppendAllText(path, JsonSerializer.Serialize(entry, AssetDiffJsonContext.Default.TextProfileEntry) + Environment.NewLine); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    public override void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ClearComparison();
        anchors.Clear();
        ComparisonPresented = null;
        ComparisonLoadFailed = null;
        DiffCompleted = null;
    }

    private sealed record PreparedComparison(TextDiffModel Model, TextDiffProjection Projection, TextDocument? Left,
        TextDocument Right, bool Unified, double ModelMilliseconds);
}
