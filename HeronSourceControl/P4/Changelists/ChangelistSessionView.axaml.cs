using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace HeronUAssetDiff;

public sealed partial class ChangelistSessionView : UserControl, IDisposable
{
    private readonly List<ChangelistFileRow> allRows = [];
    private IReadOnlyList<ChangelistFileRow> visibleRows = [];
    private List<ChangelistRowItem> displayItems = [];
    private readonly Dictionary<P4ChangelistAsset, ChangelistFileRow> entries = [];
    private readonly HashSet<string> collapsedDirectories = new(StringComparer.OrdinalIgnoreCase);
    private static readonly IComparer<string> NaturalOrder = Comparer<string>.Create(DiffPresentation.NaturalCompare);
    private IReadOnlyDictionary<string, string> displayNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>描述里 <c>hash -&gt; 可读名</c> 的映射行；键是资产文件名（不含扩展名）。</summary>
    private static readonly Regex DisplayNameMapping =
        new(@"^[ \t]+(?<hash>[0-9A-Za-z_]{8,})[ \t]*->[ \t]*(?<name>\S.*?)[ \t]*$", RegexOptions.Multiline | RegexOptions.Compiled);

    /// <summary>地形资产在树里收成一个虚拟文件夹：按 depot 路径它们散在几十个网格目录里。</summary>
    private const string LandscapePrefix = "Landscape";
    private const string LandscapeGroupPath = "virtual:landscape";
    private readonly P4ChangelistSource? source;
    private readonly SemaphoreSlim? stagingSlots;
    private string activeCategory = "全部";
    private ChangelistFileRow? selected;
    private DiffSessionView? comparison;
    private ComparisonLayout layoutPreference;
    private P4StagedAssetPair? staged;
    private CancellationTokenSource? pending;
    private IReadOnlyList<NavigationNode>? syncedBusinessRoots;
    private IReadOnlyList<NavigationNode>? syncedDiagnosticRoots;
    private Dictionary<string, TreeViewItem> syncedBusinessMap = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, TreeViewItem> syncedDiagnosticMap = new(StringComparer.OrdinalIgnoreCase);
    private string? syncedBusinessNodeId;
    private string? syncedDiagnosticNodeId;
    private bool updatingAssets;
    private bool updatingEmbeddedNavigation;
    private bool attached;
    private bool disposed;
    private int changelistNumber;
    private string? submittedBy;
    private string? descriptionBody;
    private bool descriptionExpanded;
    private bool descriptionFullyExpanded;
    private bool quoteMeasurePending;
    private FileListViewMode viewMode = FileListViewMode.Tree;

    private const double QuoteLineHeight = 17;
    private const int QuoteClipLines = 6;

    public ChangelistSessionView()
    {
        InitializeComponent();
        AssetList.ItemsSource = displayItems;
        P4ListMenu.Attach(AssetList, BuildFileMenu);
        TreeModeButton.Classes.Set("active", viewMode == FileListViewMode.Tree);
        ListModeButton.Classes.Set("active", viewMode == FileListViewMode.List);
        Loaded += OnLoaded;
        ActualThemeVariantChanged += (_, _) => UpdateDescriptionFade();
        // Listen for handled keyboard events too. ListBox handles arrow keys first, then the new selection is known.
        AssetList.AddHandler(KeyDownEvent, OnAssetListKeyDown, RoutingStrategies.Bubble, handledEventsToo: true);
        ChangeQuote.LayoutUpdated += (_, _) => MeasureQuote();
        // Virtualization creates only visible rows. Recheck which rows lack change counts after scrolling or filtering.
        AssetList.LayoutUpdated += (_, _) => RequestVisibleStats();
        SizeChanged += (_, _) =>
        {
            // Panel width affects how the body text wraps. Recheck whether to collapse it.
            if (descriptionExpanded && !descriptionFullyExpanded) ApplyDescriptionState();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            attached = false;
            CancelStatsPrefetch();
            ReleaseActiveComparison(keepStaged: true);
        };
        RefreshComparison();
    }

    internal ChangelistSessionView(P4SubmittedChangelist change, P4ChangelistSource source, SemaphoreSlim stagingSlots) : this()
    {
        this.source = source;
        this.stagingSlots = stagingSlots;
        SetChangelist(change);
    }

    internal DiffSessionView? ActiveComparison => attached ? comparison : null;

    internal void SelectDepotPath(string depotPath)
    {
        if (disposed || string.IsNullOrWhiteSpace(depotPath)) return;
        var target = allRows.Find(row => row.Asset.DepotPath == depotPath)
            ?? allRows.Find(row => row.Asset.Action == "move/add" && row.Asset.Left?.DepotPath == depotPath);
        if (target == null)
        {
            AssetList.SelectedItem = null;
            if (attached) _ = ActivateSelectionAsync();
            SetRefreshMessage(Tr("changelists.fileNotFound", changelistNumber, P4ChangelistSource.DisplayPath(depotPath)));
            return;
        }
        if (target.DepotPath != depotPath)
            SetRefreshMessage(Tr("changelists.fileMoved", P4ChangelistSource.DisplayPath(depotPath), P4ChangelistSource.DisplayPath(target.DepotPath)));
        if (!visibleRows.Contains(target) || !displayItems.Contains(target))
        {
            updatingAssets = true;
            try
            {
                activeCategory = "全部";
                AssetFilter.Text = "";
            }
            finally { updatingAssets = false; }
            UpdateClSummaryAndFilters();
            ExpandDirectoriesOf(target);
            ApplyAssetFilter(target);
        }
        else if (!ReferenceEquals(AssetList.SelectedItem, target))
        {
            AssetList.SelectedItem = target;
        }
        RevealRow(target);
        if (attached) _ = ActivateSelectionAsync();
    }

    internal ChangelistSelectionState CaptureSelection()
    {
        var row = AssetList.SelectedItem as ChangelistFileRow ?? selected;
        return new(row?.Asset.DepotPath, activeCategory, AssetFilter.Text,
            (ReferenceEquals(row, selected) ? comparison?.CaptureFocus() : null) ?? row?.Focus);
    }

    internal void RestoreSelection(ChangelistSelectionState state)
    {
        if (disposed) return;
        updatingAssets = true;
        try
        {
            activeCategory = ChangelistFileRow.NormalizeCategory(state.Category);
            AssetFilter.Text = state.Query ?? "";
        }
        finally
        {
            updatingAssets = false;
        }

        UpdateClSummaryAndFilters();
        var preferred = allRows.Find(row => StringComparer.Ordinal.Equals(row.Asset.DepotPath, state.SelectedPath));
        if (preferred != null)
        {
            preferred.Focus = state.Focus;
            if (ReferenceEquals(preferred, selected)) comparison?.RestoreFocus(preferred.Focus);
            ExpandDirectoriesOf(preferred);
        }
        ApplyAssetFilter(preferred);
        RevealRow(preferred);
        if (attached) _ = ActivateSelectionAsync();
        else RefreshComparison();
    }

    internal void SetChangelist(P4SubmittedChangelist change)
    {
        if (disposed) return;
        CancelStatsPrefetch();
        submittedStatsPending = !change.IsPending && change.Assets.Any(P4ChangelistSource.HasSubmittedSummary);
        changelistNumber = change.Number;
        submittedBy = change.SubmittedBy;
        ChangeWarning.Text = change.Warning;
        ChangeWarning.IsVisible = !string.IsNullOrWhiteSpace(change.Warning);
        SetDescription(change.Description);
        displayNames = ParseDisplayNames(change.Description);
        SetAssets(change.Assets);
    }

    internal void SetRefreshMessage(string message)
    {
        ChangeWarning.Text = message;
        ChangeWarning.IsVisible = true;
    }

    /// <summary>
    /// AutoExport 之类的提交工具会在描述里写 <c>hash → 可读名</c>，一行一个文件。
    /// 这是外部 Actor 唯一不解析资产就能拿到的可读身份，所以直接用它当行标题。
    /// </summary>
    private static IReadOnlyDictionary<string, string> ParseDisplayNames(string? description)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(description)) return names;
        foreach (Match match in DisplayNameMapping.Matches(description))
            names[match.Groups["hash"].Value] = match.Groups["name"].Value.Trim();
        return names;
    }

    private static string Stem(string depotPath)
    {
        var name = depotPath[(depotPath.LastIndexOf('/') + 1)..];
        var dot = name.LastIndexOf('.');
        return dot > 0 ? name[..dot] : name;
    }

    private void SetAssets(IReadOnlyList<P4ChangelistAsset> assets)
    {
        var previous = AssetList.SelectedItem as ChangelistFileRow;
        var orderedAssets = assets.Distinct().ToArray();
        var retainedAssets = orderedAssets.ToHashSet();

        for (var index = allRows.Count - 1; index >= 0; index--)
        {
            var row = allRows[index];
            // A working file can change on disk without a new revision or
            // changelist number. Rebuild its viewer and line statistics.
            if (!row.Asset.UsesLocalRight && retainedAssets.Contains(row.Asset)) continue;
            if (ReferenceEquals(selected, row))
            {
                ReleaseActiveComparison(keepStaged: false);
                selected = null;
            }
            entries.Remove(row.Asset);
            allRows.RemoveAt(index);
        }

        allRows.Clear();
        foreach (var asset in orderedAssets)
        {
            if (!entries.TryGetValue(asset, out var row))
                entries.Add(asset, row = new(asset));
            row.DisplayName = displayNames.GetValueOrDefault(Stem(asset.DepotPath));
            allRows.Add(row);
        }

        UpdateClSummaryAndFilters();
        ApplyViewMode();
        ApplyAssetFilter(previous == null ? null : entries.GetValueOrDefault(previous.Asset) ??
            allRows.FirstOrDefault(r => r.Asset.DepotPath == previous.Asset.DepotPath));

        if (attached) _ = ActivateSelectionAsync();
        else RefreshComparison();
    }

    private void UpdateClSummaryAndFilters()
    {
        var groups = allRows.GroupBy(r => r.CategoryLabel)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .ToArray();

        if (activeCategory != "全部" && groups.All(g => g.Key != activeCategory))
            activeCategory = "全部";

        CategoryFilters.Children.Clear();
        if (groups.Length > 1)
        {
            AddCategoryChip("全部", allRows.Count);
            foreach (var group in groups)
                AddCategoryChip(group.Key, group.Count());
            CategoryFilters.IsVisible = true;
        }
        else
        {
            CategoryFilters.IsVisible = false;
        }

        void AddCategoryChip(string name, int count)
        {
            var isSelected = activeCategory == name;
            var btn = new Button
            {
                Content = name == "全部" ? Tr("changelists.categoryAllCount", count) : $"{ChangelistFileRow.CategoryDisplayName(name)} {count}",
                Classes = { "contentButton", isSelected ? "buttonPrimary" : "buttonQuiet", "buttonSmall" },
            };
            btn.Click += (_, _) =>
            {
                if (activeCategory == name) return;
                activeCategory = name;
                UpdateClSummaryAndFilters();
                ApplyAssetFilter(AssetList.SelectedItem as ChangelistFileRow);
                if (attached) _ = ActivateSelectionAsync();
            };
            CategoryFilters.Children.Add(btn);
        }
    }

    private void OnAssetFilterChanged(object? sender, TextChangedEventArgs e)
    {
        if (disposed || updatingAssets) return;
        ApplyAssetFilter(AssetList.SelectedItem as ChangelistFileRow);
        if (attached) _ = ActivateSelectionAsync();
    }

    private void ApplyAssetFilter(ChangelistFileRow? preferred)
    {
        var query = AssetFilter.Text?.Trim() ?? "";
        var filtered = allRows.Where(row =>
            (activeCategory == "全部" || row.CategoryLabel == activeCategory) &&
            (query.Length == 0 || P4ChangelistSource.MatchesPath(row.DepotPath, query))).ToArray();

        visibleRows = filtered;
        RebuildDisplayItems(preferred);
        RefreshHeader();
    }

    /// <summary>
    /// 标识行只保留三样：CL 号、文件数、总量。其余计数不再重复出现。
    /// </summary>
    private void RefreshHeader()
    {
        ChangeTitle.Text = changelistNumber == 0 ? "CL default" : $"CL {changelistNumber}";
        ChangeFileCount.Text = visibleRows.Count == allRows.Count
            ? Tr("common.fileCount", allRows.Count)
            : Tr("changelists.filteredFileCount", visibleRows.Count, allRows.Count);

        ResetStatsHeader();
    }

    private async void OnLoaded(object? sender, RoutedEventArgs e)
    {
        if (disposed) return;
        attached = true;
        RequestVisibleStats();
        if (AssetList.SelectedItem != null && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox)
            P4ListMenu.FocusSelection(AssetList);
        await ActivateSelectionAsync();
    }

    private async void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        // Directory rows are just group headers. Moving to one leaves the current diff unchanged.
        if (attached && !updatingAssets && ReferenceEquals(e.Source, AssetList) &&
            AssetList.SelectedItem is ChangelistFileRow)
            await ActivateSelectionAsync();
    }

    // ── desc: Everything before the first blank line is the summary. The rest is the body (quote). Do not parse any prefixes. ──

    private void SetDescription(string? description)
    {
        descriptionBody = null;
        descriptionExpanded = false;
        descriptionFullyExpanded = false;
        quoteMeasurePending = false;

        var text = description?.TrimEnd();
        if (string.IsNullOrEmpty(text))
        {
            DescriptionRow.IsVisible = false;
            DescriptionQuoteHost.IsVisible = false;
            return;
        }

        var split = text.IndexOf("\n\n", StringComparison.Ordinal);
        ChangeSummary.Text = Flatten(split < 0 ? text : text[..split]);
        descriptionBody = split < 0 ? null : text[(split + 2)..].Trim('\n', '\r');
        DescriptionRow.IsVisible = true;
        DescriptionToggle.IsVisible = descriptionBody != null;
        ApplyDescriptionState();
    }

    /// <summary>
    /// 摘要可能硬换行成多段，折叠成一行才能单行截断显示。
    /// </summary>
    private static string Flatten(string value) =>
        string.Join(' ', value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();

    private void ApplyDescriptionState()
    {
        var hasBody = descriptionBody != null;
        DescriptionQuoteHost.IsVisible = hasBody && descriptionExpanded;
        DescriptionToggle.Content = descriptionExpanded ? Tr("changelists.collapseDetails") : Tr("changelists.details");
        ChangeQuote.Text = descriptionBody ?? "";
        DescriptionFade.IsVisible = false;
        DescriptionFold.IsVisible = false;
        if (!hasBody || !descriptionExpanded) return;

        // Don't clip yet. Measure the actual height after layout. Loaded priority runs too early to measure it.
        DescriptionQuoteClip.MaxHeight = double.PositiveInfinity;
        quoteMeasurePending = true;
    }

    private void MeasureQuote()
    {
        if (disposed || !quoteMeasurePending || !descriptionExpanded || descriptionFullyExpanded ||
            descriptionBody == null) return;
        // Text height is 0 before layout. Wait for the next layout pass before deciding.
        var height = ChangeQuote.Bounds.Height;
        if (height <= 0) return;
        quoteMeasurePending = false;
        var hidden = (int)Math.Round(height / QuoteLineHeight) - QuoteClipLines;
        if (hidden <= 0) return;
        DescriptionQuoteClip.MaxHeight = QuoteClipLines * QuoteLineHeight;
        DescriptionFade.IsVisible = true;
        DescriptionFold.IsVisible = true;
        DescriptionFold.Content = Tr("changelists.moreLines", hidden);
        UpdateDescriptionFade();
    }

    /// <summary>
    /// 渐隐要融进面板底色，而底色随主题变化，所以运行时解析成当前主题色。
    /// 主题 token 拿不到时退到祖先链上第一个实色背景，避免渐隐整段透明。
    /// </summary>
    private void UpdateDescriptionFade()
    {
        if (DescriptionFade.Background is not LinearGradientBrush brush) return;
        if (!TryResolvePanelColor(out var color)) return;
        brush.GradientStops[0].Color = Color.FromArgb(0, color.R, color.G, color.B);
        brush.GradientStops[1].Color = color;
    }

    private bool TryResolvePanelColor(out Color color)
    {
        if (this.TryFindResource("BgContentBrush", ActualThemeVariant, out var resource) && resource is ISolidColorBrush solid)
        {
            color = solid.Color;
            return true;
        }

        for (var ancestor = this.GetVisualParent(); ancestor != null; ancestor = ancestor.GetVisualParent())
        {
            var background = ancestor switch
            {
                Panel panel => panel.Background,
                Border border => border.Background,
                _ => null,
            };
            if (background is ISolidColorBrush solidBackground)
            {
                color = solidBackground.Color;
                return true;
            }
        }

        color = default;
        return false;
    }

    private void OnDescriptionToggle(object? sender, RoutedEventArgs e)
    {
        if (descriptionBody == null) return;
        descriptionExpanded = !descriptionExpanded;
        descriptionFullyExpanded = false;
        ApplyDescriptionState();
    }

    private void OnDescriptionFold(object? sender, RoutedEventArgs e)
    {
        if (descriptionBody == null) return;
        descriptionFullyExpanded = true;
        quoteMeasurePending = false;
        DescriptionQuoteClip.MaxHeight = double.PositiveInfinity;
        DescriptionFade.IsVisible = false;
        DescriptionFold.IsVisible = false;
    }

    // ── Tree / List view switching ──

    private void OnTreeModeClick(object? sender, RoutedEventArgs e) => SetViewMode(FileListViewMode.Tree);

    private void OnListModeClick(object? sender, RoutedEventArgs e) => SetViewMode(FileListViewMode.List);

    internal void SetViewMode(FileListViewMode mode)
    {
        if (viewMode == mode) return;
        viewMode = mode;
        TreeModeButton.Classes.Set("active", mode == FileListViewMode.Tree);
        ListModeButton.Classes.Set("active", mode == FileListViewMode.List);
        ApplyViewMode();
        ViewModeChanged?.Invoke(mode);
    }

    private void ApplyViewMode()
    {
        ViewModeSwitch.IsVisible = allRows.Count > 0;
        RebuildDisplayItems(AssetList.SelectedItem as ChangelistFileRow ?? selected);
    }

    internal event Action<FileListViewMode>? ViewModeChanged;

    private void OnDirectoryRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: ChangelistDirRow directory } || !e.GetCurrentPoint(AssetList).Properties.IsLeftButtonPressed) return;
        // Directory rows cannot be selected. Consume the press and only toggle expansion.
        e.Handled = true;
        ToggleDirectory(directory);
    }

    private void OnAssetListKeyDown(object? sender, KeyEventArgs e)
    {
        if (AssetList.SelectedItem is ChangelistDirRow directory)
        {
            if (e.Key is not (Key.Enter or Key.Space)) return;
            e.Handled = true;
            ToggleDirectory(directory);
            return;
        }

        // Selection no longer scrolls automatically. Bring the row into view after keyboard navigation.
        if (e.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End &&
            AssetList.SelectedItem is ChangelistRowItem current)
            Dispatcher.UIThread.Post(() => RevealRow(current), DispatcherPriority.Loaded);
    }

    private void ToggleDirectory(ChangelistDirRow directory)
    {
        if (!collapsedDirectories.Remove(directory.FullPath)) collapsedDirectories.Add(directory.FullPath);
        RebuildDisplayItems(AssetList.SelectedItem as ChangelistFileRow ?? selected, directory.FullPath);
        if (!attached) return;
        P4ListMenu.FocusSelection(AssetList);
        _ = ActivateSelectionAsync();
    }

    /// <summary>
    /// 目录行只在树形视图出现：按目录分组、目录在前、文件保持 CL 原始顺序。
    /// 列表不自动滚到选中项（那会把用户的滚动位置抢走），所以每次重建都要自己把位置放回去。
    /// </summary>
    private void RebuildDisplayItems(ChangelistFileRow? preferred, string? toggledDirectory = null)
    {
        var previousDirectory = toggledDirectory ?? (AssetList.SelectedItem as ChangelistDirRow)?.FullPath;
        var scroll = AssetList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var offset = scroll?.Offset;
        var items = new List<ChangelistRowItem>(visibleRows.Count + 4);
        if (viewMode == FileListViewMode.Tree && visibleRows.Count > 0)
            FlattenDirectories(BuildDirectoryTree(visibleRows), 0, items);
        else
        {
            // In list mode, use natural sorting by readable name. The original file order from describe is hard to follow.
            var ordered = viewMode == FileListViewMode.List
                ? visibleRows.OrderBy(row => row.PrimaryLabel, NaturalOrder).ToArray()
                : visibleRows;
            foreach (var row in ordered)
            {
                row.Depth = 0;
                items.Add(row);
            }
        }

        // Rows with readable names already show the hash on the right. Adding a path would put three pieces of information on one line.
        foreach (var row in visibleRows) row.ShowListPath = viewMode == FileListViewMode.List && !row.HasDisplayName;

        displayItems = items;
        updatingAssets = true;
        try
        {
            AssetList.ItemsSource = displayItems;
            AssetList.SelectedItem = ResolveSelection(preferred, previousDirectory);
        }
        finally
        {
            updatingAssets = false;
        }

        if (scroll != null && offset is { } priorOffset)
            Dispatcher.UIThread.Post(() =>
            {
                if (!disposed) scroll.Offset = priorOffset;
            }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 只有明确要"定位到某一行"时才滚动：外部跳转、恢复会话、键盘移动。
    /// 必须排在重建后的偏移恢复之后（那是在 Loaded 上投递的），否则定位会被旧偏移覆盖掉。
    /// </summary>
    private void RevealRow(ChangelistRowItem? item, int attempts = 3)
    {
        if (disposed || item == null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (disposed) return;
            var index = displayItems.IndexOf(item);
            if (index < 0) return;
            AssetList.ScrollIntoView(index);
            // With virtualization and variable row heights (expanded inline navigation), a missing container means scrolling fell short. Retry a few times.
            if (attempts > 0 && AssetList.ContainerFromIndex(index) is null) RevealRow(item, attempts - 1);
        }, DispatcherPriority.Background);
    }

    private ChangelistRowItem? ResolveSelection(ChangelistFileRow? preferred, string? directoryPath)
    {
        if (preferred != null && displayItems.Contains(preferred)) return preferred;
        if (directoryPath != null)
            foreach (var item in displayItems)
                if (item is ChangelistDirRow directory &&
                    StringComparer.OrdinalIgnoreCase.Equals(directory.FullPath, directoryPath))
                    return directory;

        foreach (var item in displayItems)
            if (item is ChangelistFileRow file) return file;
        return null;
    }

    private static DirectoryNode BuildDirectoryTree(IReadOnlyList<ChangelistFileRow> rows)
    {
        var strip = SharedPrefixLength(rows);
        var root = new DirectoryNode();
        var landscape = new List<ChangelistFileRow>();
        foreach (var row in rows)
        {
            if (IsLandscape(row))
            {
                landscape.Add(row);
                continue;
            }

            var segments = row.DepotPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var node = root;
            var path = "";
            for (var index = 0; index < segments.Length - 1; index++)
            {
                path = path.Length == 0 ? segments[index] : path + "/" + segments[index];
                if (index < strip) continue;
                node = node.Child(segments[index], path);
            }
            node.Files.Add(row);
        }

        if (landscape.Count > 0)
        {
            // Synthetic node: No subdirectories, so FlattenDirectories renders one directory row followed by a flat file list.
            landscape.Sort(static (left, right) => DiffPresentation.NaturalCompare(left.DisplayName, right.DisplayName));
            var group = new DirectoryNode { Name = LandscapePrefix, FullPath = LandscapeGroupPath };
            group.Files.AddRange(landscape);
            root.Children[LandscapePrefix] = group;
        }

        root.CountFiles();
        return root;
    }

    private static bool IsLandscape(ChangelistFileRow row) =>
        row.DisplayName is { } name && name.StartsWith(LandscapePrefix, StringComparison.OrdinalIgnoreCase);

    // Only collapse directories shared by the whole change. Keep at least one parent visible.
    private static int SharedPrefixLength(IReadOnlyList<ChangelistFileRow> rows)
    {
        if (rows.Count == 0) return 0;
        var first = rows[0].DepotPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var shared = Math.Max(0, first.Length - 2);
        for (var i = 1; i < rows.Count && shared > 0; i++)
        {
            var parts = rows[i].DepotPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var limit = Math.Min(shared, parts.Length - 2);
            shared = 0;
            while (shared < limit && parts[shared] == first[shared]) shared++;
        }
        return shared;
    }

    private void FlattenDirectories(DirectoryNode node, int depth, List<ChangelistRowItem> items)
    {
        foreach (var child in node.Children.Values.OrderBy(child => child.Name, StringComparer.OrdinalIgnoreCase))
        {
            // Merge chains of single subdirectories into one row. Use the full combined relative path without …/ truncation.
            var leaf = child;
            var name = child.Name;
            while (leaf.Files.Count == 0 && leaf.Children.Count == 1)
            {
                leaf = leaf.Children.Values.First();
                name += "/" + leaf.Name;
            }

            var row = new ChangelistDirRow(P4ChangelistSource.DisplayPath(name), leaf.FullPath, leaf.Count,
                !collapsedDirectories.Contains(leaf.FullPath))
            { Depth = depth };
            items.Add(row);
            if (row.IsExpanded) FlattenDirectories(leaf, depth + 1, items);
        }

        foreach (var file in node.Files)
        {
            file.Depth = depth;
            items.Add(file);
        }
    }

    /// <summary>选中某个文件前把它所在的目录链全部展开，否则它不在列表里。</summary>
    private void ExpandDirectoriesOf(ChangelistFileRow row)
    {
        if (collapsedDirectories.Count == 0) return;
        // Virtual folders are outside the depot path and can only be expanded using synthetic keys.
        if (IsLandscape(row)) collapsedDirectories.Remove(LandscapeGroupPath);
        var segments = row.DepotPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var path = "";
        for (var index = 0; index < segments.Length - 1; index++)
        {
            path = path.Length == 0 ? segments[index] : path + "/" + segments[index];
            collapsedDirectories.Remove(path);
        }
    }

    private sealed class DirectoryNode
    {
        internal Dictionary<string, DirectoryNode> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal List<ChangelistFileRow> Files { get; } = [];
        internal string Name { get; set; } = "";
        internal string FullPath { get; set; } = "";
        internal int Count { get; private set; }

        internal DirectoryNode Child(string segment, string fullPath)
        {
            if (!Children.TryGetValue(segment, out var child))
                Children.Add(segment, child = new DirectoryNode { Name = segment });
            child.FullPath = fullPath;
            return child;
        }

        internal int CountFiles()
        {
            Count = Files.Count;
            foreach (var child in Children.Values) Count += child.CountFiles();
            return Count;
        }
    }

    private Task ActivateSelectionAsync()
    {
        if (disposed || !attached) return Task.CompletedTask;
        // Directory rows have nothing to compare. Keep the current comparison when one is selected.
        if (AssetList.SelectedItem is not null and not ChangelistFileRow) return Task.CompletedTask;
        var current = AssetList.SelectedItem as ChangelistFileRow;
        if (!ReferenceEquals(current, selected))
        {
            requestedHistory = null;
            ReleaseActiveComparison(keepStaged: false);
            selected = current;
        }

        RefreshComparison();
        return current is { Error: null } && comparison == null && pending == null
            ? LoadComparisonAsync(current) : Task.CompletedTask;
    }

    private async void OnRetry(object? sender, RoutedEventArgs e)
    {
        if (selected is { } row && comparison == null && pending == null)
            await LoadComparisonAsync(row);
    }

    private async Task LoadComparisonAsync(ChangelistFileRow row)
    {
        if (disposed || !attached || source == null || stagingSlots == null) return;
        using var request = new CancellationTokenSource();
        pending = request;
        statsRequest?.Cancel();
        row.Error = null;
        RefreshComparison();

        var files = staged;
        staged = null;
        DiffSessionView? loading = null;
        try
        {
            await stagingSlots.WaitAsync(request.Token);
            try
            {
                files ??= await source.StageAsync(row.Asset, request.Token);
                request.Token.ThrowIfCancellationRequested();
                loading = new DiffSessionView();
                loading.EnableExternalNavigation();
                loading.LockRevisionInputs();
                loading.LayoutPreference = layoutPreference;
                loading.RestoreSettings(row.Settings);
                var rightSpec = row.Asset.Right?.Spec ?? (row.Asset.UsesLocalRight ? row.Asset.DepotPath + DiffInteraction.LocalSuffix : null);
                await loading.OpenFilesAsync(files.LeftPath, files.RightPath, row.Asset.Left?.Spec, rightSpec,
                    compareMissingSide: true, isText: row.Asset.IsText, cancellationToken: request.Token,
                    workingRight: row.Asset.UsesLocalRight, image: row.Asset.IsImage);
            }
            finally { stagingSlots.Release(); }
            request.Token.ThrowIfCancellationRequested();

            loading.RestoreFocus(row.Focus);
            if (ActionsFor?.Invoke(row.Asset) is { } actions)
            {
                loading.GetRevision = actions.Get;
                loading.GetLatest = actions.GetLatest;
                loading.UndoRevision = actions.Undo;
                loading.ViewSubmission = actions.Review;
                loading.AddFileLocations = actions.AddFileLocations;
            }
            loading.ConfigureHistory(source, row.Asset.WorkspaceDirectory, row.Asset.Connection, row.Asset);
            if (row.Asset.IsText) TrackComparisonStats(row, loading);
            staged = files;
            files = null;
            SetComparison(loading);
            loading = null;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!request.IsCancellationRequested)
            {
                row.Error = error.GetBaseException().Message;
                if (row.Asset.IsText) CompleteRowStats(row, null);
            }
        }
        finally
        {
            loading?.Dispose();
            files?.Dispose();
            if (ReferenceEquals(pending, request))
            {
                pending = null;
                if (!disposed && ReferenceEquals(selected, row))
                {
                    RefreshComparison();
                    RequestVisibleStats();
                    // A missing side can prevent the full diff from opening. The history can still be read.
                    if (requestedHistory is { } start)
                    {
                        requestedHistory = null;
                        if (attached && !request.IsCancellationRequested) ShowFileHistory(row, start);
                    }
                }
            }
        }
    }

    private void RefreshComparison()
    {
        LoadPanel.IsVisible = comparison == null;
        if (comparison != null) return;

        var row = AssetList.SelectedItem as ChangelistFileRow ?? selected;
        var error = row?.Error;
        LoadStatus.Text = row == null ? (allRows.Count == 0 ? Tr("changelists.noComparableFiles") : Tr("changelists.noFilterMatch"))
            : error == null ? Tr("changelists.readingRevision") : Tr("changelists.cannotReadRevision");
        var failed = error != null;
        LoadProgress.IsVisible = row != null && !failed;
        LoadErrorPanel.IsVisible = Retry.IsVisible = failed;
        LoadError.Text = error;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        attached = false;
        CancelStatsPrefetch();
        statsInFilter.Clear();
        ReleaseActiveComparison(keepStaged: false);
        entries.Clear();
        allRows.Clear();
        visibleRows = [];
        displayItems = [];
        AssetList.ItemsSource = displayItems;
        selected = null;
    }

    private void SetComparison(DiffSessionView? next)
    {
        if (comparison != null) comparison.NavigationStateChanged -= OnComparisonNavigationChanged;
        comparison = next;
        if (comparison != null) comparison.NavigationStateChanged += OnComparisonNavigationChanged;
        ComparisonHost.Content = next;
        SyncEmbeddedNavigation();
        this.FindAncestorOfType<AssetWorkspace>()?.UpdateTextEditor();
    }

    private void OnComparisonNavigationChanged()
    {
        if (!disposed) SyncEmbeddedNavigation();
    }

    private void SyncEmbeddedNavigation()
    {
        if (selected is not { } row || comparison is not { } view || view.IsTextComparison)
        {
            selected?.ClearEmbeddedNavigation();
            return;
        }

        var businessRoots = view.BusinessNavigationRoots;
        var diagnosticRoots = view.DiagnosticNavigationRoots;
        var hasContent = businessRoots.Count > 0 || diagnosticRoots.Count > 0 || view.IsDiagnosticsExpanded;
        if (!hasContent)
        {
            row.ClearEmbeddedNavigation();
            return;
        }

        var rebuildBusiness = !ReferenceEquals(businessRoots, syncedBusinessRoots) || !row.ShowEmbeddedNavigation;
        var rebuildDiagnostic = !ReferenceEquals(diagnosticRoots, syncedDiagnosticRoots) || !row.ShowEmbeddedNavigation;
        if (rebuildBusiness)
        {
            syncedBusinessMap = new(StringComparer.OrdinalIgnoreCase);
            syncedBusinessRoots = businessRoots;
        }
        if (rebuildDiagnostic)
        {
            syncedDiagnosticMap = new(StringComparer.OrdinalIgnoreCase);
            syncedDiagnosticRoots = diagnosticRoots;
        }

        var businessTree = rebuildBusiness
            ? businessRoots.Select(node => CreateEmbeddedTreeItem(node, syncedBusinessMap)).ToArray()
            : row.BusinessTreeItems;
        var diagnosticTree = rebuildDiagnostic
            ? diagnosticRoots.Select(node => CreateEmbeddedTreeItem(node, syncedDiagnosticMap)).ToArray()
            : row.DiagnosticTreeItems;

        TreeViewItem? selectedBusiness = null;
        TreeViewItem? selectedDiagnostic = null;
        if (view.SelectedNavigationNode is { } current)
        {
            var map = current.Diagnostic ? syncedDiagnosticMap : syncedBusinessMap;
            for (var ancestor = current.Parent; ancestor != null; ancestor = ancestor.Parent)
                if (map.TryGetValue(ancestor.Id, out var ancestorItem)) ancestorItem.IsExpanded = true;
            if (map.TryGetValue(current.Id, out var currentItem))
            {
                if (current.Diagnostic) selectedDiagnostic = currentItem;
                else selectedBusiness = currentItem;
            }
        }

        updatingEmbeddedNavigation = true;
        try
        {
            row.SetEmbeddedNavigation(
                businessTree,
                diagnosticTree,
                selectedBusiness,
                selectedDiagnostic,
                view.IsDiagnosticsExpanded,
                view.DiagnosticsToolTip,
                node =>
                {
                    if (!updatingEmbeddedNavigation && ReferenceEquals(row, selected))
                        comparison?.SelectExternalNavigationNode(node);
                },
                expanded =>
                {
                    if (!updatingEmbeddedNavigation && ReferenceEquals(row, selected))
                        comparison?.SetExternalDiagnosticsExpanded(expanded);
                });
        }
        finally
        {
            updatingEmbeddedNavigation = false;
        }

        RevealEmbeddedNode(view.SelectedNavigationNode, selectedBusiness, selectedDiagnostic);
    }

    /// <summary>
    /// 树不再自动滚到选中项（那会连带把外层文件列表一起拽走）。只有对比区换了节点时，
    /// 才在树自己的 ScrollViewer 里把这一行带进视口，不惊动外层列表。
    /// </summary>
    private void RevealEmbeddedNode(NavigationNode? current, TreeViewItem? business, TreeViewItem? diagnostic)
    {
        var diagnosticNode = current?.Diagnostic == true;
        var previousId = diagnosticNode ? syncedDiagnosticNodeId : syncedBusinessNodeId;
        if (diagnosticNode) syncedDiagnosticNodeId = current?.Id;
        else syncedBusinessNodeId = current?.Id;

        var item = diagnosticNode ? diagnostic : business;
        if (item == null || current == null || StringComparer.Ordinal.Equals(current.Id, previousId)) return;
        TreeReveal.Reveal(item);
    }

    private static TreeViewItem CreateEmbeddedTreeItem(NavigationNode node, Dictionary<string, TreeViewItem> cache)
    {
        var item = new TreeViewItem { Header = node.Label, DataContext = node, IsExpanded = node.Parent == null };
        if (node.Source != null)
            ToolTip.SetTip(item, $"{node.Source.Name}\n{node.Source.ClassPath}");
        item.ItemsSource = node.Children.Select(child => CreateEmbeddedTreeItem(child, cache)).ToArray();
        cache[node.Id] = item;
        return item;
    }

    private void ReleaseActiveComparison(bool keepStaged)
    {
        requestedHistory = null;
        pending?.Cancel();
        pending = null;
        syncedBusinessRoots = null;
        syncedDiagnosticRoots = null;
        syncedBusinessMap.Clear();
        syncedDiagnosticMap.Clear();
        syncedBusinessNodeId = null;
        syncedDiagnosticNodeId = null;
        selected?.ClearEmbeddedNavigation();
        if (comparison is { } previous)
        {
            previous.NavigationStateChanged -= OnComparisonNavigationChanged;
            layoutPreference = previous.LayoutPreference;
            if (selected is { } row)
            {
                row.Focus = previous.CaptureFocus() ?? row.Focus;
                row.Settings = previous.CaptureSettings();
            }
            SetComparison(null);
            if ((!keepStaged || previous.IsBusy) && staged is { } files)
            {
                staged = null;
                previous.ReleaseFilesWhenIdle(files);
            }
            previous.Dispose();
        }

        if (keepStaged) return;
        staged?.Dispose();
        staged = null;
    }
}

internal enum FileListViewMode { Tree, List }

/// <summary>文件列表的一行：目录分组标题或文件。列表模式只有文件行。</summary>
internal abstract class ChangelistRowItem : INotifyPropertyChanged
{
    private int depth;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>树形层级，列表模式恒为 0。</summary>
    public int Depth
    {
        get => depth;
        set
        {
            if (depth == value) return;
            depth = value;
            Raise(nameof(Depth));
            Raise(nameof(Indent));
        }
    }

    public Thickness Indent => new(depth * 14, 0, 0, 0);

    protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(propertyName);
        return true;
    }

    protected void Raise(string? propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

internal sealed class ChangelistDirRow(string name, string fullPath, int count, bool isExpanded) : ChangelistRowItem
{
    public string Name { get; } = name;
    public string FullPath { get; } = fullPath;
    public int Count { get; } = count;
    public bool IsExpanded { get; } = isExpanded;
    public Bitmap Icon => P4VIcons.DepotFolderIcon;
    public string Chevron => IsExpanded ? "▾" : "▸";
    public string CountLabel => Count.ToString(CultureInfo.InvariantCulture);
    public string Tooltip => FullPath.StartsWith("virtual:", StringComparison.Ordinal)
        ? Tr("changelists.virtualGroupTip", Count)
        : Tr("changelists.folderTip", FullPath, Count);
}

internal sealed class ChangelistFileRow(P4ChangelistAsset asset) : ChangelistRowItem
{
    private IReadOnlyList<TreeViewItem> businessTreeItems = [];
    private IReadOnlyList<TreeViewItem> diagnosticTreeItems = [];
    private TreeViewItem? selectedBusinessItem;
    private TreeViewItem? selectedDiagnosticItem;
    private bool showEmbeddedNavigation;
    private bool isDiagnosticsExpanded;
    private string? diagnosticsTooltip;
    private Action<NavigationNode>? onNodeSelected;
    private Action<bool>? onDiagnosticsExpandedChanged;
    private int addedLines;
    private int removedLines;
    private bool hasStats;
    private bool showListPath;

    internal P4ChangelistAsset Asset { get; } = asset;
    internal ComparisonFocus? Focus { get; set; }
    internal DiffSessionSettings? Settings { get; set; }
    internal string? Error { get; set; }
    internal RowStatsState StatsState { get; set; }

    public bool ShowEmbeddedNavigation
    {
        get => showEmbeddedNavigation;
        private set => SetField(ref showEmbeddedNavigation, value);
    }

    public IReadOnlyList<TreeViewItem> BusinessTreeItems
    {
        get => businessTreeItems;
        private set => SetField(ref businessTreeItems, value);
    }

    public IReadOnlyList<TreeViewItem> DiagnosticTreeItems
    {
        get => diagnosticTreeItems;
        private set => SetField(ref diagnosticTreeItems, value);
    }

    public TreeViewItem? SelectedBusinessItem
    {
        get => selectedBusinessItem;
        set
        {
            if (!SetField(ref selectedBusinessItem, value)) return;
            if (value?.DataContext is NavigationNode node)
            {
                if (selectedDiagnosticItem != null) SetField(ref selectedDiagnosticItem, null, nameof(SelectedDiagnosticItem));
                onNodeSelected?.Invoke(node);
            }
        }
    }

    public TreeViewItem? SelectedDiagnosticItem
    {
        get => selectedDiagnosticItem;
        set
        {
            if (!SetField(ref selectedDiagnosticItem, value)) return;
            if (value?.DataContext is NavigationNode node)
            {
                if (selectedBusinessItem != null) SetField(ref selectedBusinessItem, null, nameof(SelectedBusinessItem));
                onNodeSelected?.Invoke(node);
            }
        }
    }

    public bool IsDiagnosticsExpanded
    {
        get => isDiagnosticsExpanded;
        set
        {
            if (!SetField(ref isDiagnosticsExpanded, value)) return;
            onDiagnosticsExpandedChanged?.Invoke(value);
        }
    }

    public string? DiagnosticsTooltip
    {
        get => diagnosticsTooltip;
        private set => SetField(ref diagnosticsTooltip, value);
    }

    internal void SetEmbeddedNavigation(
        IReadOnlyList<TreeViewItem> businessItems,
        IReadOnlyList<TreeViewItem> diagnosticItems,
        TreeViewItem? selectedBusiness,
        TreeViewItem? selectedDiagnostic,
        bool diagnosticsExpanded,
        string? diagnosticsTip,
        Action<NavigationNode> selectNode,
        Action<bool> toggleDiagnostics)
    {
        onNodeSelected = selectNode;
        onDiagnosticsExpandedChanged = toggleDiagnostics;
        BusinessTreeItems = businessItems;
        DiagnosticTreeItems = diagnosticItems;
        SelectedBusinessItem = selectedBusiness;
        SelectedDiagnosticItem = selectedDiagnostic;
        IsDiagnosticsExpanded = diagnosticsExpanded;
        DiagnosticsTooltip = diagnosticsTip;
        ShowEmbeddedNavigation = true;
    }

    internal void ClearEmbeddedNavigation()
    {
        onNodeSelected = null;
        onDiagnosticsExpandedChanged = null;
        ShowEmbeddedNavigation = false;
        BusinessTreeItems = [];
        DiagnosticTreeItems = [];
        SelectedBusinessItem = null;
        SelectedDiagnosticItem = null;
        IsDiagnosticsExpanded = false;
        DiagnosticsTooltip = null;
    }

    public string DepotPath => Asset.DepotPath;
    public string FileName { get; } = P4ChangelistSource.DisplayPath(asset.DepotPath[(asset.DepotPath.LastIndexOf('/') + 1)..]);

    private string? displayName;

    /// <summary>CL 描述里的可读名；有映射时行内用它当标题，hash 退到右侧。</summary>
    public string? DisplayName
    {
        get => displayName;
        set
        {
            if (!SetField(ref displayName, value)) return;
            Raise(nameof(HasDisplayName));
            Raise(nameof(PrimaryLabel));
            Raise(nameof(RowTooltip));
        }
    }

    public bool HasDisplayName => !string.IsNullOrEmpty(displayName);

    public string PrimaryLabel => HasDisplayName ? displayName! : FileName;

    /// <summary>可读名占住主位后，hash 压暗收窄放在右侧，方便和 P4V 对照。</summary>
    public string ShortHash { get; } = ShortStem(asset.DepotPath);

    private static string ShortStem(string depotPath)
    {
        var name = depotPath[(depotPath.LastIndexOf('/') + 1)..];
        var dot = name.LastIndexOf('.');
        var stem = dot > 0 ? name[..dot] : name;
        return stem.Length <= 8 ? stem : stem[..8] + "…";
    }

    /// <summary>改动量由后台渐进计算，未算出前不显示。</summary>
    public bool HasStats
    {
        get => hasStats;
        private set => SetField(ref hasStats, value);
    }

    public int AddedLines
    {
        get => addedLines;
        private set => SetField(ref addedLines, value);
    }

    public int RemovedLines
    {
        get => removedLines;
        private set => SetField(ref removedLines, value);
    }

    public string StatsLabel => HasStats ? $"+{AddedLines}  −{RemovedLines}" : "";

    /// <summary>算过但行数没变的文件（移动、只改格式）不占位，否则满屏 +0 −0。</summary>
    public bool ShowStats => HasStats && (AddedLines != 0 || RemovedLines != 0);

    internal void SetStats(int added, int removed)
    {
        AddedLines = added;
        RemovedLines = removed;
        HasStats = true;
        Raise(nameof(StatsLabel));
        Raise(nameof(ShowStats));
        Raise(nameof(RowTooltip));
    }
    public bool IsAdded => Asset.Left == null && (Asset.Right != null || Asset.UsesLocalRight);
    public bool IsRemoved => Asset.Left != null && Asset.Right == null && !Asset.UsesLocalRight;
    private bool IsMoved => Asset.Action == "move/add" && Asset.Left != null && (Asset.Right != null || Asset.UsesLocalRight);
    public string ActionLabel => IsAdded ? Tr("common.added") : IsRemoved ? Tr("common.deleted") : IsMoved ? Tr("common.moved") : Tr("common.modified");
    public Bitmap ActionIcon => P4VIcons.ForAction(Asset.Action, IsAdded, IsRemoved);
    public string CategoryLabel => Asset.IsText ? "文本" : Asset.IsImage ? "图片" : ClassifyAsset(DepotPath, FileName);
    public string CategoryDisplay => CategoryDisplayName(CategoryLabel);

    internal static string NormalizeCategory(string? category)
    {
        if (string.IsNullOrWhiteSpace(category)) return "全部";
        foreach (var id in CategoryIds)
            if (category == id || category == CategoryDisplayName(id)) return id;
        return category;
    }

    internal static string CategoryDisplayName(string category) => category switch
    {
        "全部" => Tr("changelists.categoryAll"),
        "文本" => Tr("common.text"),
        "图片" => Tr("changelists.image"),
        "关卡" => Tr("changelists.level"),
        "材质" => Tr("common.material"),
        "贴图" => Tr("common.texture"),
        "模型" => Tr("common.model"),
        "蓝图" => Tr("common.blueprint"),
        "数据表" => Tr("changelists.dataTable"),
        "配置" => Tr("changelists.config"),
        "特效" => Tr("changelists.effect"),
        "动画" => Tr("changelists.animation"),
        "资产" => Tr("common.asset"),
        _ => category,
    };

    private static readonly string[] CategoryIds =
        ["全部", "文本", "图片", "关卡", "材质", "贴图", "模型", "蓝图", "数据表", "配置", "特效", "动画", "资产"];
    public string RevisionLabel => Asset.UsesLocalRight
        ? (Asset.Left == null ? Tr("changelists.localAdd") : Tr("changelists.revToLocal", Revision(Asset.Left)))
        : IsAdded ? Revision(Asset.Right)
        : IsRemoved ? Revision(Asset.Left)
        : $"{Revision(Asset.Left)} → {Revision(Asset.Right)}";
    public string PathTooltip => Asset.Left is { } before && !StringComparer.Ordinal.Equals(before.DepotPath, Asset.DepotPath)
        ? $"{before.DepotPath}\n→ {Asset.DepotPath}" : Asset.DepotPath;

    /// <summary>列表模式下的路径：只留最后一段，避免在窄列里挤成一团省略号。</summary>
    public string ListPath { get; } = P4ChangelistSource.DisplayPath(ListDirectory(asset.DepotPath));

    public bool ShowListPath
    {
        get => showListPath;
        set => SetField(ref showListPath, value);
    }

    /// <summary>行内只留图标、文件名和改动量，其余信息收进 tooltip。</summary>
    public string RowTooltip =>
        (HasDisplayName ? $"{displayName}\n" : "") +
        $"{PathTooltip}\n{ActionLabel} · {CategoryDisplay} · {RevisionLabel}" +
        (HasStats ? ShowStats ? $"\n+{AddedLines}  −{RemovedLines}" : Tr("changelists.noLineChange") : "");

    private static string ListDirectory(string depotPath)
    {
        var separator = depotPath.LastIndexOf('/');
        if (separator <= 0) return "";
        var directory = depotPath[..separator];
        return "…/" + directory[(directory.LastIndexOf('/') + 1)..];
    }

    private static string Revision(P4AssetRevision? value) =>
        value == null ? Tr("changelists.noRevision") : "#" + value.Revision.ToString(CultureInfo.InvariantCulture);

    private static string ClassifyAsset(string depotPath, string name)
    {
        if (depotPath.Contains("/__ExternalActors__/", StringComparison.OrdinalIgnoreCase)) return "Actor";
        if (depotPath.EndsWith(".umap", StringComparison.OrdinalIgnoreCase)) return "关卡";
        if (name.StartsWith("MI_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("M_", StringComparison.OrdinalIgnoreCase)) return "材质";
        if (name.StartsWith("T_", StringComparison.OrdinalIgnoreCase)) return "贴图";
        if (name.StartsWith("SM_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("SK_", StringComparison.OrdinalIgnoreCase)) return "模型";
        if (name.StartsWith("BP_", StringComparison.OrdinalIgnoreCase)) return "蓝图";
        if (name.StartsWith("DT_", StringComparison.OrdinalIgnoreCase)) return "数据表";
        if (name.StartsWith("DA_", StringComparison.OrdinalIgnoreCase)) return "配置";
        if (name.StartsWith("NS_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("FX_", StringComparison.OrdinalIgnoreCase)) return "特效";
        if (name.StartsWith("AM_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("AS_", StringComparison.OrdinalIgnoreCase)) return "动画";
        return "资产";
    }
}

/// <summary>
/// 树内定位：只改树自己的 ScrollViewer.Offset，不惊动外层列表。
/// 选中项可能落在刚展开的分组里，展开后要先等一次布局才能量出正确偏移，所以未测量时重试。
/// </summary>
internal static class TreeReveal
{
    public static void Reveal(TreeViewItem item, int attempts = 3)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (TryReveal(item) || attempts <= 0) return;
            Reveal(item, attempts - 1);
        }, DispatcherPriority.Background);
    }

    private static bool TryReveal(TreeViewItem item)
    {
        if (item.Bounds.Height <= 0 || item.FindAncestorOfType<TreeView>() is not { } tree) return false;
        if (tree.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is not { } viewer) return false;
        if (viewer.Viewport.Height <= 0 || item.TranslatePoint(new Point(0, 0), viewer) is not { } top) return false;

        var offset = viewer.Offset;
        if (top.Y < 0) offset = offset.WithY(offset.Y + top.Y);
        else if (top.Y + item.Bounds.Height > viewer.Viewport.Height)
            offset = offset.WithY(offset.Y + top.Y + item.Bounds.Height - viewer.Viewport.Height);
        else return true;
        viewer.Offset = offset;
        return true;
    }
}
