using Avalonia.VisualTree;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using HeronUAssetDiff.Core;

namespace HeronUAssetDiff;

public sealed partial class DiffSessionView : UserControl, IDisposable
{
    private static readonly StringComparer Identity = StringComparer.OrdinalIgnoreCase;
    private static readonly AssetSnapshot MissingVersion = new(Tr("diff.noSuchRevision"), [], []) { Attachments = new([]) };
    private readonly Dictionary<string, TreeViewItem> businessItems = new(Identity);
    private readonly Dictionary<string, TreeViewItem> diagnosticItems = new(Identity);
    private readonly ISet<(string Object, string Branch)> collapsed = new HashSet<(string, string)>();

    /// <summary>聚合汇总里的同质折叠行默认收起，点开才记在这里。</summary>
    private readonly ISet<(string Object, string Branch)> expandedFolds = new HashSet<(string, string)>();
    private Dictionary<string, NavigationNode> businessNav = new(Identity);
    private Dictionary<string, NavigationNode> diagnosticNav = new(Identity);
    private bool diagnosticNavigationReady;
    private IReadOnlyList<ChangeTarget> differenceOrder = [];
    private string? leftPath;
    private string? rightPath;
    private SessionVersion? leftVersion;
    private SessionVersion? rightVersion;
    private string? titleOverride;
    private AssetSnapshot? left;
    private AssetSnapshot? right;
    private AssetDiffResult? result;
    private IReadOnlyList<OverviewRow> overviewRows = [];
    private string? overviewRowKey;
    private IReadOnlyList<string> issues = [];
    private NavigationNode? selected;
    private bool busy;
    private bool ready;
    private bool hideNoise;
    private bool selecting;
    private bool fixedRevisions;
    private GridLength navigationWidth = new(215);
    private bool navigationCollapsed;
    private bool compactNavigation;
    private bool forceSidebar;
    private bool externalNavigation;
    private bool singleRevisionColumn;
    private bool unifiedLayout;
    private bool layoutUpdateQueued;
    private ComparisonLayout layoutPreference;
    private const double TextPaneReadableWidth = 360;
    private const double AssetValueReadableWidth = 240;
    private const double LayoutHysteresis = 24;
    private bool sidePeekLayout;
    private VisualPreviewData? visualPreview;
    private IReadOnlyList<NavigationNode> businessRoots = [];
    private IReadOnlyList<NavigationNode> compactRoots = [];
    private IReadOnlyList<NavigationNode> diagnosticRoots = [];
    private IDisposable? filesToRelease;
    private readonly CancellationTokenSource lifetime = new();

    private bool OnlyChanges => !inspectingRevision && ChangesOnly.IsChecked == true;
    private string Query => Search.Text?.Trim() ?? "";
    private bool CompactAvailable => compactRoots.Count > 0 && !forceSidebar;
    private bool ShowUnifiedValues => unifiedLayout && !singleRevisionColumn;
    private double DefaultAttributeWidth => selected?.Kind == NavigationKind.Overview ? 250
        : sidePeekLayout ? 160 : singleRevisionColumn ? 250 : 220;
    public string SessionTitle { get; private set; } = Tr("diff.newCompare");
    internal event Action? NavigationStateChanged;
    internal bool IsTextComparison => textMode;
    internal IReadOnlyList<NavigationNode> BusinessNavigationRoots => businessRoots;
    internal IReadOnlyList<NavigationNode> DiagnosticNavigationRoots => diagnosticRoots;
    internal NavigationNode? SelectedNavigationNode => selected;
    internal bool IsDiagnosticsExpanded => DiagnosticsExpander.IsExpanded;
    internal string? DiagnosticsToolTip => ToolTip.GetTip(DiagnosticsExpander) as string;

    internal void EnableExternalNavigation()
    {
        if (externalNavigation) return;
        externalNavigation = true;
        ApplyNavigationMode();
    }

    internal void SelectExternalNavigationNode(NavigationNode node)
    {
        if (disposed || busy) return;
        SetGraphVisible(false);
        Select(node, null);
    }

    internal void SetExternalDiagnosticsExpanded(bool expanded)
    {
        if (disposed || DiagnosticsExpander.IsExpanded == expanded) return;
        DiagnosticsExpander.IsExpanded = expanded;
        NavigationStateChanged?.Invoke();
    }

    public DiffSessionView()
    {
        // The first table needs its control template before it joins the visual tree.
        AssetTableTheme.EnsureLoaded();
        InitializeComponent();
        FollowHistory.IsCheckedChanged += (_, _) => ToggleHistorySummary();
        SizeChanged += (_, _) => { if (HistoryPanel.IsVisible) LayoutHistory(); };
        HistoryPanel.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) LayoutHistory(); };
        HistoryExtraActions.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) LayoutHistory(); };
        HistorySummary.OpenFull += () => OnCompareToPrevious(null, new());
        P4PairDrag.Attach<P4HistoryRevision>(HistoryRows, DescribeHistoryDrag, (_, _) => OnCompareToPrevious(null, new()));
        P4ListMenu.Attach(HistoryRows, BuildHistoryMenu);
        // The theme sets a fixed DataGrid row height that clips notes from the 3rd line onward (Δ values, opaque data changes, group summaries).
        ComparisonTable.RowHeight = double.NaN;
        DragDrop.AddDragOverHandler(this, OnDragOver);
        DragDrop.AddDropHandler(this, OnDrop);
        LeftPathInput.AddHandler(KeyDownEvent, OnPathKeyDown, RoutingStrategies.Tunnel);
        RightPathInput.AddHandler(KeyDownEvent, OnPathKeyDown, RoutingStrategies.Tunnel);
        ComparisonTable.AddHandler(KeyDownEvent, OnComparisonKeyDown, RoutingStrategies.Tunnel);
        ComparisonTable.AddHandler(DoubleTappedEvent, OnComparisonDoubleTapped, RoutingStrategies.Bubble, handledEventsToo: true);
        Loaded += (_, _) =>
        {
            if (TextDocument != null)
                this.FindAncestorOfType<AssetWorkspace>()?.UpdateTextEditor();
        };
        LayoutUpdated += (_, _) =>
        {
            if (!IsEffectivelyVisible) return;
            SyncRevisionHeaderWidths();
            UpdateTitleMaxWidth();
            if (layoutPreference == ComparisonLayout.Auto && LayoutChoice.IsVisible &&
                ResolveUnifiedLayout() != (textMode ? textUnifiedLayout : unifiedLayout))
                QueueLayoutUpdate();
        };
        ready = true;
        SyncLayoutChoice();
        RenderSummary(OverviewReport.Build(null, null, null));
        UpdateControls();
    }

    internal bool IsBusy => busy;

    internal Task OpenFilesAsync(string? before, string? after, string? leftDisplay = null, string? rightDisplay = null,
        string? title = null, bool compareMissingSide = false, bool isText = false, CancellationToken cancellationToken = default,
        bool inspect = false, bool workingRight = false, bool image = false)
    {
        if (busy || disposed) return Task.CompletedTask;
        LeftPathInput.Text = before ?? "";
        RightPathInput.Text = after ?? "";
        if (image)
        {
            leftPath = before;
            rightPath = after;
            leftVersion = new(leftDisplay, before == null);
            rightVersion = new(rightDisplay, after == null);
            titleOverride = title;
            UpdateSessionTitle();
            return ShowHistoryImagesAsync(before, after, leftDisplay ?? Tr("diff.noSuchRevision"), rightDisplay ?? Tr("diff.noSuchRevision"),
                cancellationToken, initial: true);
        }
        return CompareInputsAsync(opened: new(leftDisplay, rightDisplay, title, compareMissingSide, isText, inspect, workingRight),
            cancellationToken: cancellationToken);
    }

    private void SetUnifiedLayout(bool unified)
    {
        if (disposed || textMode || unifiedLayout == unified) return;
        unifiedLayout = unified;
        if (singleRevisionColumn) return;

        var row = ComparisonTable.SelectedItem;
        var hadFocus = ComparisonTable.IsKeyboardFocusWithin;
        UpdateComparisonColumns();
        if (row == null) return;
        if (!ReferenceEquals(row, ComparisonTable.SelectedItem)) ComparisonTable.SelectedItem = row;
        if (!ComparisonTable.IsEffectivelyVisible) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (disposed || unifiedLayout != unified || !ComparisonTable.IsEffectivelyVisible ||
                !ReferenceEquals(row, ComparisonTable.SelectedItem)) return;
            ComparisonTable.ScrollIntoView(row, ComparisonTable.Columns[0]);
            if (hadFocus && !ComparisonTable.IsKeyboardFocusWithin) ComparisonTable.Focus();
        }, DispatcherPriority.Loaded);
    }

    internal ComparisonLayout LayoutPreference
    {
        get => layoutPreference;
        set
        {
            if (layoutPreference == value) return;
            layoutPreference = value;
            SyncLayoutChoice();
            RefreshComparisonLayout();
        }
    }

    private void OnLayoutAuto(object? sender, RoutedEventArgs e) => ChooseLayout(ComparisonLayout.Auto);

    private void OnLayoutSingle(object? sender, RoutedEventArgs e) => ChooseLayout(ComparisonLayout.Single);

    private void OnLayoutDouble(object? sender, RoutedEventArgs e) => ChooseLayout(ComparisonLayout.Double);

    private void ChooseLayout(ComparisonLayout layout)
    {
        if (ready && !disposed) LayoutPreference = layout;
    }

    private void SyncLayoutChoice()
    {
        LayoutAuto.Classes.Set("active", layoutPreference == ComparisonLayout.Auto);
        LayoutSingle.Classes.Set("active", layoutPreference == ComparisonLayout.Single);
        LayoutDouble.Classes.Set("active", layoutPreference == ComparisonLayout.Double);
    }

    /// <summary>
    /// Lets the title use whatever the badges and the action buttons leave, so it trims only when it must
    /// instead of at a fixed cap that wastes wide windows.
    /// </summary>
    private void UpdateTitleMaxWidth()
    {
        var available = HeaderBorder.Bounds.Width - HeaderActions.Bounds.Width - AssetBadges.Bounds.Width - 32;
        if (available <= 0) return;
        var max = Math.Max(160, available);
        if (Math.Abs(AssetTitle.MaxWidth - max) > 1) AssetTitle.MaxWidth = max;
    }

    private void QueueLayoutUpdate()
    {
        if (layoutUpdateQueued) return;
        layoutUpdateQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            layoutUpdateQueued = false;
            if (!disposed && IsEffectivelyVisible) RefreshComparisonLayout();
        }, DispatcherPriority.Loaded);
    }

    private void RefreshComparisonLayout()
    {
        if (textMode)
            this.FindAncestorOfType<AssetWorkspace>()?.UpdateTextEditor();
        else
            SetUnifiedLayout(ResolveUnifiedLayout());
    }

    internal bool ResolveUnifiedLayout()
    {
        if (inspectingRevision || textMode && TextDocument is { } document &&
            (document.LeftText == null || document.RightText == null)) return true;
        if (layoutPreference != ComparisonLayout.Auto)
            return layoutPreference == ComparisonLayout.Single;

        // Measure the comparison itself, not the window or the parent list.
        var width = textMode ? TextDiffSlot.Bounds.Width : DetailsGrid.Bounds.Width;
        if (width <= 0) return sidePeekLayout;
        var attributeWidth = Math.Max(DefaultAttributeWidth, ComparisonTable.Columns[0].ActualWidth);
        var minimum = textMode ? 2 * TextPaneReadableWidth
            : attributeWidth + 2 * AssetValueReadableWidth + 20; // leave room for the table scrollbar
        var currentlyUnified = textMode ? textUnifiedLayout : unifiedLayout;
        return width < minimum + (currentlyUnified ? LayoutHysteresis : 0);
    }

    internal ComparisonFocus? CaptureFocus() => !textMode && selected is { } node
        ? new(node.Id, node.Diagnostic, (ComparisonTable.SelectedItem as ComparisonRow)?.Key)
        : null;

    internal DiffSessionSettings CaptureSettings() =>
        new(OnlyChanges, Exact.IsChecked == true, HideUnchangedText, Search.Text);

    internal void RestoreSettings(DiffSessionSettings? settings)
    {
        if (settings == null) return;
        ChangesOnly.IsChecked = settings.OnlyChanges;
        Exact.IsChecked = settings.Exact;
        TextChangesOnly.IsChecked = settings.HideUnchangedText;
        Search.Text = settings.Search;
    }

    internal void RestoreFocus(ComparisonFocus? focus)
    {
        if (busy || textMode || focus is not { ObjectId.Length: > 0 }) return;

        if (focus.IsDiagnostic) EnsureDiagnosticNavigation();
        var visible = focus.IsDiagnostic ? diagnosticNav : businessNav;
        if (ContainsFocus(visible, focus, OnlyChanges, Query))
        {
            Select(visible[focus.ObjectId], focus.RowKey);
            return;
        }

        if (!OnlyChanges && Query.Length == 0) return;
        var (_, all) = DiffPresentation.Navigation(result, focus.IsDiagnostic, onlyChanges: false, query: "", issues);
        if (!ContainsFocus(all, focus, onlyChanges: false, query: "")) return;

        if (Query.Length > 0) Search.Text = "";
        if (OnlyChanges) ChangesOnly.IsChecked = false;
        if (focus.IsDiagnostic) EnsureDiagnosticNavigation();
        var refreshed = focus.IsDiagnostic ? diagnosticNav : businessNav;
        if (!ContainsFocus(refreshed, focus, OnlyChanges, Query))
        {
            RefreshNavigation();
            if (focus.IsDiagnostic) EnsureDiagnosticNavigation();
            refreshed = focus.IsDiagnostic ? diagnosticNav : businessNav;
        }
        if (refreshed.TryGetValue(focus.ObjectId, out var node)) Select(node, focus.RowKey);
    }

    private bool ContainsFocus(IReadOnlyDictionary<string, NavigationNode> navigation, ComparisonFocus focus,
        bool onlyChanges, string query)
    {
        if (!navigation.TryGetValue(focus.ObjectId, out var node)) return false;
        if (focus.RowKey == null) return true;

        var rowKey = ResolveRowKey(node, focus.RowKey);
        if (onlyChanges == OnlyChanges && query == Query && VisibleRow(node, rowKey) != null) return true;
        return DetailRows(node, rowKey, onlyChanges, query, new HashSet<(string, string)>())
            .Any(row => row.Key == rowKey);
    }

    internal void UseSidePeekLayout()
    {
        sidePeekLayout = true;
        RootGrid.Margin = new Thickness(10, 6, 10, 4);
        RootGrid.RowSpacing = 4;
        HeaderBorder.Padding = new Thickness(0, 0, 0, 4);
        AssetTitle.IsVisible = false;
        DetailsGrid.RowSpacing = 4;
        LeftPathPane.Padding = RightPathPane.Padding = new Thickness(7, 4);
        DetailsTitle.MaxWidth = 240;
        ObjectClass.MaxWidth = 180;
        ComparisonTable.Columns[0].Width = new DataGridLength(DefaultAttributeWidth);
        SetNavigationCollapsed(true);
        UpdateComparisonColumns();
        UpdateControls();
    }

    private string? leftSourcePath, rightSourcePath;

    internal void LockRevisionInputs(string? leftSource = null, string? rightSource = null)
    {
        leftSourcePath = leftSource;
        rightSourcePath = rightSource;
        fixedRevisions = true;
        RevisionHeader.IsVisible = true;
        ComparePaths.IsVisible = Swap.IsVisible = false;
        LeftPathInput.IsVisible = RightPathInput.IsVisible = OpenLeft.IsVisible = OpenRight.IsVisible = false;
    }

    internal void ReleaseFilesWhenIdle(IDisposable files)
    {
        if (busy) filesToRelease = files;
        else files.Dispose();
    }

    private async void OnOpenLeft(object? sender, RoutedEventArgs e)
    {
        if (busy || await PickFileAsync(Tr("diff.openLeftFile")) is not { } path) return;
        LeftPathInput.Text = path;
        await CompareInputsAsync();
    }

    private async void OnOpenRight(object? sender, RoutedEventArgs e)
    {
        if (busy || await PickFileAsync(Tr("diff.openRightFile")) is not { } path) return;
        RightPathInput.Text = path;
        await CompareInputsAsync();
    }

    private async Task<string?> PickFileAsync(string title)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return null;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            FileTypeFilter = [FilePickerFileTypes.All, new FilePickerFileType(Tr("common.unrealAsset")) { Patterns = ["*.uasset", "*.umap"] }],
        });
        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    private async void OnSwap(object? sender, RoutedEventArgs e)
    {
        if (busy) return;
        (LeftPathInput.Text, RightPathInput.Text) = (RightPathInput.Text, LeftPathInput.Text);
        await CompareInputsAsync(swap: true);
    }

    private async void OnComparePaths(object? sender, RoutedEventArgs e) => await CompareInputsAsync();
    // A host comparing materialized revisions must fetch them again from the
    // source. A history comparison still owns its own, independent pair.
    internal Func<Task>? ReloadSource { get; set; }

    private async void OnReload(object? sender, RoutedEventArgs e)
    {
        if (busy || disposed) return;
        if (historyFiles == null && ReloadSource is { } refresh) await refresh();
        else await CompareInputsAsync(reload: true);
    }

    private async void OnPathKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await CompareInputsAsync();
    }

    private void OnPathEdited(object? sender, TextChangedEventArgs e)
    {
        if (!ready || sender is not TextBox box) return;
        ShowPathError(box, ReferenceEquals(box, LeftPathInput) ? LeftPathError : RightPathError, null);
        UpdatePathControls();
    }

    private async Task CompareInputsAsync(bool reload = false, bool swap = false, OpenedFiles? opened = null,
        CancellationToken cancellationToken = default)
    {
        if (busy || disposed) return;
        var leftValid = TryReadPath(LeftPathInput, LeftPathError, out var before);
        var rightValid = TryReadPath(RightPathInput, RightPathError, out var after);
        if (!leftValid || !rightValid)
        {
            Status.Text = Tr("diff.fixPaths");
            (leftValid ? RightPathInput : LeftPathInput).Focus();
            return;
        }

        LeftPathInput.Text = before ?? "";
        RightPathInput.Text = after ?? "";
        var sameLeft = Identity.Equals(leftPath, before);
        var sameRight = Identity.Equals(rightPath, after);
        var reuseSwap = !reload && (swap || !sameLeft || !sameRight)
            && Identity.Equals(before, rightPath) && Identity.Equals(after, leftPath);
        if (opened is { } metadata)
        {
            leftVersion = new(metadata.LeftDisplay, metadata.CompareMissingSide && before == null && after != null);
            rightVersion = new(metadata.RightDisplay, metadata.CompareMissingSide && after == null && before != null);
            titleOverride = metadata.Title;
            textRevisions = metadata.IsText;
            inspectingRevision = metadata.Inspect;
            workingRight = metadata.WorkingRight;
        }
        else if (reuseSwap)
        {
            (leftVersion, rightVersion) = (rightVersion, leftVersion);
        }
        else if (!sameLeft || !sameRight)
        {
            if (!sameLeft || leftVersion?.Missing == true) leftVersion = null;
            if (!sameRight || rightVersion?.Missing == true) rightVersion = null;
            titleOverride = null;
        }

        if (reuseSwap) (left, right) = (right, left);
        await LoadAsync(before, after,
            reload || !reuseSwap && !sameLeft,
            reload || !reuseSwap && !sameRight, cancellationToken);
    }

    private static bool TryReadPath(TextBox input, TextBlock errorText, out string? path)
    {
        var text = input.Text?.Trim() ?? "";
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"')
            text = text[1..^1];

        path = null;
        string? error = null;
        if (text.Length > 0)
        {
            try
            {
                var candidate = Path.GetFullPath(text);
                if (File.Exists(candidate)) path = candidate;
                else error = Tr("diff.fileNotFound");
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
            {
                error = Tr("diff.badPath");
            }
        }

        ShowPathError(input, errorText, error);
        return error == null;
    }

    private static void ShowPathError(TextBox input, TextBlock message, string? error)
    {
        input.Classes.Set("pathInvalid", error != null);
        message.Text = error;
        message.IsVisible = error != null;
    }

    private async void OnExactChanged(object? sender, RoutedEventArgs e)
    {
        if (!ready || busy || result == null) return;
        await LoadAsync(leftPath, rightPath, false, false);
    }

    private static string[] DropFiles(DragEventArgs e) => (e.DataTransfer.TryGetFiles() ?? [])
        .Select(file => file.TryGetLocalPath()).OfType<string>().Where(File.Exists).Take(3).ToArray();

    private void OnDragOver(object? sender, DragEventArgs e) => HandleDragOver(e);

    internal void HandleDragOver(DragEventArgs e)
    {
        if (e.Handled) return;
        e.DragEffects = !fixedRevisions && !busy && DropFiles(e).Length is 1 or 2 ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object? sender, DragEventArgs e) => await HandleDropAsync(e);

    internal async Task HandleDropAsync(DragEventArgs e)
    {
        if (e.Handled) return;
        e.Handled = true;
        if (busy || fixedRevisions) return;
        var paths = DropFiles(e);
        if (paths.Length is < 1 or > 2) return;
        if (paths is [var before, var after])
        {
            LeftPathInput.Text = before;
            RightPathInput.Text = after;
        }
        else
        {
            var input = PickDropSide(e) ? LeftPathInput : RightPathInput;
            input.Text = paths[0];
        }
        await CompareInputsAsync();
    }

    private bool PickDropSide(DragEventArgs e)
    {
        if (new Rect(LeftPathPane.Bounds.Size).Contains(e.GetPosition(LeftPathPane))) return true;
        if (new Rect(RightPathPane.Bounds.Size).Contains(e.GetPosition(RightPathPane))) return false;
        var leftEmpty = string.IsNullOrWhiteSpace(LeftPathInput.Text);
        var rightEmpty = string.IsNullOrWhiteSpace(RightPathInput.Text);
        return leftEmpty != rightEmpty ? leftEmpty : e.GetPosition(RightPathPane).X < 0;
    }

    private async Task LoadAsync(string? before, string? after, bool reloadLeft, bool reloadRight,
        CancellationToken cancellationToken = default)
    {
        if (busy || disposed) return;
        using var linked = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken)
            : null;
        var token = linked?.Token ?? lifetime.Token;
        if (token.IsCancellationRequested) return;
        var newPair = !Identity.Equals(leftPath, before) || !Identity.Equals(rightPath, after);
        bool reopenGraph = !newPair && GraphHost.IsVisible;
        ClearGraph();
        var exact = Exact.IsChecked == true;
        leftPath = before;
        rightPath = after;
        UpdateFileCaptions();
        if (newPair || titleOverride != null) UpdateSessionTitle();
        var leftIsUnreal = !textRevisions && IsUnrealInput(before);
        var rightIsUnreal = !textRevisions && IsUnrealInput(after);
        if (textRevisions || before != null && !leftIsUnreal || after != null && !rightIsUnreal)
        {
            if (!newPair && !reloadLeft && !reloadRight && TextDocument != null) return;
            await LoadTextAsync(before, after, leftIsUnreal || rightIsUnreal, token);
            return;
        }

        LeaveTextMode();
        if (reloadLeft) left = null;
        if (reloadRight) right = null;
        var requestedLeft = left;
        var requestedRight = right;
        var compareLeftVersion = leftVersion;
        var compareRightVersion = rightVersion;
        if (newPair) collapsed.Clear();
        busy = true;
        RenderSummary(OverviewReport.Build(left, right, null, loading: true));
        Status.Text = Tr("diff.readingAssets");
        UpdateControls();

        try
        {
            var computed = await Task.Run(() =>
            {
                var l = requestedLeft ?? (before == null ? null : AssetSnapshotReader.Read(before, token));
                token.ThrowIfCancellationRequested();
                var r = inspectingRevision ? l : requestedRight ?? (after == null ? null : AssetSnapshotReader.Read(after, token));
                token.ThrowIfCancellationRequested();
                var comparisonLeft = CompareSnapshot(l, compareLeftVersion);
                var comparisonRight = CompareSnapshot(r, compareRightVersion);
                var analysis = comparisonLeft != null && comparisonRight != null
                    ? AssetSnapshotComparer.Analyze(comparisonLeft, comparisonRight, exact, token) : null;
                var report = OverviewReport.Build(comparisonLeft, comparisonRight, analysis);
                return (Left: l, Right: r, Result: analysis, Summary: report);
            }, token);
            if (disposed || token.IsCancellationRequested) return;
            left = computed.Left;
            right = computed.Right;
            result = computed.Result;
            if (newPair) forceSidebar = false;
            UpdateCompactNavigationRoots();
            ClearVisualPreview();
            visualPreview = AssetVisualSummary.Build(left, right, result, leftVersion?.Missing == true, rightVersion?.Missing == true);
            RenderVisualPreview();
            UpdateComparisonColumns();
            issues = SideIssues(Tr("diff.left"), left).Concat(SideIssues(Tr("diff.right"), right)).ToArray();
            var summary = computed.Summary;
            UpdateSessionTitle(summary);
            RenderSummary(summary);
            if (inspectingRevision) Headline.Text = Tr("diff.viewingRevision", leftVersion?.Display);
            Status.Text = inspectingRevision && result != null ? Tr("diff.objectCountSingle", result.Objects.Count)
                : result == null ? (issues.Count == 0 ? Tr("diff.pickLeftRightAssets") : Tr("diff.assetReadIssues"))
                : Tr("diff.objectRefChanges", result.Objects.Count, result.ExternalReferences.Count(change => DiffPresentation.Changed(change.Kind)));
            if (newPair) overviewRowKey = null;
            RefreshNavigation(newPair);
            if (reopenGraph) ShowGraph();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (disposed || token.IsCancellationRequested) return;
            ClearVisualPreview();
            result = null;
            compactRoots = [];
            issues = [ex.GetBaseException().Message];
            Status.Text = Tr("diff.compareFailed");
            RenderSummary(OverviewReport.Build(left, right, null) with
            {
                Headline = Tr("diff.cannotCompareAssets"),
                State = OverviewState.Incomplete,
                CanOpenDiagnostics = true,
            });
            RefreshNavigation();
        }
        finally
        {
            busy = false;
            ReleasePendingFiles();
            if (!disposed && !token.IsCancellationRequested) UpdateControls();
        }
    }

    private static IEnumerable<string> SideIssues(string side, AssetSnapshot? asset) =>
        (asset?.Issues ?? []).Select(issue => $"{side} · {issue}");

    private static AssetSnapshot? CompareSnapshot(AssetSnapshot? snapshot, SessionVersion? version) =>
        snapshot ?? (version?.Missing == true ? MissingVersion : null);

    private static string? FileDisplay(string? path, SessionVersion? version) =>
        version?.Display ?? (version?.Missing == true ? MissingVersion.FilePath : Path.GetFileName(path));

    private void UpdateFileCaptions()
    {
        var before = leftSourcePath ?? SourcePath(leftPath, leftVersion);
        var after = rightSourcePath ?? SourcePath(rightPath, rightVersion);
        SetFileCaption(LeftFileName, leftPath, leftVersion);
        SetFileCaption(RightFileName, rightPath, rightVersion);
        if (leftSourcePath != null) ToolTip.SetTip(LeftFileName, leftSourcePath);
        if (rightSourcePath != null) ToolTip.SetTip(RightFileName, rightSourcePath);
        AttachCopyMenu(LeftFileName, before);
        AttachCopyMenu(RightFileName, after);
        AttachCopyMenu(AssetTitle, inspectingRevision ? before : after ?? before);
    }

    private void AttachCopyMenu(SelectableTextBlock label, string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            label.ContextMenu = null;
            return;
        }

        var selection = new MenuItem { Header = Tr("diff.copySelection") };
        var name = new MenuItem { Header = Tr("common.copyFileName") };
        var file = new MenuItem { Header = Tr("diff.copyPath") };
        var menu = new ContextMenu { Items = { selection, name, file } };
        menu.Opening += (_, _) => selection.IsVisible = !string.IsNullOrEmpty(label.SelectedText);
        selection.Click += async (_, _) => await CopyAsync(label.SelectedText, Tr("diff.copiedSelection"));
        name.Click += async (_, _) => await CopyAsync(Path.GetFileName(path), Tr("diff.copiedFileName"));
        file.Click += async (_, _) => await CopyAsync(path, Tr("diff.copiedPath"));
        label.ContextMenu = menu;
    }
    private void SetFileCaption(TextBlock caption, string? path, SessionVersion? version)
    {
        var display = FileDisplay(path, version);
        caption.Text = CaptionText(display);
        ToolTip.SetTip(caption, version?.Display ?? path ?? display);
    }

    /// <summary>
    /// Keeps both sides of the path header shaped the same way: file name first, then a quiet
    /// revision or state suffix. The full depot path stays in the tooltip.
    /// </summary>
    private static string? CaptionText(string? display)
    {
        if (string.IsNullOrEmpty(display)) return display;
        var suffix = display.IndexOf('（');
        var revision = Math.Max(display.LastIndexOf('#'), display.LastIndexOf("@=", StringComparison.Ordinal));
        var split = suffix > 0 ? suffix : revision;
        if (split <= 0) return display;
        var name = Path.GetFileName(display[..split]);
        return string.IsNullOrEmpty(name) ? display : $"{name}  {display[split..]}";
    }

    private void UpdateSessionTitle(OverviewReport? report = null)
    {
        var fileTitle = textMode ? TextFileName(rightPath, rightVersion) ?? TextFileName(leftPath, leftVersion)
            : Path.GetFileName(rightPath ?? leftPath);
        var next = titleOverride ?? (leftPath == null && rightPath == null ? Tr("diff.newCompare")
            : report?.Title ?? fileTitle ?? Tr("diff.assetCompare"));
        if (SessionTitle == next) return;
        SessionTitle = next;
    }

    private void UpdateControls()
    {
        OpenLeft.IsEnabled = OpenRight.IsEnabled = !busy;
        LeftPathInput.IsEnabled = RightPathInput.IsEnabled = !busy;
        UpdatePathControls();
        CopyInfo.IsEnabled = !busy && (textMode ? textLoaded : left != null || right != null);
        Previous.IsEnabled = Next.IsEnabled = !busy && (textMode ? textLoaded && (textStatistics?.Changes > 0 || textStatistics == null && textChanged) : differenceOrder.Count > 0);
        UpdateDifferencePosition();
        Exact.IsEnabled = !busy && result != null;
        Graphs.IsVisible = !textMode && (left?.IsReadable == true || right?.IsReadable == true);
        Graphs.IsEnabled = !busy;
        LayoutChoice.IsVisible = !inspectingRevision && (textMode
            ? TextDocument is { } document && document.LeftText != null && document.RightText != null
            : result != null && left != null && right != null && !singleRevisionColumn);
        if (LayoutChoice.IsVisible) QueueLayoutUpdate();
        ChangesOnly.IsVisible = !textMode && !inspectingRevision;
        TextChangesOnly.IsVisible = textMode && !inspectingRevision;
        Progress.IsVisible = busy;
    }

    private void OnGraphs(object? sender, RoutedEventArgs e) => ShowGraph();

    private void ShowGraph()
    {
        if (disposed || textMode || left?.IsReadable != true && right?.IsReadable != true) return;
        if (GraphHost.Content == null)
        {
            var graph = new AssetGraphView(left, right, result, inspectingRevision || result == null);
            graph.ReturnRequested += OnGraphReturn;
            GraphHost.Content = graph;
        }
        SetGraphVisible(true);
    }

    private void OnGraphReturn(OverviewTarget? target)
    {
        SetGraphVisible(false);
        if (target != null) Reveal(target);
        else Graphs.Focus();
    }

    private void SetGraphVisible(bool visible)
    {
        if (GraphHost.IsVisible == visible) return;
        ComparisonToolbar.IsVisible = ComparisonContent.IsVisible = ComparisonFooter.IsVisible = SummaryBar.IsVisible = !visible;
        GraphHost.IsVisible = visible;
    }

    private void ClearGraph()
    {
        if (GraphHost.Content is not AssetGraphView graph) return;
        SetGraphVisible(false);
        graph.ReturnRequested -= OnGraphReturn;
        GraphHost.Content = null;
        graph.Dispose();
    }

    private void UpdatePathControls()
    {
        var hasInput = !string.IsNullOrWhiteSpace(LeftPathInput.Text) || !string.IsNullOrWhiteSpace(RightPathInput.Text);
        var hasLoadedPath = leftPath != null || rightPath != null;
        ComparePaths.IsEnabled = !busy && (hasInput || hasLoadedPath);
        Swap.IsEnabled = !busy && hasInput;
        Reload.IsEnabled = !busy && hasLoadedPath;
    }

    private void RenderSummary(OverviewReport report)
    {
        overviewRows = report.Rows;
        AssetTitle.Text = report.Title;
        AssetBadges.Children.Clear();
        // A shelf and its predecessor may both be staged under a file name
        // ending in the same base revision. Prefer explicit version specs.
        var revision = inspectingRevision ? DiffInteraction.Revision(leftVersion?.Display) :
            fixedRevisions && (leftVersion?.Display != null || rightVersion?.Display != null)
                ? DiffInteraction.RevisionPair(leftVersion?.Display, rightVersion?.Display) : report.Context.Revision;
        if (revision != null) AssetBadges.Children.Add(CreateBadge(revision));
        if (report.Context.Map is { } map)
            AssetBadges.Children.Add(CreateBadge(Tr("diff.mapBadge", map), report.Context.MapTooltip));
        Headline.Text = report.Headline;
        OpenDiagnostics.IsVisible = report.CanOpenDiagnostics;
        SummaryEntries.Children.Clear();

        var rows = report.Rows;
        var total = rows.Count;
        foreach (var row in rows.Take(total > 4 ? 3 : 4))
            AddSummaryAction($"{row.Label}  {row.Text}", row.Tooltip ?? row.Text, () => OpenOverviewRow(row.Row));
        if (total > 4)
        {
            if (singleRevisionColumn)
                AddSummaryAction(Tr("diff.moreChanges", total - 3), Tr("diff.revealNext"), () => Reveal(rows[3].Target));
            else
                AddSummaryAction(Tr("diff.viewAll", total), Tr("diff.overview"), () => ShowOverview(clearSearch: true));
        }

        void AddSummaryAction(string label, string tip, Action action)
        {
            var button = new Button
            {
                Content = CreateBadge(label, tip, 310),
                Padding = new Thickness(0),
                MinWidth = 0,
                MinHeight = 0,
                VerticalAlignment = VerticalAlignment.Center,
                Classes = { "contentButton", "buttonQuiet", "diffBadgeAction" },
            };
            AutomationProperties.SetName(button, label);
            ToolTip.SetTip(button, tip);
            button.Click += (_, _) => action();
            SummaryEntries.Children.Add(button);
        }
    }

    private static Border CreateBadge(string text, string? tooltip = null, double maxWidth = 210)
    {
        var badge = new Border
        {
            Classes = { "diffBadge" },
            Child = new TextBlock
            {
                Text = text,
                Classes = { "textMeta" },
                MaxWidth = maxWidth,
                TextTrimming = TextTrimming.CharacterEllipsis,
            },
        };
        ToolTip.SetTip(badge, tooltip ?? text);
        return badge;
    }

    private void OnOpenDiagnostics(object? sender, RoutedEventArgs e)
    {
        SetGraphVisible(false);
        ShowDiagnostics();
        var target = diagnosticNav.Values.FirstOrDefault(node => node.Kind == NavigationKind.ReadIssues)
            ?? diagnosticNav.Values.FirstOrDefault(node => node.Fields.Any(DiffPresentation.Changed))
            ?? diagnosticNav.Values.FirstOrDefault(node => node.ChangeCount > 0)
            ?? diagnosticNav.Values.FirstOrDefault();
        if (target != null) Select(target, null);
    }

    private void OnToggleNavigation(object? sender, RoutedEventArgs e) => ToggleNavigation();

    private void ToggleNavigation()
    {
        if (externalNavigation) return;
        if (compactNavigation)
        {
            forceSidebar = true;
            SetNavigationCollapsed(false);
            return;
        }
        if (!navigationCollapsed && compactRoots.Count > 0 && selected?.Diagnostic != true)
        {
            forceSidebar = false;
            ApplyNavigationMode();
            return;
        }
        SetNavigationCollapsed(!navigationCollapsed);
    }

    private void OnDiagnosticsExpanded(object? sender, RoutedEventArgs e)
    {
        if (!ready) return;
        if (DiagnosticsExpander.IsExpanded) EnsureDiagnosticTree();
        UpdateNavigationScope();
        NavigationStateChanged?.Invoke();
    }

    private void ShowDiagnostics()
    {
        if (!externalNavigation)
        {
            forceSidebar = true;
            SetNavigationCollapsed(false);
        }
        EnsureDiagnosticTree();
        DiagnosticsExpander.IsExpanded = true;
    }

    private void UpdateNavigationScope()
    {
        // The overview and details show the same changes. F7 cycles through the current view only.
        var targets = selected is { Kind: NavigationKind.Overview } overview
            ? overview.OverviewRows.Select(row => new ChangeTarget(false, overview.Id, row.Key))
            : DifferenceOrder(businessRoots);
        if (DiagnosticsExpander.IsExpanded && selected?.Kind != NavigationKind.Overview)
            targets = targets.Concat(DifferenceOrder(diagnosticRoots));
        differenceOrder = targets.ToArray();
        UpdateDifferencePosition();
    }

    private void SetNavigationCollapsed(bool collapsed)
    {
        if (collapsed && !navigationCollapsed && NavigationPane.Width > 0)
            navigationWidth = new GridLength(NavigationPane.Width);
        navigationCollapsed = collapsed;
        ApplyNavigationMode();
    }

    private void UpdateCompactNavigationRoots()
    {
        compactRoots = [];
        if (result == null || NeedsObjectTree(left) || NeedsObjectTree(right)) return;

        var (roots, _) = DiffPresentation.Navigation(result, diagnostic: false, onlyChanges: false, query: "", issues: []);
        var objects = roots.Where(node => node.Kind == NavigationKind.Object).Take(2).ToArray();
        if (objects is not [var primary] || primary.Children.Count != 0) return;

        var mainClass = ClassLeaf(right?.MainClassPath ?? left?.MainClassPath);
        var hasPrimaryProfile = mainClass.StartsWith("Material", StringComparison.OrdinalIgnoreCase)
            || mainClass.StartsWith("Texture", StringComparison.OrdinalIgnoreCase)
            || mainClass.EndsWith("DataTable", StringComparison.OrdinalIgnoreCase);
        if (hasPrimaryProfile && !Identity.Equals(ClassLeaf(primary.Source?.ClassPath), mainClass)) return;
        compactRoots = roots;

        static bool NeedsObjectTree(AssetSnapshot? snapshot)
        {
            if (snapshot == null) return false;
            var type = ClassLeaf(snapshot.MainClassPath);
            return snapshot.IsExternalActor || snapshot.Actors.Count > 0
                || type.EndsWith("Actor", StringComparison.OrdinalIgnoreCase)
                || type.Contains("Blueprint", StringComparison.OrdinalIgnoreCase)
                || type is "World" or "Level";
        }

        static string ClassLeaf(string? path) => path == null ? "" : path[(path.LastIndexOf('.') + 1)..];
    }

    private void ApplyNavigationMode()
    {
        if (externalNavigation)
        {
            compactNavigation = false;
            CompactNavigationBar.IsVisible = false;
            NavigationPane.Width = 0;
            NavigationPane.IsVisible = false;
            NavigationRail.IsVisible = false;
            NavigationSplitter.IsVisible = false;
            NavigationSplitterColumn.Width = 0;
            NavigationSplitterColumn.IsVisible = false;
            UpdateDetailsMargin();
            return;
        }
        compactNavigation = CompactAvailable && selected?.Diagnostic != true;
        if (compactNavigation)
        {
            if (DiagnosticsExpander.IsExpanded) DiagnosticsExpander.IsExpanded = false;
            NavigationPane.Width = 0;
            NavigationPane.IsVisible = false;
            NavigationRail.IsVisible = false;
            NavigationSplitter.IsVisible = false;
            NavigationSplitterColumn.Width = 0;
            CompactNavigationBar.IsVisible = true;
            RebuildCompactNavButtons();
        }
        else
        {
            CompactNavigationBar.IsVisible = false;
            NavigationPane.Width = navigationCollapsed ? 0 : Math.Max(navigationWidth.Value, 168);
            NavigationPane.IsVisible = !navigationCollapsed;
            NavigationRail.IsVisible = navigationCollapsed;
            NavigationSplitter.IsVisible = !navigationCollapsed;
            NavigationSplitterColumn.Width = navigationCollapsed ? 0 : 6;
        }
        UpdateDetailsMargin();
    }

    private void UpdateDetailsMargin() =>
        DetailsGrid.Margin = new Thickness(NavigationPane.IsVisible || NavigationRail.IsVisible ? (sidePeekLayout ? 6 : 10) : 0, 0, 0, 0);

    private void RebuildCompactNavButtons()
    {
        CompactNavigationBar.Children.Clear();
        if (!compactNavigation) return;

        foreach (var node in compactRoots)
        {
            var isCurrent = selected != null && !selected.Diagnostic && Identity.Equals(selected.Id, node.Id);
            var button = new Button
            {
                Content = businessNav.GetValueOrDefault(node.Id)?.Label ?? node.Label,
                Classes = { "contentButton", isCurrent ? "buttonPrimary" : "buttonQuiet", "buttonSmall" },
            };
            if (node.Source != null)
                ToolTip.SetTip(button, $"{node.Source.Name}\n{node.Source.ClassPath}");
            button.Click += (_, _) => RestoreFocus(new(node.Id, false, null));
            CompactNavigationBar.Children.Add(button);
        }

        var sidebar = new Button
        {
            Content = Tr("diff.objectNav"),
            Classes = { "contentButton", "buttonQuiet", "buttonSmall" },
        };
        ToolTip.SetTip(sidebar, Tr("diff.expandNavTip"));
        sidebar.Click += OnToggleNavigation;
        CompactNavigationBar.Children.Add(sidebar);

        var diagChanges = result?.Summary.DiagnosticChanges ?? 0;
        var diagLabel = diagChanges > 0 ? Tr("diff.diagnosticsCount", diagChanges) : Tr("common.engineDiagnostics");
        var diagBtn = new Button
        {
            Content = diagLabel,
            Classes = { "contentButton", "buttonQuiet", "buttonSmall" },
        };
        diagBtn.Click += OnOpenDiagnostics;
        CompactNavigationBar.Children.Add(diagBtn);
    }

    private void UpdateComparisonColumns()
    {
        var singleAdded = leftVersion?.Missing == true && right != null;
        var singleRemoved = rightVersion?.Missing == true && left != null;
        var singleSide = singleAdded || singleRemoved || inspectingRevision;

        if (singleRevisionColumn != singleSide)
        {
            singleRevisionColumn = singleSide;
            ComparisonTable.Columns[0].Width = new DataGridLength(DefaultAttributeWidth);
        }
        ComparisonTable.Columns[1].IsVisible = !ShowUnifiedValues && !singleAdded;
        ComparisonTable.Columns[2].IsVisible = !ShowUnifiedValues && !singleRemoved && !inspectingRevision;
        ComparisonTable.Columns[3].IsVisible = ShowUnifiedValues;
        ComparisonTable.Columns[1].Header = inspectingRevision ? Tr("diff.revisionContent") : singleRemoved ? Tr("diff.deletedAssetValue") : Tr("diff.leftValue");
        ComparisonTable.Columns[2].Header = singleAdded ? Tr("diff.addedAssetValue") : Tr("diff.rightValue");
        AutomationProperties.SetName(ComparisonTable, ShowUnifiedValues ? Tr("diff.unifiedCompare") : Tr("diff.propertyCompare"));

        if (fixedRevisions)
        {
            LeftPathPane.IsVisible = !singleAdded;
            RightPathPane.IsVisible = !singleRemoved && !inspectingRevision;
            RevisionHeader.Text = inspectingRevision ? Tr("diff.singleRevision") : singleAdded ? Tr("diff.addedAsset") : singleRemoved ? Tr("diff.deletedAsset") : Tr("diff.compareRevisions");
        }
        SyncRevisionHeaderWidths();
    }

    private void SyncRevisionHeaderWidths()
    {
        var revisions = PathHeaderGrid.ColumnDefinitions;
        var columns = ComparisonTable.Columns;
        if (revisions.Count < 3 || columns.Count < 3) return;

        if (textMode)
        {
            SetWidth(revisions[0], fixedRevisions ? new GridLength(0) : GridLength.Auto);
            var boundary = (TextDiffSlot.Child as TextComparisonView)?.SplitBoundary;
            SetWidth(revisions[1], fixedRevisions && !textUnifiedLayout && boundary is double center && ValidWidth(center)
                ? new GridLength(center) : new GridLength(1, GridUnitType.Star));
            SetWidth(revisions[2], new GridLength(1, GridUnitType.Star));
            return;
        }

        if (ShowUnifiedValues)
        {
            SetWidth(revisions[0], GridLength.Auto);
            SetWidth(revisions[1], new GridLength(1, GridUnitType.Star));
            SetWidth(revisions[2], new GridLength(1, GridUnitType.Star));
            return;
        }

        var showLeft = LeftPathPane.IsVisible;
        var showRight = RightPathPane.IsVisible;
        var attributeWidth = columns[0].ActualWidth;
        var leftWidth = showLeft ? columns[1].ActualWidth : 0;
        var rightWidth = showRight ? columns[2].ActualWidth : 0;
        if (ComparisonTable.IsEffectivelyVisible && ComparisonTable.Bounds.Width > 0
            && showLeft == columns[1].IsVisible && showRight == columns[2].IsVisible
            && ValidWidth(attributeWidth) && (!showLeft || ValidWidth(leftWidth)) && (!showRight || ValidWidth(rightWidth)))
        {
            SetWidth(revisions[0], new GridLength(attributeWidth));
            SetWidth(revisions[1], new GridLength(leftWidth));
            SetWidth(revisions[2], new GridLength(rightWidth));
            return;
        }

        // Keep editable paths available when there are no rows to measure.
        var headerWidth = PathHeaderGrid.Bounds.Width;
        var fallback = !fixedRevisions && headerWidth > 0 ? Math.Min(DefaultAttributeWidth, headerWidth / 2) : DefaultAttributeWidth;
        SetWidth(revisions[0], new GridLength(fallback));
        SetWidth(revisions[1], showLeft ? new GridLength(1, GridUnitType.Star) : new GridLength(0));
        SetWidth(revisions[2], showRight ? new GridLength(1, GridUnitType.Star) : new GridLength(0));

        static bool ValidWidth(double value) => double.IsFinite(value) && value > 0;

        static void SetWidth(ColumnDefinition column, GridLength width)
        {
            var current = column.Width;
            if (current.GridUnitType != width.GridUnitType || Math.Abs(current.Value - width.Value) > 0.05)
                column.Width = width;
        }
    }

    private void ClearVisualPreview()
    {
        ThumbnailHost.Children.Clear();
        VisualFactsList.Children.Clear();
        visualPreview?.LeftThumbnail?.Dispose();
        visualPreview?.RightThumbnail?.Dispose();
        visualPreview = null;
        VisualPreviewCard.IsVisible = false;
    }

    private void RenderVisualPreview()
    {
        if (visualPreview == null || !visualPreview.HasAny)
        {
            VisualPreviewCard.IsVisible = false;
            return;
        }

        if (visualPreview.LeftThumbnail != null && visualPreview.RightThumbnail != null
            && !visualPreview.SingleSideAdded && !visualPreview.SingleSideRemoved)
        {
            ThumbnailHost.Children.Add(CreateThumbnailBox(visualPreview.LeftThumbnail, visualPreview.LeftThumbnailCaption!));
            ThumbnailHost.Children.Add(new TextBlock
            {
                Text = "→",
                VerticalAlignment = VerticalAlignment.Center,
                Classes = { "textMeta" },
            });
            ThumbnailHost.Children.Add(CreateThumbnailBox(visualPreview.RightThumbnail, visualPreview.RightThumbnailCaption!));
        }
        else if ((visualPreview.RightThumbnail ?? visualPreview.LeftThumbnail) is { } singleThumb)
        {
            ThumbnailHost.Children.Add(CreateThumbnailBox(singleThumb, visualPreview.ThumbnailCaption!));
        }
        ThumbnailHost.IsVisible = ThumbnailHost.Children.Count > 0;

        VisualSectionTitle.Text = visualPreview.SectionTitle ?? Tr("diff.assetPreview");
        VisualSectionTitle.IsVisible = visualPreview.Facts.Count > 0;
        foreach (var fact in visualPreview.Facts)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(new TextBlock
            {
                Text = fact.Label,
                Classes = { "textMeta" },
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (fact.LeftSwatch is { } leftColor && !visualPreview.SingleSideAdded)
                row.Children.Add(CreateSwatch(leftColor));
            if (fact.LeftSwatch != null && fact.RightSwatch != null && !visualPreview.SingleSideAdded && !visualPreview.SingleSideRemoved)
                row.Children.Add(new TextBlock { Text = "→", Classes = { "textMeta" }, VerticalAlignment = VerticalAlignment.Center });
            if (fact.RightSwatch is { } rightColor && !visualPreview.SingleSideRemoved)
                row.Children.Add(CreateSwatch(rightColor));
            row.Children.Add(new TextBlock
            {
                Text = fact.Value,
                Classes = { "textFieldLabel" },
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 340,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var chip = new Border
            {
                Padding = new Thickness(8, 4),
                BorderThickness = new Thickness(1),
                Child = row,
            };
            chip.Bind(Border.BackgroundProperty, this.GetResourceObservable("BgSurfaceBrush"));
            chip.Bind(Border.BorderBrushProperty, this.GetResourceObservable("BorderSubtleBrush"));
            if (!string.IsNullOrWhiteSpace(fact.Tooltip))
                ToolTip.SetTip(chip, fact.Tooltip);
            VisualFactsList.Children.Add(chip);
        }
        VisualFactsHost.IsVisible = visualPreview.Facts.Count > 0;
        VisualPreviewCard.IsVisible = ThumbnailHost.IsVisible || VisualFactsHost.IsVisible;

        static Control CreateThumbnailBox(Avalonia.Media.Imaging.Bitmap bitmap, string caption)
        {
            var stack = new StackPanel { Spacing = 3, HorizontalAlignment = HorizontalAlignment.Center };
            var frame = new Border
            {
                Width = 84,
                Height = 84,
                ClipToBounds = true,
                Background = new SolidColorBrush(Color.FromRgb(24, 26, 30)),
                Child = new Image { Source = bitmap, Stretch = Stretch.Uniform },
            };
            stack.Children.Add(frame);
            stack.Children.Add(new TextBlock
            {
                Text = caption,
                Classes = { "textMeta" },
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            return stack;
        }

        static Control CreateSwatch(Color color) => new Border
        {
            Width = 14,
            Height = 14,
            Background = new SolidColorBrush(color),
            BorderBrush = new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    private void OnFiltersChanged(object? sender, RoutedEventArgs e)
    {
        if (!ready || busy) return;
        if (textMode)
        {
            if (SharedTextEditor is { } editor) editor.HideUnchanged = HideUnchangedText;
            return;
        }
        RefreshNavigation();
    }

    private void OnSearchChanged(object? sender, TextChangingEventArgs e)
    {
        if (ready && !busy) RefreshNavigation();
    }

    private void RefreshNavigation(bool newPair = false)
    {
        var previousNode = newPair ? null : selected?.Id;
        var previousDiagnostic = selected?.Diagnostic == true;
        var previousRow = ComparisonTable.SelectedItem as ComparisonRow;

        var (businessNodes, businessIndex) = DiffPresentation.Navigation(result, diagnostic: false, OnlyChanges, Query, issues);
        if (!singleRevisionColumn && OnlyChanges && result != null &&
            DiffPresentation.BuildOverview(overviewRows, Query) is { } overview)
        {
            businessIndex.Add(overview.Id, overview);
            businessNodes = [overview, .. businessNodes];
        }
        businessRoots = businessNodes;
        businessNav = businessIndex;
        diagnosticNavigationReady = false;
        diagnosticRoots = [];
        diagnosticNav = new(Identity);
        businessItems.Clear();
        diagnosticItems.Clear();

        selecting = true;
        Objects.ItemsSource = businessRoots.Select(node => CreateTreeItem(node, businessItems)).ToArray();
        DiagnosticObjects.ItemsSource = null;
        selecting = false;

        var diagChanges = result?.Summary.DiagnosticChanges ?? 0;
        ToolTip.SetTip(DiagnosticsExpander, issues.Count > 0
            ? Tr("diff.diffAndIssueCount", diagChanges, issues.Count)
            : diagChanges > 0 ? Tr("diff.diffCount", diagChanges) : null);
        var searchMayOpenDiagnostics = !CompactAvailable && Query.Length > 0 && businessRoots.Count == 0;
        if (DiagnosticsExpander.IsExpanded)
            EnsureDiagnosticTree();
        else if (previousDiagnostic || searchMayOpenDiagnostics)
            EnsureDiagnosticNavigation();
        if (searchMayOpenDiagnostics && diagnosticRoots.Count > 0)
            ShowDiagnostics();

        if (previousNode != null && (previousDiagnostic ? diagnosticNav : businessNav).TryGetValue(previousNode, out var previous))
            Select(previous, previousRow?.Key);
        else if (businessNav.TryGetValue(DiffPresentation.Overview, out var initial))
            Select(initial, null);
        else if (!newPair && !OnlyChanges && previousRow?.Target is { } target
            && businessNav.TryGetValue(TargetId(target), out var detail))
            Select(detail, target.FieldKey);
        else if (newPair && overviewRows.FirstOrDefault()?.Target is { } first
            && businessNav.TryGetValue(TargetId(first), out var firstNode))
            Select(firstNode, first.FieldKey);
        else if ((businessNav.Values.FirstOrDefault(node => node.Fields.Any(DiffPresentation.Changed)) ??
                  (inspectingRevision ? businessNav.Values.FirstOrDefault(node => node.Fields.Count > 0) : null) ??
                  businessRoots.FirstOrDefault(node => node.ChangeCount > 0) ?? businessRoots.FirstOrDefault() ??
                  (!CompactAvailable && DiagnosticsExpander.IsExpanded ? diagnosticRoots.FirstOrDefault() : null)) is { } fallback)
            Select(fallback, null);
        else
            ShowDetails(null, null);
        UpdateNavigationScope();
        ApplyNavigationMode();
        UpdateControls();
        NavigationStateChanged?.Invoke();
    }

    private void EnsureDiagnosticNavigation()
    {
        if (diagnosticNavigationReady) return;
        (diagnosticRoots, diagnosticNav) = DiffPresentation.Navigation(result, diagnostic: true, OnlyChanges, Query, issues);
        diagnosticNavigationReady = true;
    }

    private void EnsureDiagnosticTree()
    {
        EnsureDiagnosticNavigation();
        if (DiagnosticObjects.ItemsSource != null) return;

        var wasSelecting = selecting;
        selecting = true;
        DiagnosticObjects.ItemsSource = diagnosticRoots.Select(node => CreateTreeItem(node, diagnosticItems)).ToArray();
        selecting = wasSelecting;
    }

    private static TreeViewItem CreateTreeItem(NavigationNode node, Dictionary<string, TreeViewItem> cache)
    {
        // Expand the root and collapse groups by default so dozens of similar child objects don't fill the screen on opening.
        var item = new TreeViewItem
        {
            Header = node.Label,
            DataContext = node,
            IsExpanded = node.Parent == null && node.Kind != NavigationKind.Group,
        };
        if (node.Source != null)
            ToolTip.SetTip(item, $"{node.Source.Name}\n{node.Source.ClassPath}");
        else if (node.Kind == NavigationKind.Group)
            ToolTip.SetTip(item, Tr("diff.virtualGroup", node.Children.Count));
        item.ItemsSource = node.Children.Select(child => CreateTreeItem(child, cache)).ToArray();
        cache.Add(node.Id, item);
        return item;
    }

    private void OnBusinessObjectSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (selecting || Objects.SelectedItem is not TreeViewItem { DataContext: NavigationNode node }) return;
        selecting = true;
        DiagnosticObjects.SelectedItem = null;
        selecting = false;
        ShowDetails(node, null);
    }

    private void OnDiagnosticObjectSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (selecting || DiagnosticObjects.SelectedItem is not TreeViewItem { DataContext: NavigationNode node }) return;
        selecting = true;
        Objects.SelectedItem = null;
        selecting = false;
        ShowDetails(node, null);
    }

    private static string TargetId(OverviewTarget target) => target.Section switch
    {
        DiffSection.Attachment => DiffPresentation.Attachments,
        DiffSection.ExternalReferences => AssetSnapshotComparer.ExternalReferencesViewId,
        _ => target.ObjectId,
    };

    private void Reveal(OverviewTarget target)
    {
        if (busy) return;
        if (!CanReveal() && Query.Length != 0) Search.Text = "";
        if (!CanReveal() && OnlyChanges) ChangesOnly.IsChecked = false;
        if (businessNav.TryGetValue(TargetId(target), out var node)) Select(node, target.FieldKey);

        bool CanReveal()
        {
            if (!businessNav.TryGetValue(TargetId(target), out var candidate)) return false;
            if (target.FieldKey == null) return true;
            return candidate.Kind switch
            {
                NavigationKind.References => DiffPresentation.References(result, OnlyChanges, Query).Any(change => change.Id == target.FieldKey),
                NavigationKind.Attachments => candidate.AttachmentView?.ChangeRows.ContainsKey(target.FieldKey) == true,
                _ => candidate.Fields.Any(field => field.Key == target.FieldKey),
            };
        }
    }

    private void Select(NavigationNode node, string? rowKey)
    {
        selecting = true;
        var items = node.Diagnostic ? diagnosticItems : businessItems;
        var tree = node.Diagnostic ? DiagnosticObjects : Objects;
        var otherTree = node.Diagnostic ? Objects : DiagnosticObjects;
        if (node.Diagnostic) ShowDiagnostics();
        otherTree.SelectedItem = null;
        for (var ancestor = node.Parent; ancestor != null; ancestor = ancestor.Parent)
            if (items.TryGetValue(ancestor.Id, out var item)) item.IsExpanded = true;
        TreeViewItem? container = null;
        if (items.TryGetValue(node.Id, out container)) tree.SelectedItem = container;
        selecting = false;
        // Auto-scroll calculates the offset using positions before expansion. Groups start collapsed, so the selected item is often in a newly expanded group.
        if (container != null) TreeReveal.Reveal(container);
        if (VisibleRow(node, ResolveRowKey(node, rowKey)) is { } target && (!target.CanExpand || target.Expanded))
        {
            SelectDetailRow(target);
            return;
        }
        ShowDetails(node, rowKey);
    }

    private ComparisonRow? VisibleRow(NavigationNode node, string? rowKey) =>
        rowKey != null && ReferenceEquals(selected, node) && ComparisonTable.ItemsSource is IReadOnlyList<ComparisonRow> rows
            ? rows.FirstOrDefault(row => row.Key == rowKey)
            : null;

    private void ShowDetails(NavigationNode? node, string? rowKey)
    {
        var nodeChanged = !ReferenceEquals(selected, node);
        var overview = node?.Kind == NavigationKind.Overview;
        var scopeChanged = (selected?.Kind == NavigationKind.Overview) != overview;
        var useDefaultWidth = ComparisonTable.Columns[0].Width.Value == DefaultAttributeWidth;
        selected = node;
        if (scopeChanged && useDefaultWidth) ComparisonTable.Columns[0].Width = new DataGridLength(DefaultAttributeWidth);
        if (compactNavigation && nodeChanged) RebuildCompactNavButtons();
        if (externalNavigation && nodeChanged) NavigationStateChanged?.Invoke();
        VisualPreviewCard.IsVisible = visualPreview?.HasAny == true && node?.Diagnostic != true;
        DetailsTitle.Text = node?.Name ?? Tr("diff.sideBySide");
        ObjectClass.Text = overview ? Tr("diff.doubleClickDetails") : node?.Source?.ClassPath;
        BackToOverview.IsVisible = !overview && !singleRevisionColumn && overviewRows.Count > 0;
        HideNoise.IsVisible = node?.Kind == NavigationKind.Group;
        rowKey = ResolveRowKey(node, rowKey);
        ComparisonTable.Columns[0].Header = node?.AttachmentView == null ? Tr("diff.propertySource") : Tr("diff.attachments");
        var rows = DetailRows(node, rowKey, OnlyChanges, Query, collapsed);
        if (scopeChanged) UpdateNavigationScope();
        ComparisonTable.ItemsSource = rows;
        ComparisonTable.IsVisible = rows.Count > 0;
        EmptyDetails.IsVisible = rows.Count == 0;
        EmptyDetails.Text = node?.Kind switch
        {
            NavigationKind.Attachments => Query.Length == 0 ? Tr("diff.attachmentsSame") : Tr("diff.noMatchingAttachments"),
            _ when result == null => Tr("diff.pasteOrOpen"),
            _ when inspectingRevision => Query.Length > 0 ? Tr("diff.noMatchingFields") : Tr("diff.noProperties"),
            _ => Tr("diff.noFieldDiffs"),
        };
        if (rowKey == null || rows.FirstOrDefault(row => row.Key == rowKey) is not { } target) return;
        SelectDetailRow(target);
    }

    private void SelectDetailRow(ComparisonRow target)
    {
        ComparisonTable.SelectedItem = target;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(ComparisonTable.SelectedItem, target) && ComparisonTable.Columns.Count > 0)
                ComparisonTable.ScrollIntoView(target, ComparisonTable.Columns[0]);
        }, DispatcherPriority.Loaded);
    }

    private static string? ResolveRowKey(NavigationNode? node, string? rowKey) =>
        rowKey != null && node?.AttachmentView?.ChangeRows.TryGetValue(rowKey, out var attachmentKey) == true
            ? attachmentKey
            : rowKey;

    private IReadOnlyList<ComparisonRow> DetailRows(NavigationNode? node, string? rowKey, bool onlyChanges, string query,
        ISet<(string Object, string Branch)> collapsedBranches) => node?.Kind switch
    {
        NavigationKind.Overview => node.OverviewRows,
        NavigationKind.References => DiffPresentation.References(result, onlyChanges, query).Select(DiffPresentation.ReferenceRow).ToArray(),
        NavigationKind.Attachments => DiffPresentation.AttachmentRows(node.AttachmentView, rowKey, collapsedBranches),
        NavigationKind.ReadIssues => issues.Select(DiffPresentation.IssueRow).ToArray(),
        NavigationKind.Object => DiffPresentation.FieldRows(node, rowKey, collapsedBranches),
        NavigationKind.Group => DiffPresentation.GroupSummaryRows(node, hideNoise, collapsedBranches, expandedFolds),
        _ => [],
    };

    private void OnToggleGroup(object? sender, RoutedEventArgs e)
    {
        if (selected is not { } node || sender is not Button { DataContext: ComparisonRow { Group: { } group } }) return;
        var id = (node.Id, group);
        // Track collapsible rows in a separate set because they start collapsed while regular branches start expanded.
        var set = group.StartsWith("fold:", StringComparison.Ordinal) ? expandedFolds : collapsed;
        if (!set.Remove(id)) set.Add(id);
        ShowDetails(node, null);
    }

    /// <summary>聚合汇总里把 GUID、时间戳与重保存的元数据抖动收起来，只留实质改动。</summary>
    private void OnHideNoiseChanged(object? sender, RoutedEventArgs e)
    {
        if (!ready) return;
        hideNoise = HideNoise.IsChecked == true;
        if (selected is { } node) ShowDetails(node, null);
    }

    private void OnRowSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (ComparisonTable.SelectedItem is ComparisonRow { Target: not null } current)
            overviewRowKey = current.Key;
        ToolTip.SetTip(DetailsTitle, (ComparisonTable.SelectedItem as ComparisonRow)?.Path);
        if (ready) UpdateDifferencePosition();
    }

    private void OnComparisonDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Visual hit ||
            hit.FindAncestorOfType<DataGridRow>(includeSelf: true)?.DataContext is not ComparisonRow { Target: not null } row) return;
        e.Handled = true;
        OpenOverviewRow(row);
    }

    private void OnComparisonKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || ComparisonTable.SelectedItem is not ComparisonRow { Target: not null } row) return;
        e.Handled = true;
        OpenOverviewRow(row);
    }

    private void OpenOverviewRow(ComparisonRow row)
    {
        overviewRowKey = row.Key;
        Reveal(row.Target!);
    }

    private void OnBackToOverview(object? sender, RoutedEventArgs e) => ShowOverview(clearSearch: false);

    private void ShowOverview(bool clearSearch)
    {
        if (busy) return;
        if (clearSearch || !businessNav.ContainsKey(DiffPresentation.Overview)) Search.Text = "";
        if (!OnlyChanges) ChangesOnly.IsChecked = true;
        if (businessNav.TryGetValue(DiffPresentation.Overview, out var overview))
            Select(overview, clearSearch ? null : overviewRowKey);
    }

    private IEnumerable<ChangeTarget> DifferenceOrder(IEnumerable<NavigationNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (node.Kind == NavigationKind.References)
                foreach (var change in DiffPresentation.References(result, true, Query)) yield return new(node.Diagnostic, node.Id, change.Id);
            if (node.AttachmentView is { } attachmentView)
                foreach (var key in attachmentView.ChangedKeys) yield return new(node.Diagnostic, node.Id, key);
            // Skip the object's own fields here if they're already under the "Basic properties" child node. Otherwise F7 counts the same change twice.
            if (!node.OwnFieldsDelegated)
                foreach (var field in DiffPresentation.OrderFields(node.Fields).Where(DiffPresentation.Changed))
                    yield return new(node.Diagnostic, node.Id, field.Key);
            foreach (var child in DifferenceOrder(node.Children)) yield return child;
        }
    }

    private void OnPrevious(object? sender, RoutedEventArgs e) => Navigate(-1);
    private void OnNext(object? sender, RoutedEventArgs e) => Navigate(1);

    private void Navigate(int direction)
    {
        if (textMode)
        {
            if (!busy) SharedTextEditor?.GoToDiff(direction > 0);
            return;
        }
        if (busy || differenceOrder.Count == 0) return;
        var index = CurrentDifferenceIndex();
        if (direction < 0 && index < 0) index = 0;
        var target = differenceOrder[(index + direction + differenceOrder.Count) % differenceOrder.Count];
        var map = target.Diagnostic ? diagnosticNav : businessNav;
        if (map.TryGetValue(target.NodeId, out var node)) Select(node, target.RowKey);
    }

    private int CurrentDifferenceIndex()
    {
        var current = ComparisonTable.SelectedItem as ComparisonRow;
        if (current == null) return -1;
        for (var i = 0; i < differenceOrder.Count; i++)
            if (differenceOrder[i].Diagnostic == (selected?.Diagnostic == true)
                && Identity.Equals(differenceOrder[i].NodeId, selected?.Id) && differenceOrder[i].RowKey == current.Key)
                return i;
        return -1;
    }

    private void UpdateDifferencePosition()
    {
        var index = CurrentDifferenceIndex();
        DifferenceBadge.IsVisible = !textMode && !busy && differenceOrder.Count > 0;
        DifferencePosition.Text = index < 0
            ? Tr("diff.totalDiffs", differenceOrder.Count)
            : Tr("diff.diffIndex", index + 1, differenceOrder.Count);
    }

    internal bool HandleShortcut(KeyEventArgs e)
    {
        if (e.Handled) return false;
        if (GraphHost.IsVisible && GraphHost.Content is AssetGraphView graph) return graph.HandleShortcut(e);
        if (!textMode && e.Key == Key.B && e.KeyModifiers == KeyModifiers.Control)
        {
            ToggleNavigation();
            return true;
        }
        if (e.Key == Key.F7 && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift)
        {
            Navigate(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
            return true;
        }
        if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
        {
            if (!IsKeyboardFocusWithin) return false;
            if (textMode)
            {
                if (SharedTextEditor is not { } view) return false;
                view.Find();
                return true;
            }
            Search.Focus();
            Search.SelectAll();
            return true;
        }
        return false;
    }

    private async void OnCopyInfo(object? sender, RoutedEventArgs e)
    {
        var leftSource = leftVersion?.Missing == true ? Tr("diff.noSuchRevision") : leftVersion?.Display ?? leftPath;
        var rightSource = rightVersion?.Missing == true ? Tr("diff.noSuchRevision") : rightVersion?.Display ?? rightPath;
        if (textMode)
        {
            await CopyAsync(Tr("diff.copyMarkdown", SessionTitle, leftSource, rightSource, TextSummary()), Tr("diff.copiedCompareInfo"));
            return;
        }
        await CopyAsync(DiffInteraction.Markdown(left, right, leftSource, rightSource, result), Tr("diff.copiedCompareInfo"));
    }

    private async void OnCopyField(object? sender, RoutedEventArgs e) =>
        await CopyAsync((ComparisonTable.SelectedItem as ComparisonRow)?.Path, Tr("diff.copiedFieldPath"));
    private async void OnCopyLeftValue(object? sender, RoutedEventArgs e) =>
        await CopyAsync((ComparisonTable.SelectedItem as ComparisonRow)?.Left.CopyText, Tr("diff.copiedLeftRaw"));
    private async void OnCopyRightValue(object? sender, RoutedEventArgs e) =>
        await CopyAsync((ComparisonTable.SelectedItem as ComparisonRow)?.Right.CopyText, Tr("diff.copiedRightRaw"));

    private async Task CopyAsync(string? value, string status)
    {
        if (value == null || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        try
        {
            await clipboard.SetTextAsync(value);
            Status.Text = status;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.ExternalException)
        {
            Status.Text = Tr("diff.clipboardUnavailable");
        }
    }

    private sealed record SessionVersion(string? Display, bool Missing);
    private sealed record OpenedFiles(string? LeftDisplay, string? RightDisplay, string? Title, bool CompareMissingSide,
        bool IsText, bool Inspect, bool WorkingRight);
    private sealed record ChangeTarget(bool Diagnostic, string NodeId, string RowKey);
}
