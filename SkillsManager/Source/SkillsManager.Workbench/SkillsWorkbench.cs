using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using FluentIcons.Common;
using Heron.ClientControls.Buttons;
using Heron.ClientControls.Notifications;
using Heron.ClientControls.Text;
using Heron.ClientFramework.Shell;
using Glyph = FluentIcons.Common.Icon;

namespace SkillsManager;

public sealed partial class SkillsWorkbench : UserControl
{
    private readonly Settings settings;
    private readonly ToastManager toastManager = new();
    private readonly ToastHost toastHost;
    private readonly TextBox filterBox;
    private readonly ComboBox scopeBox = new() { HorizontalAlignment = HorizontalAlignment.Stretch, Height = 28, MinHeight = 28, FontSize = 12 };
    private readonly ListBox skillList = new();
    private readonly Border detailHost = new();
    private readonly TextBlock catalogCount = HeronUi.Text("0 项", "textMeta", wrap: false);
    private readonly IconButton refreshButton;
    private readonly IconButton syncAllButton;
    private readonly TextBlock titleCountText = HeronUi.Text("", "textMeta", wrap: false);
    private readonly IconButton footerSourceButton;
    private readonly TextBlock footerSummary = HeronUi.Text("", "textMeta", ellipsis: true);
    private readonly IconButton footerWarningButton;
    private readonly Grid columnsGrid;
    private readonly Control footerLeading;
    private readonly Control footerTrailing;

    private Snapshot source = new([], []);
    private (Agent Agent, Snapshot Snapshot)[] targets = [];
    private Dictionary<string, string> descriptions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (Skill Original, string Text)> drafts = new(StringComparer.OrdinalIgnoreCase);

    private bool busy;
    private bool rebuildingList;
    private string activeTabKey = "doc";
    private bool rawEditMode;
    private CancellationTokenSource? previewLoad;
    private Window? activeDialog;
    private string[] scanWarnings = [];
    private Func<Task>? saveCurrentAction;
    private Action? toggleFindAction;

    public bool IsBusy => busy;
    public bool HasUnsavedDrafts => drafts.Count > 0;
    public Control FooterLeading => footerLeading;
    public Control FooterTrailing => footerTrailing;
    public Control ToastOverlay => toastHost;

    private string BackupRoot => Path.Combine(Settings.DataRoot, "Backups");

    private sealed record ScopeOption(string Key, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record Version(string Label, Skill Skill, Agent Location, bool IsSource = false)
    {
        public override string ToString() => Label;
    }

    private sealed record SkillHealth(int InstalledCount, int SyncedCount, int UpdatableCount, int AttentionCount, int ConflictCount, bool InSource, bool Ambiguous);

    public static StyleInclude CreateWorkbenchStyle() => new(new Uri("avares://SkillsManager.Workbench/"))
    {
        Source = new Uri("avares://SkillsManager.Workbench/Workbench.axaml")
    };

    public SkillsWorkbench(bool embeddedChrome = false, string? versionText = null, Action? onOpenNewWindow = null)
    {
        Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://AvaloniaEdit/"))
        {
            Source = new Uri("avares://AvaloniaEdit/Themes/Base.xaml")
        });
        Styles.Add(CreateWorkbenchStyle());

        toastHost = new ToastHost
        {
            Manager = toastManager,
            Placement = ToastPlacement.BottomRight,
            MaxToasts = 3
        };

        try { settings = Settings.Load(); }
        catch (Exception error)
        {
            settings = new();
            Notify("配置读取失败", error.Message, ToastKind.Warning);
        }

        footerSourceButton = HeronUi.Button(settings.SourceRoot, Glyph.Library, ButtonRole.Link, ButtonSize.Small, "点击打开工作区设置切换技能源");
        footerSourceButton.Click += async (_, _) => await Run(WorkspaceSettings);

        footerWarningButton = HeronUi.Button("", Glyph.Warning, ButtonRole.Link, ButtonSize.Small, "查看扫描问题详情");
        footerWarningButton.IsVisible = false;
        footerWarningButton.Bind(TemplatedControl.ForegroundProperty, new DynamicResourceExtension("WarningFgBrush"));
        footerWarningButton.Click += async (_, _) => await Run(ScanDetails);

        footerLeading = HeronUi.Row(8, footerSourceButton, HeronUi.VDivider(12), footerSummary);
        footerTrailing = footerWarningButton;

        // Left sidebar (catalog header + search + scope + skill list)
        var newSkillBtn = HeronUi.Button(null, Glyph.Add, ButtonRole.Flat, ButtonSize.CompactIcon, "新建技能 (Ctrl+N)", iconSize: 15);
        newSkillBtn.Click += async (_, _) => await Run(CreateSkill);

        var importBtn = HeronUi.Button(null, Glyph.FolderAdd, ButtonRole.Flat, ButtonSize.CompactIcon, "导入技能文件夹", iconSize: 15);
        importBtn.Click += async (_, _) => await Run(ImportFolder);

        syncAllButton = HeronUi.Button(null, Glyph.ArrowSync, ButtonRole.Flat, ButtonSize.CompactIcon, "一键同步所有可更新的技能", iconSize: 15);
        syncAllButton.IsVisible = false;
        syncAllButton.ShowDot = true;
        syncAllButton.Bind(IconButton.DotBrushProperty, new DynamicResourceExtension("InfoIconBrush"));
        syncAllButton.Click += async (_, _) => await Run(SyncAllSafeUpdates);

        refreshButton = HeronUi.Button(null, Glyph.ArrowClockwise, ButtonRole.Flat, ButtonSize.CompactIcon, "刷新技能目录 (F5)", iconSize: 15);
        refreshButton.Click += async (_, _) => await Run(Refresh);

        var sideHeader = new Grid { ColumnDefinitions = new("*,Auto"), Margin = new Thickness(10, 6, 6, 4) };
        var catalogTitle = HeronUi.Text("技能目录", "textBody", wrap: false);
        catalogTitle.FontWeight = FontWeight.SemiBold;
        catalogTitle.FontSize = 12.5;
        sideHeader.Children.Add(HeronUi.Row(6, catalogTitle, catalogCount));
        HeronUi.SetCol(sideHeader, HeronUi.Row(1, newSkillBtn, importBtn, syncAllButton, refreshButton), 1);

        filterBox = HeronUi.SearchInput("搜索技能名称或描述…", out _);
        filterBox.TextChanged += (_, _) => RebuildList();
        scopeBox.SelectionChanged += (_, _) => { if (!rebuildingList) RebuildList(); };

        var filterPanel = new StackPanel { Spacing = 5, Margin = new Thickness(8, 0, 8, 7), Children = { filterBox, scopeBox } };

        skillList.Classes.Add("skillItems");
        skillList.ItemTemplate = new FuncDataTemplate<string>((name, _) => SkillItem(name ?? ""));
        skillList.SelectionChanged += (_, _) => { if (!rebuildingList) ShowSkill(); };

        var leftGrid = new Grid { RowDefinitions = new("Auto,Auto,Auto,*") };
        leftGrid.Children.Add(sideHeader);
        HeronUi.SetRow(leftGrid, filterPanel, 1);
        HeronUi.SetRow(leftGrid, HeronUi.HLine(), 2);
        HeronUi.SetRow(leftGrid, skillList, 3);

        var leftPane = new Border { Child = leftGrid };
        leftPane.Classes.Add("workbenchSidePane");

        // Right pane + Heron column splitter
        var savedWidth = settings.SidebarWidth is >= 210 and <= 400 ? settings.SidebarWidth.Value : 276;
        columnsGrid = new Grid { ColumnDefinitions = new($"{savedWidth},5,*") };
        columnsGrid.ColumnDefinitions[0].MinWidth = 220;
        columnsGrid.ColumnDefinitions[0].MaxWidth = 400;
        columnsGrid.ColumnDefinitions[2].MinWidth = 420;

        var splitter = new GridSplitter();
        splitter.Classes.Add("columnSplitter");
        ToolTip.SetTip(splitter, "拖拽调整侧栏宽度");

        columnsGrid.Children.Add(leftPane);
        HeronUi.SetCol(columnsGrid, splitter, 1);
        HeronUi.SetCol(columnsGrid, detailHost, 2);

        if (embeddedChrome)
        {
            var topGrid = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 10 };
            topGrid.Children.Add(CreateStandaloneTitleContent(includeBadge: false));

            var rightActions = HeronUi.Row(4);
            var backupBtn = HeronUi.Button("备份", Glyph.History, ButtonRole.Flat, ButtonSize.Small, "查看备份历史与恢复");
            backupBtn.Click += async (_, _) => await Run(RestoreBackup);
            var settingsBtn = HeronUi.Button("设置", Glyph.Settings, ButtonRole.Flat, ButtonSize.Small, "工作区与工具目录设置 (Ctrl+,)");
            settingsBtn.Click += async (_, _) => await Run(WorkspaceSettings);
            rightActions.Children.Add(backupBtn);
            rightActions.Children.Add(settingsBtn);

            if (onOpenNewWindow is not null)
            {
                var popoutBtn = HeronUi.Button(null, Glyph.Open, ButtonRole.Flat, ButtonSize.CompactIcon, "在独立窗口打开 Skills 管理器");
                popoutBtn.Click += (_, _) => onOpenNewWindow();
                rightActions.Children.Add(popoutBtn);
            }
            if (!string.IsNullOrWhiteSpace(versionText))
            {
                var ver = HeronUi.Text(versionText, "textMeta", wrap: false);
                ver.Margin = new Thickness(6, 0, 2, 0);
                rightActions.Children.Add(ver);
            }
            HeronUi.SetCol(topGrid, rightActions, 2);

            var topBar = new Border { Child = topGrid, Padding = new Thickness(12, 4), BorderThickness = new Thickness(0, 0, 0, 1) };
            topBar.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
            topBar.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultBrush"));

            var bottomGrid = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
            bottomGrid.Children.Add(footerLeading);
            HeronUi.SetCol(bottomGrid, footerTrailing, 1);
            var bottomBar = new Border { Child = bottomGrid, Padding = new Thickness(10, 3), BorderThickness = new Thickness(0, 1, 0, 0) };
            bottomBar.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgSurfaceSubtleBrush"));
            bottomBar.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultBrush"));

            var layout = new Grid { RowDefinitions = new("Auto,*,Auto") };
            layout.Children.Add(topBar);
            HeronUi.SetRow(layout, columnsGrid, 1);
            HeronUi.SetRow(layout, bottomBar, 2);

            var rootPanel = new Grid { Children = { layout, toastHost } };
            Content = rootPanel;
        }
        else
        {
            Content = columnsGrid;
        }

        // Global keyboard shortcuts scoped to workbench
        AddHandler(KeyDownEvent, OnGlobalKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    public Control CreateStandaloneTitleContent(bool includeBadge = true)
    {
        var titleText = HeronUi.Text("Skills 管理器", "textBody", wrap: false);
        titleText.FontWeight = FontWeight.SemiBold;
        titleText.FontSize = 13;

        var titlePill = new Border { Child = titleCountText };
        titlePill.Classes.Add("countPill");
        if (!includeBadge)
            return HeronUi.Row(8, titleText, titlePill);

        var brandBadge = new Border
        {
            Width = 22,
            Height = 22,
            VerticalAlignment = VerticalAlignment.Center,
            Child = HeronUi.Icon(Glyph.PuzzlePiece, 13, "AccentBrush", IconVariant.Filled)
        };
        brandBadge.Bind(Border.BackgroundProperty, new DynamicResourceExtension("AccentSubtleBrush"));
        return HeronUi.Row(8, brandBadge, titleText, titlePill);
    }

    public Control CreateStandaloneTitleActions() => HeronUi.Row(6,
        HeronUi.TitleAction(Glyph.History, "备份", "查看备份历史与恢复", () => _ = Run(RestoreBackup)),
        HeronUi.TitleAction(Glyph.Settings, "设置", "工作区与工具目录设置 (Ctrl+,)", () => _ = Run(WorkspaceSettings)));

    public Task RefreshAsync() => Run(Refresh);

    public void PersistState() => TryPersistSidebarWidth();

    public Task<bool> ConfirmCloseAsync() => ShowDialogAsync(
        "关闭技能管理器",
        HeronUi.Text($"当前有 {drafts.Count} 份未保存的文档草稿。关闭将丢弃这些草稿，磁盘上的 SKILL.md 保持不变。"),
        "丢弃并关闭",
        ButtonRole.DangerSolid,
        Glyph.Dismiss,
        Glyph.Warning,
        width: 460);

    private Window? OwnerWindow => activeDialog ?? TopLevel.GetTopLevel(this) as Window;

    private IStorageProvider? GetStorageProvider() => (activeDialog ?? TopLevel.GetTopLevel(this))?.StorageProvider;

    private IClipboard? GetClipboard() => TopLevel.GetTopLevel(this)?.Clipboard;

    private void OnGlobalKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5)
        {
            e.Handled = true;
            _ = Run(Refresh);
            return;
        }
        if ((e.KeyModifiers & KeyModifiers.Control) == 0) return;
        switch (e.Key)
        {
            case Key.N:
                e.Handled = true;
                _ = Run(CreateSkill);
                break;
            case Key.OemComma:
                e.Handled = true;
                _ = Run(WorkspaceSettings);
                break;
            case Key.S when saveCurrentAction is not null:
                e.Handled = true;
                _ = Run(saveCurrentAction);
                break;
            case Key.F:
                if (activeTabKey == "doc" && toggleFindAction is not null)
                {
                    e.Handled = true;
                    toggleFindAction();
                }
                else
                {
                    e.Handled = true;
                    filterBox.Focus();
                    filterBox.SelectAll();
                }
                break;
        }
    }

    private void TryPersistSidebarWidth()
    {
        try
        {
            var w = columnsGrid.ColumnDefinitions[0].ActualWidth;
            if (w >= 210 && w <= 400 && Math.Abs((settings.SidebarWidth ?? 0) - w) > 2)
            {
                settings.SidebarWidth = Math.Round(w);
                settings.Save();
            }
        }
        catch { }
    }

    private void Notify(string title, string message, ToastKind kind = ToastKind.Information)
    {
        toastManager.Show(new ToastOptions
        {
            Title = title,
            Message = message,
            Kind = kind,
            Duration = kind == ToastKind.Error ? TimeSpan.FromSeconds(7) : TimeSpan.FromSeconds(4)
        });
    }

    private async Task Run(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        refreshButton.IsLoading = true;
        try { await action(); }
        catch (Exception error)
        {
            Notify("操作失败", error.Message, ToastKind.Error);
        }
        finally
        {
            refreshButton.IsLoading = false;
            busy = false;
        }
    }

    private async Task<string?> Pick(string title)
    {
        var provider = GetStorageProvider();
        if (provider is null) return null;
        var items = await provider.OpenFolderPickerAsync(new() { Title = title, AllowMultiple = false });
        return items.FirstOrDefault()?.TryGetLocalPath();
    }

    private async Task ChooseSource()
    {
        var folder = await Pick("选择唯一技能源目录（例如仓库的 skills 子目录）");
        if (folder is not null) await SetSource(folder);
    }

    private async Task SetSource(string? folder)
    {
        var root = SkillStore.Full(folder ?? Settings.DefaultSourceRoot);
        SkillStore.CheckPath(root);
        if (SkillStore.Overlaps(root, BackupRoot) || settings.Agents().Any(a => SkillStore.Overlaps(root, a.Root)))
            throw new IOException("源目录不能与备份或工具安装目录重叠。");
        settings.Source = folder is null ? null : root;
        settings.Save();
        Notify("技能源已切换", $"{settings.SourceRoot}（未移动或复制任何文件）", ToastKind.Success);
        await Refresh();
    }

    private SkillHealth EvaluateHealth(string name)
    {
        var inSource = source.Skills.TryGetValue(name, out var upstream);
        var ambiguous = source.Ambiguous?.Contains(name) == true;
        int installed = 0, synced = 0, updatable = 0, attention = 0, conflict = 0;
        foreach (var (agent, snapshot) in targets)
        {
            if (!snapshot.Skills.TryGetValue(name, out var copy)) continue;
            installed++;
            if (!inSource) continue;
            var st = VersionState(upstream, copy, agent.Root, name);
            if (st == "与源一致") synced++;
            else if (st == "可更新") updatable++;
            else if (st.StartsWith("冲突")) conflict++;
            else attention++;
        }
        return new(installed, synced, updatable, attention, conflict, inSource, ambiguous);
    }

    private bool HasDraftForSkill(string name)
    {
        if (source.Skills.TryGetValue(name, out var upstream) && drafts.ContainsKey(upstream.Folder)) return true;
        return targets.Any(t => t.Snapshot.Skills.TryGetValue(name, out var s) && drafts.ContainsKey(s.Folder));
    }

    private Control SkillItem(string name)
    {
        var health = EvaluateHealth(name);
        var hasDraft = HasDraftForSkill(name);

        var (glyph, iconBrush) = health switch
        {
            { Ambiguous: true } or { ConflictCount: > 0 } => (Glyph.ErrorCircle, "DangerIconBrush"),
            { UpdatableCount: > 0 } => (Glyph.ArrowSync, "InfoIconBrush"),
            { AttentionCount: > 0 } => (Glyph.Warning, "WarningIconBrush"),
            { InSource: false } => (Glyph.Tag, "FgMetaBrush"),
            { InstalledCount: > 0 } => (Glyph.CheckmarkCircle, "SuccessIconBrush"),
            _ => (Glyph.DocumentText, "FgSecondaryBrush")
        };

        var titleText = new TextBlock
        {
            Text = name,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleText.Classes.Add("skillItemTitle");
        titleText.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("FgPrimaryBrush"));

        var titleRow = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 4 };
        titleRow.Children.Add(titleText);

        var indicators = HeronUi.Row(4);
        if (hasDraft)
        {
            var draftMark = new Border { Width = 5, Height = 5, VerticalAlignment = VerticalAlignment.Center };
            draftMark.Bind(Border.BackgroundProperty, new DynamicResourceExtension("WarningIconBrush"));
            ToolTip.SetTip(draftMark, "有未保存草稿");
            indicators.Children.Add(draftMark);
        }
        if (health.ConflictCount > 0 || health.Ambiguous)
            indicators.Children.Add(HeronUi.CountPill(health.Ambiguous ? "冲突" : $"冲突 {health.ConflictCount}", "warning"));
        else if (health.UpdatableCount > 0)
            indicators.Children.Add(HeronUi.CountPill($"更新 {health.UpdatableCount}", "accent"));
        else if (health.AttentionCount > 0)
            indicators.Children.Add(HeronUi.CountPill($"差异 {health.AttentionCount}", "warning"));
        else if (!health.InSource)
            indicators.Children.Add(HeronUi.CountPill("未纳管"));
        HeronUi.SetCol(titleRow, indicators, 1);

        var desc = descriptions.GetValueOrDefault(name, "");
        var subText = string.IsNullOrEmpty(desc)
            ? (health.InSource ? $"已装 {health.InstalledCount} 个工具" : $"仅在 {health.InstalledCount} 个工具中")
            : $"{health.InstalledCount} 工具 · {desc}";
        var sub = HeronUi.Text(subText, "textMeta", ellipsis: true);

        var textCol = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center, Children = { titleRow, sub } };

        var row = new Grid { ColumnDefinitions = new("18,*"), ColumnSpacing = 7, Margin = new Thickness(10, 5, 8, 5) };
        row.Children.Add(HeronUi.Icon(glyph, 15, iconBrush));
        HeronUi.SetCol(row, textCol, 1);

        var tip = string.IsNullOrEmpty(desc) ? name : $"{name}\n{desc}";
        ToolTip.SetTip(row, tip);

        var selBar = new Border();
        selBar.Classes.Add("workbenchSelBar");

        var container = new Panel { Children = { row, selBar } };
        container.ContextMenu = BuildSkillContextMenu(name);
        return container;
    }

    private ContextMenu BuildSkillContextMenu(string name)
    {
        var menu = new ContextMenu();
        var inSource = source.Skills.TryGetValue(name, out var upstream);
        var primarySkill = upstream ?? targets.Select(t => t.Snapshot.Skills.GetValueOrDefault(name)).FirstOrDefault(s => s is not null);

        if (primarySkill is not null)
        {
            var version = inSource
                ? new Version("技能源", upstream!, SourceLocation(upstream), IsSource: true)
                : targets.Where(t => t.Snapshot.Skills.ContainsKey(name))
                    .Select(t => new Version(t.Agent.Name, t.Snapshot.Skills[name], t.Agent))
                    .First();

            menu.Items.Add(MenuItem(inSource ? "从源下发到工具…" : "复制到其他工具…", Glyph.ArrowUpload, () => _ = Run(() => Deploy(version))));
            if (!inSource && source.Ambiguous?.Contains(name) != true)
                menu.Items.Add(MenuItem("收录到技能源", Glyph.ArrowImport, () => _ = Run(() => Transfer(primarySkill, [(SourceLocation(null, name), null)]))));
            menu.Items.Add(new Separator());
            menu.Items.Add(MenuItem("打开目录", Glyph.FolderOpen, () => _ = Run(() => OpenPath(primarySkill.Folder))));
            menu.Items.Add(MenuItem("复制路径", Glyph.Copy, () => _ = CopyTextAsync(primarySkill.Folder, "技能路径")));
            if (inSource)
            {
                menu.Items.Add(new Separator());
                menu.Items.Add(MenuItem("从技能源移除…", Glyph.Delete, () => _ = Run(() => Remove(version))));
            }
        }
        return menu;

        static MenuItem MenuItem(string header, Glyph glyph, Action onClick)
        {
            var item = new MenuItem { Header = header, Icon = HeronUi.Icon(glyph, 14, "FgSecondaryBrush") };
            item.Click += (_, _) => onClick();
            return item;
        }
    }

    private string BuildScanSummaryText() =>
        $"技能源：{settings.SourceRoot}  ·  {targets.Length} 个 Agent  ·  源 {source.Skills.Count} 项" +
        (scanWarnings.Length == 0 ? "" : $"  ·  {scanWarnings.Length} 个扫描问题");

    private async Task Refresh()
    {
        var roots = settings.Agents().ToArray();
        var (scannedSource, scannedTargets, scannedDescriptions) = await Task.Run(() =>
        {
            var src = SkillStore.Scan(settings.SourceRoot, recursive: true);
            var tgts = roots.Select(a => (a, SkillStore.Scan(a.Root))).ToArray();
            var descs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, skill) in src.Skills)
                descs[name] = SkillDocument.ReadSummary(skill);
            foreach (var (_, snap) in tgts)
            {
                foreach (var (name, skill) in snap.Skills)
                    if (!descs.ContainsKey(name)) descs[name] = SkillDocument.ReadSummary(skill);
            }
            return (src, tgts, descs);
        });

        source = scannedSource;
        targets = scannedTargets;
        descriptions = scannedDescriptions;
        scanWarnings = source.Warnings.Concat(targets.SelectMany(t => t.Snapshot.Warnings)).ToArray();

        // Count global safe updates & attention items
        var allNames = source.Skills.Keys.Concat(targets.SelectMany(t => t.Snapshot.Skills.Keys))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var totalSafeUpdates = 0;
        var needAttentionSkills = 0;
        foreach (var n in allNames)
        {
            var h = EvaluateHealth(n);
            totalSafeUpdates += h.UpdatableCount;
            if (h.UpdatableCount > 0 || h.AttentionCount > 0 || h.ConflictCount > 0 || h.Ambiguous || HasDraftForSkill(n))
                needAttentionSkills++;
        }

        titleCountText.Text = $"{allNames.Length} 技能";
        syncAllButton.IsVisible = totalSafeUpdates > 0;
        ToolTip.SetTip(syncAllButton, $"一键同步 {totalSafeUpdates} 处可更新的 Agent 副本");

        footerSourceButton.Text = settings.SourceRoot;
        ToolTip.SetTip(footerSourceButton, $"当前技能源：{settings.SourceRoot}（点击切换）");
        footerSummary.Text = $"{targets.Length} 个 Agent  ·  源 {source.Skills.Count} 项";
        footerWarningButton.IsVisible = scanWarnings.Length > 0;
        footerWarningButton.Text = $"{scanWarnings.Length} 个扫描问题";

        var unmanagedCount = allNames.Count(n => !source.Skills.ContainsKey(n));
        var chosenKey = (scopeBox.SelectedItem as ScopeOption)?.Key ?? "all";
        var scopes = new List<ScopeOption>
        {
            new("all", $"全部技能 ({allNames.Length})"),
            new("attention", $"需处理 / 有差异 ({needAttentionSkills})"),
            new("managed", $"已纳管 · 源内 ({source.Skills.Count})"),
            new("unmanaged", $"未纳管 · 仅工具 ({unmanagedCount})")
        };
        foreach (var (agent, snap) in targets)
            scopes.Add(new("agent:" + agent.Name, $"{agent.Name} ({snap.Skills.Count})"));

        var selected = skillList.SelectedItem as string;
        rebuildingList = true;
        try
        {
            scopeBox.ItemsSource = scopes;
            var idx = scopes.FindIndex(s => s.Key == chosenKey);
            scopeBox.SelectedIndex = Math.Max(0, idx);
        }
        finally { rebuildingList = false; }

        RebuildList(selected);
    }

    private void RebuildList(string? prefer = null)
    {
        prefer ??= skillList.SelectedItem as string;
        var scopeKey = (scopeBox.SelectedItem as ScopeOption)?.Key ?? "all";
        IEnumerable<string> names = scopeKey switch
        {
            "managed" => source.Skills.Keys,
            "unmanaged" => targets.SelectMany(t => t.Snapshot.Skills.Keys).Where(n => !source.Skills.ContainsKey(n)),
            "attention" => source.Skills.Keys.Concat(targets.SelectMany(t => t.Snapshot.Skills.Keys))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(n =>
                {
                    var h = EvaluateHealth(n);
                    return h.UpdatableCount > 0 || h.AttentionCount > 0 || h.ConflictCount > 0 || h.Ambiguous || HasDraftForSkill(n);
                }),
            string k when k.StartsWith("agent:", StringComparison.Ordinal) =>
                targets.Where(t => t.Agent.Name == k[6..]).SelectMany(t => t.Snapshot.Skills.Keys),
            _ => source.Skills.Keys.Concat(targets.SelectMany(t => t.Snapshot.Skills.Keys))
        };

        var query = filterBox.Text?.Trim() ?? "";
        var display = names
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(n => string.IsNullOrEmpty(query) ||
                        n.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        descriptions.GetValueOrDefault(n, "").Contains(query, StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        catalogCount.Text = $"{display.Length} 项";
        rebuildingList = true;
        try
        {
            skillList.ItemsSource = display;
            skillList.SelectedIndex = display.Length == 0
                ? -1
                : Math.Max(0, Array.FindIndex(display, n => n.Equals(prefer, StringComparison.OrdinalIgnoreCase)));
        }
        finally { rebuildingList = false; }

        ShowSkill();
    }

    private void ShowSkill()
    {
        previewLoad?.Cancel();
        saveCurrentAction = null;
        toggleFindAction = null;

        if (skillList.SelectedItem is not string name)
        {
            detailHost.Child = BuildEmptyState();
            return;
        }

        source.Skills.TryGetValue(name, out var upstream);
        List<Version> versions = [];
        if (upstream is not null) versions.Add(new("技能源", upstream, SourceLocation(upstream), IsSource: true));
        foreach (var (agent, snapshot) in targets)
            if (snapshot.Skills.TryGetValue(name, out var installed))
                versions.Add(new(agent.Name, installed, agent));
        if (versions.Count == 0)
        {
            detailHost.Child = BuildEmptyState();
            return;
        }

        var scopeKey = (scopeBox.SelectedItem as ScopeOption)?.Key ?? "";
        var initialIdx = scopeKey.StartsWith("agent:", StringComparison.Ordinal)
            ? versions.FindIndex(v => v.Label == scopeKey[6..])
            : -1;
        if (initialIdx < 0) initialIdx = versions.FindIndex(v => v.IsSource);
        var versionSelector = new ComboBox
        {
            ItemsSource = versions,
            SelectedIndex = Math.Max(0, initialIdx),
            MinWidth = 144,
            Height = 26,
            MinHeight = 26,
            FontSize = 12
        };

        // Main detail grid: Row 0 = Header (with flush IDE bottom tabs), Row 1 = Full-height Tab Content
        var detailGrid = new Grid { RowDefinitions = new("Auto,*") };

        // Header actions: ALL uniform 28px sharp square buttons (KsfSourceControl style)
        var deployBtn = HeronUi.Button("从源下发…", Glyph.ArrowUpload, ButtonRole.Success, ButtonSize.Medium);
        deployBtn.Click += async (_, _) =>
        {
            if (versionSelector.SelectedItem is Version v) await Run(() => Deploy(v));
        };

        var adoptBtn = HeronUi.Button("收录到源", Glyph.ArrowImport, ButtonRole.Secondary, ButtonSize.Medium, "将当前副本收录为权威技能源");
        adoptBtn.IsVisible = upstream is null && source.Ambiguous?.Contains(name) != true;
        adoptBtn.Click += async (_, _) =>
        {
            if (versionSelector.SelectedItem is Version v)
                await Run(() => Transfer(v.Skill, [(SourceLocation(null, name), null)]));
        };

        var openFolderBtn = HeronUi.Button(null, Glyph.FolderOpen, ButtonRole.Flat, ButtonSize.Icon, "在资源管理器中打开目录");
        openFolderBtn.Click += async (_, _) =>
        {
            if (versionSelector.SelectedItem is Version v) await Run(() => OpenPath(v.Skill.Folder));
        };

        var copyPathBtn = HeronUi.Button(null, Glyph.Copy, ButtonRole.Flat, ButtonSize.Icon, "复制技能目录路径");
        copyPathBtn.Click += async (_, _) =>
        {
            if (versionSelector.SelectedItem is Version v) await CopyTextAsync(v.Skill.Folder, "技能路径");
        };

        var removeBtn = HeronUi.Button(null, Glyph.Delete, ButtonRole.DangerIcon, ButtonSize.Icon, "移除或卸载当前选中版本");
        removeBtn.Click += async (_, _) =>
        {
            if (versionSelector.SelectedItem is Version v) await Run(() => Remove(v));
        };

        var headerTitleRow = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 12 };
        var titleLeft = HeronUi.Row(8,
            HeronUi.Text(name, "textPageTitle", ellipsis: true),
            HeronUi.StatusBadge(source.Ambiguous?.Contains(name) == true ? "冲突 · 同名目录" : upstream is null ? "未纳管" : "已纳管"));
        headerTitleRow.Children.Add(titleLeft);
        HeronUi.SetCol(headerTitleRow, HeronUi.Row(2,
            adoptBtn,
            openFolderBtn,
            copyPathBtn,
            removeBtn,
            HeronUi.VDivider(16),
            deployBtn), 1);

        var pathLabel = HeronUi.SelectableText("", "textMeta", ellipsis: true);

        var installedCount = versions.Count(v => !v.IsSource);
        var tabViewport = new ContentControl
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };

        var docView = new Grid { RowDefinitions = new("Auto,Auto,*") };
        var installsView = new Grid { RowDefinitions = new("Auto,*") };
        var filesView = new Grid { ColumnDefinitions = new("250,5,*") };

        var (tabSwitch, _, selectTab) = HeronUi.SharpTabs(
            "ideTab",
            key =>
            {
                activeTabKey = key;
                tabViewport.Content = key switch
                {
                    "installs" => installsView,
                    "files" => filesView,
                    _ => docView
                };
            },
            ("doc", Glyph.DocumentEdit, "文档", null),
            ("installs", Glyph.Apps, "安装位置", installedCount.ToString()),
            ("files", Glyph.FolderOpen, "目录文件", null));

        // Flush IDE tab strip on the left, compact version + path meta on the right
        var controlRow = new Grid { ColumnDefinitions = new("Auto,*,Auto,Auto"), ColumnSpacing = 10, Margin = new Thickness(0, 6, 0, 0) };
        controlRow.Children.Add(tabSwitch);
        HeronUi.SetCol(controlRow, pathLabel, 1);
        HeronUi.SetCol(controlRow, HeronUi.Text("版本", "textMeta", wrap: false), 2);
        HeronUi.SetCol(controlRow, versionSelector, 3);

        var headerStack = new StackPanel { Spacing = 2, Children = { headerTitleRow, controlRow } };
        var headerBorder = new Border { Child = headerStack };
        headerBorder.Classes.Add("detailHeader");

        detailGrid.Children.Add(headerBorder);
        HeronUi.SetRow(detailGrid, tabViewport, 1);
        detailHost.Child = detailGrid;

        // State for the Document tab
        RenderAsEdit? renderEditor = null;
        SkillTextEditor? rawEditor = null;
        string loadedOriginal = "";
        bool suppressRaw = false;
        IReadOnlyList<(int Offset, int Length)> findMatches = [];
        int findIndex = -1;

        var savedLabel = HeronUi.Row(4,
            HeronUi.Icon(Glyph.Checkmark, 13, "FgMetaBrush"),
            HeronUi.Text("已保存", "textMeta", wrap: false));
        var saveBtn = HeronUi.Button("保存草稿", Glyph.Save, ButtonRole.Primary, ButtonSize.Small, "保存 SKILL.md (Ctrl+S)");
        saveBtn.IsVisible = false;
        var discardBtn = HeronUi.Button("丢弃", Glyph.ArrowUndo, ButtonRole.Flat, ButtonSize.Small, "丢弃未保存的修改");
        discardBtn.IsVisible = false;
        var draftPill = HeronUi.CountPill("未保存", "warning");
        draftPill.IsVisible = false;

        var undoBtn = HeronUi.Button(null, Glyph.ArrowUndo, ButtonRole.Flat, ButtonSize.CompactIcon, "撤销 (Ctrl+Z)", iconSize: 14);
        var redoBtn = HeronUi.Button(null, Glyph.ArrowRedo, ButtonRole.Flat, ButtonSize.CompactIcon, "重做 (Ctrl+Y)", iconSize: 14);
        var findToggleBtn = HeronUi.Button(null, Glyph.Search, ButtonRole.Flat, ButtonSize.CompactIcon, "文档内查找 (Ctrl+F)", iconSize: 14);

        // Inline Find Bar
        var findInput = HeronUi.SearchInput("在文档中查找…", out _);
        findInput.Width = 220;
        var findCountLabel = HeronUi.Text("", "textMeta", wrap: false);
        var findPrevBtn = HeronUi.Button(null, Glyph.ChevronRight, ButtonRole.Flat, ButtonSize.CompactIcon, "上一个", iconSize: 13);
        var findNextBtn = HeronUi.Button(null, Glyph.ChevronDown, ButtonRole.Flat, ButtonSize.CompactIcon, "下一个", iconSize: 13);
        var findCloseBtn = HeronUi.Button(null, Glyph.Dismiss, ButtonRole.Flat, ButtonSize.CompactIcon, "关闭查找 (Esc)", iconSize: 13);
        var findBar = new Border
        {
            IsVisible = false,
            Child = HeronUi.Row(4, findInput, findCountLabel, findPrevBtn, findNextBtn, findCloseBtn)
        };
        findBar.Classes.Add("frontMatterBanner");

        var editorSurfaceHost = new ContentControl
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };

        var modeSwitch = HeronUi.SharpTabs(
            "modeTab",
            mode =>
            {
                var nextRaw = mode == "raw";
                if (rawEditMode == nextRaw) return;
                rawEditMode = nextRaw;
                if (versionSelector.SelectedItem is Version v) SwitchEditorSurface(v.Skill);
            },
            ("render", Glyph.Eye, "渲染编辑", null),
            ("raw", Glyph.CodeText, "源码", null));

        var editorBarGrid = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 8 };
        editorBarGrid.Children.Add(HeronUi.Row(2,
            modeSwitch.Container,
            HeronUi.VDivider(14),
            undoBtn,
            redoBtn,
            findToggleBtn));
        HeronUi.SetCol(editorBarGrid, HeronUi.Row(4, savedLabel, draftPill, discardBtn, saveBtn), 2);

        var editorToolbar = new Border { Child = editorBarGrid };
        editorToolbar.Classes.Add("editorToolbar");

        docView.Children.Add(editorToolbar);
        HeronUi.SetRow(docView, findBar, 1);
        HeronUi.SetRow(docView, editorSurfaceHost, 2);

        void UpdateFind(bool jump)
        {
            var q = findInput.Text ?? "";
            if (renderEditor is not null && !rawEditMode)
            {
                findMatches = renderEditor.FindAll(q);
                if (findMatches.Count == 0)
                {
                    findIndex = -1;
                    findCountLabel.Text = string.IsNullOrEmpty(q) ? "" : "无匹配";
                    return;
                }
                if (jump)
                {
                    findIndex = (findIndex + 1) % findMatches.Count;
                    renderEditor.HighlightMatch(findMatches[findIndex].Offset, findMatches[findIndex].Length);
                }
                else
                {
                    findIndex = 0;
                    renderEditor.HighlightMatch(findMatches[0].Offset, findMatches[0].Length);
                }
                findCountLabel.Text = $"{findIndex + 1} / {findMatches.Count}";
            }
            else if (rawEditor is not null && rawEditMode)
            {
                if (string.IsNullOrEmpty(q)) { findCountLabel.Text = ""; return; }
                var idx = rawEditor.Text.IndexOf(q, Math.Max(0, rawEditor.SelectionStart + (jump ? rawEditor.SelectionLength : 0)), StringComparison.OrdinalIgnoreCase);
                if (idx < 0) idx = rawEditor.Text.IndexOf(q, 0, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    rawEditor.Select(idx, q.Length);
                    var loc = rawEditor.Document.GetLocation(idx);
                    rawEditor.ScrollTo(loc.Line, loc.Column);
                    findCountLabel.Text = "已定位";
                }
                else findCountLabel.Text = "无匹配";
            }
        }

        findInput.TextChanged += (_, _) => UpdateFind(jump: false);
        findInput.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; UpdateFind(jump: true); }
            else if (e.Key == Key.Escape) { e.Handled = true; findBar.IsVisible = false; renderEditor?.FocusEditor(); }
        };
        findNextBtn.Click += (_, _) => UpdateFind(jump: true);
        findPrevBtn.Click += (_, _) =>
        {
            if (findMatches.Count > 0 && renderEditor is not null && !rawEditMode)
            {
                findIndex = (findIndex - 1 + findMatches.Count) % findMatches.Count;
                renderEditor.HighlightMatch(findMatches[findIndex].Offset, findMatches[findIndex].Length);
                findCountLabel.Text = $"{findIndex + 1} / {findMatches.Count}";
            }
        };
        findCloseBtn.Click += (_, _) => { findBar.IsVisible = false; renderEditor?.FocusEditor(); };
        toggleFindAction = () =>
        {
            findBar.IsVisible = !findBar.IsVisible;
            if (findBar.IsVisible) { findInput.Focus(); findInput.SelectAll(); }
        };
        findToggleBtn.Click += (_, _) => toggleFindAction();

        undoBtn.Click += (_, _) =>
        {
            if (rawEditMode) rawEditor?.Undo();
            else renderEditor?.Undo();
            RefreshUndoState();
        };
        redoBtn.Click += (_, _) =>
        {
            if (rawEditMode) rawEditor?.Redo();
            else renderEditor?.Redo();
            RefreshUndoState();
        };

        void RefreshUndoState()
        {
            undoBtn.IsEnabled = rawEditMode ? (rawEditor?.CanUndo ?? false) : (renderEditor?.CanUndo ?? false);
            redoBtn.IsEnabled = rawEditMode ? (rawEditor?.CanRedo ?? false) : (renderEditor?.CanRedo ?? false);
        }

        void RefreshDraftUi(Skill skill)
        {
            var isDirty = drafts.ContainsKey(skill.Folder);
            savedLabel.IsVisible = !isDirty;
            draftPill.IsVisible = isDirty;
            discardBtn.IsVisible = isDirty;
            saveBtn.IsVisible = isDirty;
            saveBtn.IsEnabled = isDirty;
        }

        void SwitchEditorSurface(Skill skill)
        {
            var currentText = drafts.TryGetValue(skill.Folder, out var d) ? d.Text : loadedOriginal;
            var snapshot = drafts.GetValueOrDefault(skill.Folder).Original ?? skill;

            if (rawEditMode)
            {
                var raw = new SkillTextEditor(currentText, readOnly: false, markdown: true)
                {
                    Padding = new Thickness(12, 10)
                };
                raw.TextChanged += (_, _) =>
                {
                    if (suppressRaw) return;
                    var text = raw.Text;
                    if (text == loadedOriginal) drafts.Remove(skill.Folder);
                    else drafts[skill.Folder] = (snapshot, text);
                    RefreshDraftUi(skill);
                    RefreshUndoState();
                };
                raw.AddHandler(KeyDownEvent, (_, args) =>
                {
                    if ((args.KeyModifiers & KeyModifiers.Control) == 0) return;
                    if (args.Key == Key.S) { args.Handled = true; _ = Run(SaveDocument); }
                    else if (args.Key == Key.F) { args.Handled = true; toggleFindAction?.Invoke(); }
                }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
                rawEditor = raw;
                renderEditor = null;
                editorSurfaceHost.Content = raw;
            }
            else
            {
                var surface = new RenderAsEdit(currentText, skill.Folder);
                surface.DraftChanged += text =>
                {
                    if (text == loadedOriginal) drafts.Remove(skill.Folder);
                    else drafts[skill.Folder] = (snapshot, text);
                    RefreshDraftUi(skill);
                    RefreshUndoState();
                };
                surface.SaveRequested += () => _ = Run(SaveDocument);
                surface.FindRequested += () => toggleFindAction?.Invoke();
                surface.StateChanged += RefreshUndoState;
                renderEditor = surface;
                rawEditor = null;
                editorSurfaceHost.Content = surface;
            }
            RefreshDraftUi(skill);
            RefreshUndoState();
        }

        async Task LoadDocument(Skill skill)
        {
            previewLoad?.Cancel();
            using var request = new CancellationTokenSource();
            previewLoad = request;
            renderEditor = null;
            rawEditor = null;
            saveBtn.IsEnabled = false;
            editorSurfaceHost.Content = new Border
            {
                Child = HeronUi.Row(8, HeronUi.Icon(Glyph.DocumentText, 16, "FgMetaBrush"), HeronUi.Text("正在读取 SKILL.md…", "textSecondary")),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            try
            {
                loadedOriginal = await SkillDocument.ReadAsync(skill, request.Token);
                if (request.IsCancellationRequested) return;
                SwitchEditorSurface(skill);
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (!request.IsCancellationRequested)
                    editorSurfaceHost.Content = HeronUi.Text($"无法读取 SKILL.md：{error.Message}", "textSecondary");
            }
            finally { if (ReferenceEquals(previewLoad, request)) previewLoad = null; }
        }

        async Task SaveDocument()
        {
            if (versionSelector.SelectedItem is not Version version) return;
            string content;
            if (rawEditMode && rawEditor is not null) content = rawEditor.Text;
            else if (renderEditor is { IsReady: true }) content = await renderEditor.ReadAsync();
            else return;

            var snapshot = drafts.GetValueOrDefault(version.Skill.Folder).Original ?? version.Skill;
            if (content == await SkillDocument.ReadAsync(version.Skill))
            {
                drafts.Remove(version.Skill.Folder);
                RefreshDraftUi(version.Skill);
                Notify("无未保存改动", "文档与磁盘一致。", ToastKind.Information);
                return;
            }
            drafts[version.Skill.Folder] = (snapshot, content);
            var receipt = await Task.Run(() => SkillStore.SaveText(version.Location.Root, version.Skill.Name, content, snapshot, BackupRoot));
            drafts.Remove(version.Skill.Folder);
            Notify("已保存 SKILL.md", $"{version.Skill.Name} · {version.Label}（已自动备份旧版）", ToastKind.Success);
            await Refresh();
        }

        saveCurrentAction = SaveDocument;
        saveBtn.Click += async (_, _) => await Run(SaveDocument);
        discardBtn.Click += async (_, _) =>
        {
            if (versionSelector.SelectedItem is not Version version || !drafts.ContainsKey(version.Skill.Folder)) return;
            if (!await ShowDialogAsync("丢弃草稿", HeronUi.Text("仅丢弃此版本的未保存修改，磁盘上的 SKILL.md 保持不变。"), "确认丢弃", ButtonRole.DangerSolid, Glyph.ArrowUndo, Glyph.Warning, width: 440))
                return;
            drafts.Remove(version.Skill.Folder);
            await LoadDocument(version.Skill);
        };

        void BuildInstallationsTab()
        {
            installsView.Children.Clear();
            var updatableAgents = new List<(Agent Agent, Skill? Installed)>();
            int synced = 0, attention = 0, conflict = 0;

            foreach (var (agent, snap) in targets)
            {
                var inst = snap.Skills.GetValueOrDefault(name);
                if (inst is null) continue;
                var st = VersionState(upstream, inst, agent.Root, name);
                if (st == "与源一致") synced++;
                else if (st == "可更新") updatableAgents.Add((agent, inst));
                else if (st.StartsWith("冲突")) conflict++;
                else if (upstream is not null) attention++;
            }

            var topBar = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
            var summaryStr = upstream is null
                ? $"未纳管技能 · 已发现于 {installedCount} 个 Agent 目录"
                : $"已安装 {installedCount}/{targets.Length}  ·  一致 {synced}" +
                  (updatableAgents.Count > 0 ? $"  ·  可更新 {updatableAgents.Count}" : "") +
                  (attention > 0 ? $"  ·  需核对 {attention}" : "") +
                  (conflict > 0 ? $"  ·  冲突 {conflict}" : "");
            topBar.Children.Add(HeronUi.Text(summaryStr, "textSecondary", ellipsis: true));

            if (upstream is not null && updatableAgents.Count > 0)
            {
                var syncSkillBtn = HeronUi.Button($"一键更新 {updatableAgents.Count} 个位置", Glyph.ArrowSync, ButtonRole.Primary, ButtonSize.Small);
                syncSkillBtn.Click += async (_, _) => await Run(() => Transfer(upstream, updatableAgents.ToArray(), confirmed: true, fromSource: true));
                HeronUi.SetCol(topBar, syncSkillBtn, 1);
            }

            var topBorder = new Border { Child = topBar };
            topBorder.Classes.Add("editorToolbar");
            installsView.Children.Add(topBorder);

            var rowsStack = new StackPanel { Spacing = 0, Margin = new Thickness(20, 12, 20, 20) };
            var tableHeader = new Grid { ColumnDefinitions = new("24,160,*,180,Auto"), ColumnSpacing = 10, Margin = new Thickness(12, 0, 12, 6) };
            HeronUi.SetCol(tableHeader, HeronUi.Text("Agent 工具", "textFieldLabel", wrap: false), 1);
            HeronUi.SetCol(tableHeader, HeronUi.Text("安装路径", "textFieldLabel", wrap: false), 2);
            HeronUi.SetCol(tableHeader, HeronUi.Text(upstream is null ? "状态 · 无源版本" : "状态 · 对照技能源", "textFieldLabel", wrap: false), 3);
            HeronUi.SetCol(tableHeader, HeronUi.Text("操作", "textFieldLabel", wrap: false), 4);
            rowsStack.Children.Add(tableHeader);
            rowsStack.Children.Add(HeronUi.HLine());

            foreach (var (agent, snap) in targets)
            {
                var installed = snap.Skills.GetValueOrDefault(name);
                var st = VersionState(upstream, installed, agent.Root, name);
                var destPath = installed?.Folder ?? Path.Combine(agent.Root, name);

                var row = new Grid { ColumnDefinitions = new("24,160,*,180,Auto"), ColumnSpacing = 10, MinHeight = 36 };
                HeronUi.SetCol(row, HeronUi.AgentIconControl(agent.Name, 16, installed is not null), 0);

                var agentLabel = HeronUi.Text(agent.Name, "textBody", ellipsis: true);
                agentLabel.FontSize = 13;
                agentLabel.FontWeight = installed is not null ? FontWeight.Medium : FontWeight.Normal;
                HeronUi.SetCol(row, agentLabel, 1);

                var destLabel = HeronUi.Text(destPath, "textMeta", ellipsis: true);
                ToolTip.SetTip(destLabel, destPath);
                HeronUi.SetCol(row, destLabel, 2);

                HeronUi.SetCol(row, HeronUi.StatusBadge(st), 3);

                var actions = HeronUi.Row(4);
                var capturedAgent = agent;

                if (installed is null && upstream is not null)
                {
                    var quickInstall = HeronUi.Button("安装", Glyph.ArrowDownload, ButtonRole.Secondary, ButtonSize.Small, $"从技能源安装到 {agent.Name}");
                    quickInstall.Click += async (_, _) => await Run(() => Transfer(upstream, [(capturedAgent, null)], confirmed: true, fromSource: true));
                    actions.Children.Add(quickInstall);
                }
                else if (installed is { } capturedInstalled)
                {
                    if (upstream is not null && st == "可更新")
                    {
                        var quickUpdate = HeronUi.Button("更新", Glyph.ArrowSync, ButtonRole.Primary, ButtonSize.Small, $"从技能源更新 {agent.Name}");
                        quickUpdate.Click += async (_, _) => await Run(() => Transfer(upstream, [(capturedAgent, capturedInstalled)], confirmed: true, fromSource: true));
                        actions.Children.Add(quickUpdate);
                    }
                    else if (upstream is not null && st != "与源一致")
                    {
                        var diffBtn = HeronUi.Button("对比", Glyph.BranchCompare, ButtonRole.Secondary, ButtonSize.Small, "查看与技能源的文件差异");
                        diffBtn.Click += async (_, _) => await Run(async () =>
                        {
                            if (await ShowDiffReviewAsync(upstream, capturedInstalled, capturedAgent.Name, allowApprove: true))
                                await Transfer(upstream, [(capturedAgent, capturedInstalled)], confirmed: true, fromSource: true);
                        });
                        actions.Children.Add(diffBtn);
                    }

                    var viewBtn = HeronUi.Button(null, Glyph.Eye, ButtonRole.Flat, ButtonSize.CompactIcon, $"切换到 {agent.Name} 副本查看文档");
                    viewBtn.Click += (_, _) =>
                    {
                        var match = versions.FirstOrDefault(v => v.Location == capturedAgent);
                        if (match is not null) versionSelector.SelectedItem = match;
                        selectTab("doc");
                    };
                    var openBtn = HeronUi.Button(null, Glyph.FolderOpen, ButtonRole.Flat, ButtonSize.CompactIcon, "打开此工具中的技能目录");
                    openBtn.Click += async (_, _) => await Run(() => OpenPath(capturedInstalled.Folder));

                    var uninstallBtn = HeronUi.Button(null, Glyph.Delete, ButtonRole.DangerIcon, ButtonSize.CompactIcon, $"从 {agent.Name} 卸载");
                    uninstallBtn.Click += async (_, _) => await Run(() => Remove(new Version(capturedAgent.Name, capturedInstalled, capturedAgent)));

                    actions.Children.Add(viewBtn);
                    actions.Children.Add(openBtn);
                    actions.Children.Add(uninstallBtn);
                }

                HeronUi.SetCol(row, actions, 4);
                var rowBorder = new Border { Child = row };
                rowBorder.Classes.Add("agentRow");
                rowsStack.Children.Add(rowBorder);
            }

            HeronUi.SetRow(installsView, new ScrollViewer { Content = rowsStack, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }, 1);
        }

        void BuildFilesTab(Skill skill)
        {
            filesView.Children.Clear();
            var entries = SkillStore.ListFiles(skill.Folder).Where(e => !e.IsDirectory).ToArray();

            var fileList = new ListBox { ItemsSource = entries };
            fileList.Classes.Add("compactList");
            fileList.ItemTemplate = new FuncDataTemplate<SkillFileEntry>((entry, _) =>
            {
                if (entry is null) return new Panel();
                var grid = new Grid { ColumnDefinitions = new("18,*,Auto"), ColumnSpacing = 6 };
                HeronUi.SetCol(grid, HeronUi.Icon(HeronUi.FileIcon(entry), 14, "FgSecondaryBrush"), 0);
                var rel = HeronUi.Text(entry.RelativePath, "textValue", ellipsis: true);
                ToolTip.SetTip(rel, entry.RelativePath);
                HeronUi.SetCol(grid, rel, 1);
                HeronUi.SetCol(grid, HeronUi.Text(TextDiff.FormatSize(entry.SizeBytes), "textMeta", wrap: false), 2);
                return grid;
            });

            var leftHeader = new Border
            {
                Child = HeronUi.Row(6,
                    HeronUi.Icon(Glyph.Folder, 14, "FgSecondaryBrush"),
                    HeronUi.Text($"共 {entries.Length} 个文件", "textMeta", wrap: false))
            };
            leftHeader.Classes.Add("editorToolbar");

            var leftCol = new Grid { RowDefinitions = new("Auto,*") };
            leftCol.Children.Add(leftHeader);
            HeronUi.SetRow(leftCol, fileList, 1);

            var leftBorder = new Border { Child = leftCol };
            leftBorder.Classes.Add("workbenchSidePane");

            var previewPane = new Grid { RowDefinitions = new("Auto,*") };
            var previewHeader = new Border { Classes = { "editorToolbar" } };
            var previewBody = new ContentControl
            {
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch
            };
            previewPane.Children.Add(previewHeader);
            HeronUi.SetRow(previewPane, previewBody, 1);

            void ShowFilePreview()
            {
                if (fileList.SelectedItem is not SkillFileEntry entry)
                {
                    previewHeader.Child = HeronUi.Text("选择左侧文件预览内容", "textMeta");
                    previewBody.Content = null;
                    return;
                }

                var fullPath = Path.Combine(skill.Folder, entry.RelativePath);
                var headerRow = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
                headerRow.Children.Add(HeronUi.Row(6,
                    HeronUi.Icon(HeronUi.FileIcon(entry), 14, "FgSecondaryBrush"),
                    HeronUi.SelectableText(entry.RelativePath, "textValue"),
                    HeronUi.CountPill(TextDiff.FormatSize(entry.SizeBytes))));

                var copyRelBtn = HeronUi.Button("复制相对路径", Glyph.Copy, ButtonRole.Quiet, ButtonSize.Small);
                copyRelBtn.Click += async (_, _) => await CopyTextAsync(entry.RelativePath, "相对路径");
                var openFileDirBtn = HeronUi.Button("打开所在目录", Glyph.FolderOpen, ButtonRole.Quiet, ButtonSize.Small);
                openFileDirBtn.Click += async (_, _) => await Run(() => OpenPath(Path.GetDirectoryName(fullPath) ?? skill.Folder));
                HeronUi.SetCol(headerRow, HeronUi.Row(4, copyRelBtn, openFileDirBtn), 1);
                previewHeader.Child = headerRow;

                var ext = Path.GetExtension(entry.RelativePath).ToLowerInvariant();
                if (ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp")
                {
                    var bmp = SkillImage.Load(skill.Folder, entry.RelativePath.Replace('\\', '/'));
                    previewBody.Content = bmp is not null
                        ? new ScrollViewer { Content = new Image { Source = bmp, MaxWidth = 640, MaxHeight = 460, Margin = new Thickness(20), Stretch = Stretch.Uniform } }
                        : HeronUi.Text("无法预览该图片文件。", "textSecondary");
                }
                else
                {
                    var text = TextDiff.TryReadTextFile(skill.Folder, entry.RelativePath) ?? "";
                    var viewer = new SkillTextEditor(text, readOnly: true, markdown: false) { Padding = new Thickness(12, 10) };
                    viewer.ApplySyntax(Path.GetFileName(entry.RelativePath));
                    previewBody.Content = viewer;
                }
            }

            fileList.SelectionChanged += (_, _) => ShowFilePreview();
            if (entries.Length > 0) fileList.SelectedIndex = 0;
            else ShowFilePreview();

            var fileSplitter = new GridSplitter();
            fileSplitter.Classes.Add("columnSplitter");

            filesView.Children.Add(leftBorder);
            HeronUi.SetCol(filesView, fileSplitter, 1);
            HeronUi.SetCol(filesView, previewPane, 2);
        }

        void RenderVersion()
        {
            if (versionSelector.SelectedItem is not Version version) return;
            pathLabel.Text = version.Skill.Folder;
            ToolTip.SetTip(pathLabel, version.Skill.Folder);
            deployBtn.Text = version.IsSource ? "从源下发…" : "复制到工具…";
            deployBtn.Icon = HeronUi.Icon(version.IsSource ? Glyph.ArrowUpload : Glyph.Copy, 15);
            ToolTip.SetTip(removeBtn, version.IsSource ? "从技能源移除此技能" : $"从 {version.Label} 卸载此副本");
            _ = LoadDocument(version.Skill);
            BuildInstallationsTab();
            BuildFilesTab(version.Skill);
        }

        versionSelector.SelectionChanged += (_, _) => RenderVersion();
        modeSwitch.Select(rawEditMode ? "raw" : "render");
        selectTab(activeTabKey);
        RenderVersion();
    }

    private Control BuildEmptyState()
    {
        var newBtn = HeronUi.Button("新建技能", Glyph.Add, ButtonRole.Primary, ButtonSize.Medium);
        newBtn.Click += async (_, _) => await Run(CreateSkill);
        var importBtn = HeronUi.Button("导入文件夹", Glyph.FolderAdd, ButtonRole.Secondary, ButtonSize.Medium);
        importBtn.Click += async (_, _) => await Run(ImportFolder);
        var settingsBtn = HeronUi.Button("工作区设置", Glyph.Settings, ButtonRole.Quiet, ButtonSize.Medium);
        settingsBtn.Click += async (_, _) => await Run(WorkspaceSettings);

        var iconWrap = new Border
        {
            Width = 44,
            Height = 44,
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = HeronUi.Icon(Glyph.PuzzlePiece, 22, "AccentBrush")
        };
        iconWrap.Bind(Border.BackgroundProperty, new DynamicResourceExtension("AccentSubtleBrush"));

        var title = HeronUi.Text(string.IsNullOrWhiteSpace(filterBox.Text) ? "还没有选中的技能" : "没有匹配的技能", "textSectionTitle");
        title.HorizontalAlignment = HorizontalAlignment.Center;
        var subtitle = HeronUi.Text("可在唯一技能源中新建、导入含 SKILL.md 的文件夹，或在设置中指定已有技能仓。", "textSecondary");
        subtitle.TextAlignment = TextAlignment.Center;
        subtitle.MaxWidth = 380;

        var actions = HeronUi.Row(8, newBtn, importBtn, settingsBtn);
        actions.HorizontalAlignment = HorizontalAlignment.Center;

        return new StackPanel
        {
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { iconWrap, title, subtitle, actions }
        };
    }

    private async Task SyncAllSafeUpdates()
    {
        var plan = new List<(Skill Upstream, Agent Agent, Skill Existing)>();
        foreach (var (name, upstream) in source.Skills)
        {
            if (drafts.ContainsKey(upstream.Folder)) continue;
            foreach (var (agent, snap) in targets)
            {
                if (!snap.Skills.TryGetValue(name, out var installed)) continue;
                if (VersionState(upstream, installed, agent.Root, name) == "可更新")
                    plan.Add((upstream, agent, installed));
            }
        }
        if (plan.Count == 0)
        {
            Notify("无需同步", "当前没有可安全自动更新的副本（存在本地修改或冲突的项目需单独核对差异）。", ToastKind.Information);
            return;
        }

        var lines = string.Join('\n', plan.Select(p => $"• {p.Upstream.Name}  →  {p.Agent.Name}"));
        var body = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                HeronUi.Text($"将把以下 {plan.Count} 处「可更新」副本从技能源同步至最新（不触碰存在本地修改或冲突的副本，旧版自动备份）：", "textBody"),
                new Border
                {
                    Padding = new Thickness(10, 7),
                    BorderThickness = new Thickness(1),
                    Child = HeronUi.SelectableText(lines, "textValue", wrap: true, ellipsis: false)
                }
            }
        };
        if (!await ShowDialogAsync("一键同步可更新技能", body, $"同步 {plan.Count} 处更新", ButtonRole.Success, Glyph.ArrowSync, Glyph.ArrowSync, width: 540))
            return;

        int ok = 0, fail = 0;
        var backups = BackupRoot;
        var results = await Task.Run(() => plan.Select(item =>
        {
            try
            {
                var receipt = SkillStore.Install(item.Upstream, item.Agent.Root, backups, item.Existing);
                return (item, Receipt: (Receipt?)receipt, Error: (string?)null);
            }
            catch (Exception e) { return (item, Receipt: (Receipt?)null, Error: (string?)e.Message); }
        }).ToArray());

        foreach (var r in results)
        {
            if (r.Receipt is not null)
            {
                settings.RecordTransfer(r.item.Agent.Root, r.item.Upstream.Name, r.Receipt.Hash, fromSource: true);
                ok++;
            }
            else fail++;
        }
        try { settings.Save(); } catch { }
        Notify(
            fail == 0 ? "批量同步完成" : "批量同步部分失败",
            $"成功更新 {ok} 处" + (fail > 0 ? $"，失败 {fail} 处" : "，旧版均已备份。"),
            fail == 0 ? ToastKind.Success : ToastKind.Warning);
        await Refresh();
    }

    private Agent SourceLocation(Skill? existing, string? name = null)
    {
        if (name is not null && source.Ambiguous?.Contains(name) == true)
            throw new IOException("技能源有同名目录，请先解决扫描冲突。");
        return new("技能源", existing is null ? settings.SourceRoot : Path.GetDirectoryName(existing.Folder)!);
    }

    private async Task ImportFolder()
    {
        var folder = await Pick("选择含 SKILL.md 的技能文件夹，导入技能源");
        if (folder is null) return;
        var skill = await Task.Run(() => SkillStore.Read(folder));
        var existing = source.Skills.GetValueOrDefault(skill.Name);
        await Transfer(skill, [(SourceLocation(existing, skill.Name), existing)]);
        SelectSkill(skill.Name);
    }

    private static Task OpenPath(string folder)
    {
        SkillStore.CheckPath(folder);
        if (!Directory.Exists(folder)) throw new IOException("目录已不存在，请刷新。");
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true });
        return Task.CompletedTask;
    }

    private async Task CopyTextAsync(string value, string label)
    {
        var clipboard = GetClipboard();
        if (clipboard is null) return;
        await clipboard.SetTextAsync(value);
        Notify($"已复制{label}", value, ToastKind.Information);
    }

    private async Task Remove(Version version)
    {
        var location = version.Location;
        if (drafts.ContainsKey(version.Skill.Folder))
            throw new IOException("请先保存或丢弃此版本的草稿，再移除。");

        var msg = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                HeronUi.Text($"仅移除 {location.Name} 中的副本，其他位置保持不变：", "textBody"),
                HeronUi.SelectableText(version.Skill.Folder, "textCode", wrap: true, ellipsis: false),
                HeronUi.Text("移除前会自动完整备份目录，可随时通过顶部「备份」恢复。", "textSecondary")
            }
        };
        if (!await ShowDialogAsync(
            version.IsSource ? "从技能源移除" : $"从 {location.Name} 卸载",
            msg,
            "确认移除",
            ButtonRole.DangerSolid,
            Glyph.Delete,
            Glyph.Warning,
            width: 520))
            return;

        await Task.Run(() => SkillStore.Remove(version.Skill, location.Root, BackupRoot));
        Notify("已移除技能副本", $"{version.Skill.Name} 已从 {location.Name} 移除并自动备份。", ToastKind.Success);
        await Refresh();
    }

    private void SelectSkill(string name)
    {
        scopeBox.SelectedIndex = 0;
        filterBox.Text = "";
        RebuildList(name);
    }

    private string VersionState(Skill? reference, Skill? installed, string? root, string name) =>
        SkillStore.Status(reference, installed, root is null ? null : settings.GetSourceBaseline(root, name));

    private async Task Transfer(Skill from, (Agent Agent, Skill? Existing)[] destinations, bool confirmed = false, bool fromSource = false)
    {
        if (destinations.Length == 0)
        {
            Notify("未勾选目标", "请至少选择一个目标位置。", ToastKind.Warning);
            return;
        }
        var backups = BackupRoot;
        var changes = destinations.Where(entry => entry.Existing?.Hash != from.Hash).ToArray();
        var hasOverwrite = changes.Any(entry => entry.Existing is not null);
        var actionLabel = hasOverwrite ? "确认覆盖（保留备份）" : "确认复制";

        if (!confirmed && changes.Length > 0)
        {
            var description = string.Join('\n', destinations.Select(e =>
                $"• {e.Agent.Name} · {(e.Existing is null ? "新安装" : e.Existing.Hash == from.Hash ? "已一致" : "覆盖现有目录")}\n  {Path.Combine(e.Agent.Root, from.Name)}"));
            var body = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    HeronUi.Text($"技能：{from.Name}（来源：{from.Folder}）", "textBody"),
                    HeronUi.SelectableText(description, "textMeta", wrap: true, ellipsis: false),
                    HeronUi.Text($"旧版本自动备份到：{backups}", "textSecondary")
                }
            };
            if (!await ShowDialogAsync(actionLabel, body, actionLabel, ButtonRole.Success, Glyph.ArrowUpload, Glyph.Send, width: 560))
                return;
        }

        var outcomes = await Task.Run(() => destinations.Select(entry =>
        {
            try { return (entry.Agent, Result: (Receipt?)SkillStore.Install(from, entry.Agent.Root, backups, entry.Existing), Error: (string?)null); }
            catch (Exception e) { return (entry.Agent, Result: (Receipt?)null, Error: (string?)e.Message); }
        }).ToArray());

        foreach (var outcome in outcomes)
            if (outcome.Result is not null)
                settings.RecordTransfer(outcome.Agent.Root, from.Name, outcome.Result.Hash, fromSource);

        var summaryMsg = string.Join("；", outcomes.Select(o =>
            $"{o.Agent.Name}：{o.Error ?? (o.Result?.Backup is null ? (fromSource ? "已与源同步" : "已复制 / 已一致") : "已覆盖并备份")}"));
        var hasError = outcomes.Any(o => o.Error is not null);

        try { settings.Save(); }
        catch (Exception error) { summaryMsg += $"；同步记录保存失败：{error.Message}"; hasError = true; }

        Notify(hasError ? "部分操作失败" : (fromSource ? "下发完成" : "复制完成"), summaryMsg, hasError ? ToastKind.Warning : ToastKind.Success);
        await Refresh();
    }
}
