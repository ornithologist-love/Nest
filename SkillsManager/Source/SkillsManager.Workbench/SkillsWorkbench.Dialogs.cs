using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Heron.ClientControls.Notifications;
using Heron.ClientFramework.Shell;
using Glyph = FluentIcons.Common.Icon;

namespace SkillsManager;

public sealed partial class SkillsWorkbench
{
    private async Task<bool> ShowDialogAsync(
        string title,
        Control content,
        string confirmLabel,
        ButtonRole confirmRole = ButtonRole.Primary,
        Glyph? confirmIcon = null,
        Glyph? titleIcon = null,
        double width = 640,
        double maxHeight = 640,
        bool scrollableContent = true)
    {
        var titleRow = HeronUi.Row(6);
        if (titleIcon is { } g) titleRow.Children.Add(HeronUi.Icon(g, 15, "FgDefaultBrush"));
        var titleText = HeronUi.Text(title, "textBody", wrap: false);
        titleText.FontWeight = FontWeight.SemiBold;
        titleRow.Children.Add(titleText);

        var window = new ShellWindow
        {
            Title = title,
            TitleContent = titleRow,
            ShowThemeButton = false,
            Width = width,
            SizeToContent = SizeToContent.Height,
            MaxHeight = maxHeight,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        var buttons = HeronUi.Row(8);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;

        if (confirmLabel != "关闭")
        {
            var cancel = HeronUi.Button("取消", role: ButtonRole.Secondary, size: ButtonSize.Medium);
            cancel.IsCancel = true;
            cancel.Click += (_, _) => window.Close(false);
            buttons.Children.Add(cancel);
        }

        var okRole = confirmLabel == "关闭" ? ButtonRole.Secondary : confirmRole;
        var ok = HeronUi.Button(confirmLabel, confirmIcon, okRole, ButtonSize.Medium);
        ok.IsDefault = confirmRole is not (ButtonRole.DangerSolid or ButtonRole.Danger);
        ok.Click += (_, _) => window.Close(true);
        buttons.Children.Add(ok);

        var panel = new Grid { RowDefinitions = new("*,Auto,Auto") };
        if (scrollableContent)
        {
            panel.Children.Add(new ScrollViewer
            {
                Content = content,
                MaxHeight = maxHeight - 130,
                Margin = new Thickness(20, 16),
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
            });
        }
        else
        {
            var host = new Border { Child = content, Margin = new Thickness(20, 16) };
            panel.Children.Add(host);
        }

        HeronUi.SetRow(panel, HeronUi.HLine(), 1);
        buttons.Margin = new Thickness(20, 12);
        HeronUi.SetRow(panel, buttons, 2);
        window.PageContent = panel;
        window.Styles.Add(CreateWorkbenchStyle());

        var prevDialog = activeDialog;
        var hostOwner = OwnerWindow;
        activeDialog = window;
        try
        {
            if (hostOwner is not null)
                return await window.ShowDialog<bool>(hostOwner);
            var tcs = new TaskCompletionSource<bool>();
            window.Closed += (_, _) => tcs.TrySetResult(false);
            window.Show();
            return await tcs.Task;
        }
        finally { activeDialog = prevDialog; }
    }

    private async Task<bool> ShowDiffReviewAsync(Skill incoming, Skill existing, string targetName, bool allowApprove)
    {
        var changes = await Task.Run(() => SkillStore.Differences(incoming, existing));
        if (changes.Count == 0)
        {
            Notify("无目录差异", $"{incoming.Name} 在 {targetName} 中的内容已完全一致。", ToastKind.Information);
            return true;
        }

        var root = new Grid { RowDefinitions = new("Auto,*"), RowSpacing = 12, Height = 440 };

        var banner = new Border { Padding = new Thickness(10, 7), BorderThickness = new Thickness(1) };
        banner.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgSurfaceSubtleBrush"));
        banner.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultBrush"));
        var bannerGrid = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 12 };
        bannerGrid.Children.Add(new StackPanel
        {
            Spacing = 2,
            Children =
            {
                HeronUi.Text($"即将写入：{incoming.Folder}", "textMeta", ellipsis: true),
                HeronUi.Text($"当前目标（{targetName}）：{existing.Folder}", "textMeta", ellipsis: true)
            }
        });
        HeronUi.SetCol(bannerGrid, HeronUi.CountPill($"{changes.Count} 处文件变更", "warning"), 1);
        banner.Child = bannerGrid;
        root.Children.Add(banner);

        var split = new Grid { ColumnDefinitions = new("220,10,*") };
        var fileList = new ListBox
        {
            ItemsSource = changes,
            SelectedIndex = 0
        };
        fileList.Classes.Add("compactList");
        fileList.ItemTemplate = new FuncDataTemplate<(string Path, string State)>((item, _) =>
        {
            var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 6 };
            var name = HeronUi.Text(item.Path, "textValue", ellipsis: true);
            ToolTip.SetTip(name, item.Path);
            row.Children.Add(name);
            var tag = HeronUi.CountPill(item.State, item.State == "移除" ? "warning" : item.State == "新增" ? "accent" : null);
            HeronUi.SetCol(row, tag, 1);
            return row;
        });

        var listBorder = new Border { Child = fileList, BorderThickness = new Thickness(1) };
        listBorder.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultBrush"));
        listBorder.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgSurfaceSubtleBrush"));

        var diffHost = new Border { BorderThickness = new Thickness(1), ClipToBounds = true };
        diffHost.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultBrush"));
        diffHost.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));

        void ShowFileDiff()
        {
            if (fileList.SelectedItem is not ValueTuple<string, string> selected) return;
            var oldText = TextDiff.TryReadTextFile(existing.Folder, selected.Item1);
            var newText = TextDiff.TryReadTextFile(incoming.Folder, selected.Item1);
            var diffLines = TextDiff.Compute(oldText, newText);
            diffHost.Child = HeronUi.DiffPanel(diffLines);
        }

        fileList.SelectionChanged += (_, _) => ShowFileDiff();
        ShowFileDiff();

        split.Children.Add(listBorder);
        HeronUi.SetCol(split, diffHost, 2);
        HeronUi.SetRow(root, split, 1);

        return await ShowDialogAsync(
            $"差异对比 · {incoming.Name} → {targetName}",
            root,
            allowApprove ? "允许覆盖此目标" : "关闭",
            allowApprove ? ButtonRole.Primary : ButtonRole.Secondary,
            allowApprove ? Glyph.Checkmark : null,
            Glyph.BranchCompare,
            width: 820,
            maxHeight: 620,
            scrollableContent: false);
    }

    private async Task Deploy(Version version)
    {
        if (drafts.ContainsKey(version.Skill.Folder))
            throw new IOException("请先保存当前文档草稿，再下发或复制。");

        var panel = new StackPanel { Spacing = 10 };

        var infoCard = new Border { Padding = new Thickness(10, 8), BorderThickness = new Thickness(1) };
        infoCard.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgSurfaceSubtleBrush"));
        infoCard.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultBrush"));
        infoCard.Child = new StackPanel
        {
            Spacing = 3,
            Children =
            {
                HeronUi.Row(6,
                    version.IsSource
                        ? HeronUi.Icon(Glyph.Library, 15, "AccentBrush")
                        : HeronUi.AgentIconControl(version.Label, 15, active: true),
                    HeronUi.Text($"{version.Skill.Name} · {version.Label}", "textBody", wrap: false)),
                HeronUi.SelectableText(version.Skill.Folder, "textMeta"),
                HeronUi.Text(
                    version.IsSource
                        ? "单向下发：将此源版本同步至勾选的 Agent，并记录同步基线。"
                        : "一次性跨工具复制：不修改技能源，也不写入源同步基线。",
                    "textSecondary")
            }
        };
        panel.Children.Add(infoCard);

        var options = new List<(CheckBox Box, Agent Agent, Skill? Installed, bool SafeByDefault)>();
        var quickBar = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
        quickBar.Children.Add(HeronUi.Text("选择目标 Agent", "textFieldLabel", wrap: false));

        var selectSafe = HeronUi.Button("全选可安全安装/更新", Glyph.CheckmarkCircle, ButtonRole.Link, ButtonSize.Small);
        var clearAll = HeronUi.Button("清空", Glyph.Dismiss, ButtonRole.Link, ButtonSize.Small);
        HeronUi.SetCol(quickBar, HeronUi.Row(8, selectSafe, clearAll), 1);
        panel.Children.Add(quickBar);

        var listBox = new StackPanel { Spacing = 0 };
        var listFrame = new Border { Child = listBox, BorderThickness = new Thickness(1), ClipToBounds = true };
        listFrame.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultBrush"));

        foreach (var (agent, snapshot) in targets)
        {
            var installed = snapshot.Skills.GetValueOrDefault(version.Skill.Name);
            var sameLocation = SkillStore.Overlaps(version.Skill.Folder, Path.Combine(agent.Root, version.Skill.Name));
            var same = installed?.Hash == version.Skill.Hash;
            var status = version.IsSource
                ? VersionState(version.Skill, installed, agent.Root, version.Skill.Name)
                : sameLocation ? "当前副本" : installed is null ? "未安装" : same ? "内容一致" : "内容不同 · 新旧未知";

            var needsReview = !sameLocation && installed is not null && !same && !(version.IsSource && status == "可更新");
            var safeDefault = !sameLocation && ((installed is null) || (version.IsSource && status == "可更新"));

            var check = new CheckBox
            {
                IsEnabled = !sameLocation && !needsReview && (!same || version.IsSource),
                IsChecked = safeDefault && version.IsSource && status == "可更新",
                VerticalAlignment = VerticalAlignment.Center
            };

            var rowGrid = new Grid { ColumnDefinitions = new("Auto,22,*,Auto,Auto"), ColumnSpacing = 8 };
            HeronUi.SetCol(rowGrid, check, 0);
            HeronUi.SetCol(rowGrid, HeronUi.AgentIconControl(agent.Name, 16, installed is not null), 1);

            var nameStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            var nameText = HeronUi.Text(agent.Name, "textBody", wrap: false);
            nameText.FontSize = 13;
            nameStack.Children.Add(nameText);
            var destPath = Path.Combine(agent.Root, version.Skill.Name);
            var pathText = HeronUi.Text(destPath, "textMeta", ellipsis: true);
            ToolTip.SetTip(pathText, destPath);
            nameStack.Children.Add(pathText);
            HeronUi.SetCol(rowGrid, nameStack, 2);

            HeronUi.SetCol(rowGrid, HeronUi.StatusBadge(sameLocation ? "当前副本" : status), 3);

            if (installed is not null && !same && !sameLocation)
            {
                var reviewed = false;
                var reviewBtn = HeronUi.Button("查看差异", Glyph.BranchCompare, ButtonRole.Secondary, ButtonSize.Small);
                var capturedAgent = agent;
                var capturedInstalled = installed;
                reviewBtn.Click += async (_, _) =>
                {
                    reviewBtn.IsLoading = true;
                    try
                    {
                        var approved = await ShowDiffReviewAsync(version.Skill, capturedInstalled, capturedAgent.Name, allowApprove: needsReview && !reviewed);
                        if (approved && needsReview)
                        {
                            reviewed = true;
                            check.IsEnabled = true;
                            check.IsChecked = true;
                            reviewBtn.Text = "已核对";
                            reviewBtn.IsEnabled = false;
                        }
                    }
                    catch (Exception e) { await ShowDialogAsync("无法查看差异", HeronUi.Text(e.Message), "关闭", titleIcon: Glyph.ErrorCircle); }
                    finally { reviewBtn.IsLoading = false; }
                };
                HeronUi.SetCol(rowGrid, reviewBtn, 4);
            }

            var rowBorder = new Border { Child = rowGrid };
            rowBorder.Classes.Add("agentRow");
            listBox.Children.Add(rowBorder);
            options.Add((check, agent, installed, safeDefault));
        }

        selectSafe.Click += (_, _) =>
        {
            foreach (var opt in options)
                if (opt.Box.IsEnabled && opt.SafeByDefault) opt.Box.IsChecked = true;
        };
        clearAll.Click += (_, _) =>
        {
            foreach (var opt in options) opt.Box.IsChecked = false;
        };

        panel.Children.Add(listFrame);
        panel.Children.Add(HeronUi.Row(6,
            HeronUi.Icon(Glyph.ShieldCheckmark, 14, "FgMetaBrush"),
            HeronUi.Text($"存在本地修改、冲突或新旧未知时需先核对差异；任何覆盖均会自动备份到：{BackupRoot}", "textMeta")));

        var title = version.IsSource ? "从源下发到 Agent" : "一次性复制到其他 Agent";
        if (!await ShowDialogAsync(title, panel, "执行安装 / 更新", ButtonRole.Success, Glyph.ArrowUpload, Glyph.Send, width: 680, maxHeight: 680))
            return;

        var chosen = options.Where(o => o.Box.IsChecked == true).Select(o => (o.Agent, o.Installed)).ToArray();
        if (chosen.Length == 0)
        {
            Notify("未选择目标", "请至少勾选一个 Agent 工具。", ToastKind.Warning);
            return;
        }
        await Transfer(version.Skill, chosen, confirmed: true, fromSource: version.IsSource);
    }

    private async Task WorkspaceSettings()
    {
        var content = new StackPanel { Spacing = 10 };
        var sourcePathText = HeronUi.SelectableText(settings.SourceRoot, "textValue");
        var scanText = HeronUi.Text(BuildScanSummaryText(), "textSecondary");
        var agentsHost = new StackPanel { Spacing = 0 };
        var running = false;

        void PopulateAgents()
        {
            agentsHost.Children.Clear();
            foreach (var (agent, snapshot) in targets)
            {
                var exists = Directory.Exists(agent.Root);
                var row = new Grid { ColumnDefinitions = new("20,130,*,Auto,Auto"), ColumnSpacing = 8 };
                HeronUi.SetCol(row, HeronUi.AgentIconControl(agent.Name, 15, exists), 0);
                var nameLabel = HeronUi.Text(agent.Name, "textBody", ellipsis: true);
                nameLabel.FontSize = 13;
                HeronUi.SetCol(row, nameLabel, 1);

                var pathLabel = HeronUi.Text(agent.Root, "textMeta", ellipsis: true);
                ToolTip.SetTip(pathLabel, agent.Root);
                HeronUi.SetCol(row, pathLabel, 2);

                HeronUi.SetCol(row, HeronUi.CountPill(exists ? $"{snapshot.Skills.Count} 项" : "未创建"), 3);

                var editBtn = HeronUi.Button("修改", Glyph.Edit, ButtonRole.Quiet, ButtonSize.Small, $"修改 {agent.Name} 目录");
                var captured = agent;
                editBtn.Click += async (_, _) => await RunSetting(async () => await PickAgentFolder(captured.Name));
                HeronUi.SetCol(row, editBtn, 4);

                var rowBorder = new Border { Child = row };
                rowBorder.Classes.Add("agentRow");
                agentsHost.Children.Add(rowBorder);
            }
        }

        async Task RunSetting(Func<Task> action)
        {
            if (running) return;
            running = true;
            content.IsEnabled = false;
            try
            {
                await action();
                sourcePathText.Text = settings.SourceRoot;
                scanText.Text = BuildScanSummaryText();
                PopulateAgents();
            }
            catch (Exception error)
            {
                await ShowDialogAsync("操作失败", HeronUi.Text(error.Message), "关闭", titleIcon: Glyph.ErrorCircle);
            }
            finally
            {
                running = false;
                content.IsEnabled = true;
            }
        }

        PopulateAgents();

        var sourceBody = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                HeronUi.Text("所有「与源一致 / 可更新 / 冲突」状态均只以此目录作为唯一权威基线。", "textSecondary"),
                HeronUi.Row(6, HeronUi.Icon(Glyph.Folder, 14, "FgSecondaryBrush"), sourcePathText),
                HeronUi.Row(8,
                    SettingBtn("更换技能源…", Glyph.FolderOpen, ChooseSource, ButtonRole.Primary),
                    SettingBtn("使用默认目录", Glyph.ArrowUndo, () => SetSource(null)),
                    SettingBtn("打开目录", Glyph.Open, () => OpenPath(settings.SourceRoot), ButtonRole.Quiet))
            }
        };

        var backupCount = await Task.Run(() => SkillStore.ListBackups(BackupRoot).Count);
        var backupBody = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                HeronUi.Text("编辑、覆盖或移除前的完整目录自动隔离备份于此，不参与技能扫描。", "textSecondary"),
                HeronUi.Row(6, HeronUi.Icon(Glyph.Archive, 14, "FgSecondaryBrush"), HeronUi.SelectableText(BackupRoot, "textValue")),
                HeronUi.Row(8,
                    SettingBtn("打开备份目录", Glyph.FolderOpen, () => { Directory.CreateDirectory(BackupRoot); return OpenPath(BackupRoot); }, ButtonRole.Quiet))
            }
        };

        var agentsFrame = new Border { Child = agentsHost, BorderThickness = new Thickness(1), ClipToBounds = true };
        agentsFrame.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultBrush"));
        var agentsBody = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                scanText,
                agentsFrame,
                HeronUi.Row(8,
                    SettingBtn("新增自定义工具…", Glyph.Add, ConfigureNewAgent),
                    SettingBtn("扫描详情", Glyph.Info, ScanDetails, ButtonRole.Quiet))
            }
        };

        content.Children.Add(HeronUi.FlatSection("技能源目录", settings.Source is null ? "个人默认" : "已自定义", Glyph.Library, sourceBody, expanded: true));
        content.Children.Add(HeronUi.FlatSection("Agent 工具目录", $"{targets.Length} 个位置", Glyph.Apps, agentsBody, expanded: true));
        content.Children.Add(HeronUi.FlatSection("独立备份目录", $"{backupCount} 份历史", Glyph.History, backupBody, expanded: false));

        await ShowDialogAsync("工作区设置", content, "关闭", titleIcon: Glyph.Settings, width: 700, maxHeight: 680);

        Heron.ClientControls.Buttons.IconButton SettingBtn(string label, Glyph glyph, Func<Task> action, ButtonRole role = ButtonRole.Secondary)
        {
            var btn = HeronUi.Button(label, glyph, role, ButtonSize.Small);
            btn.Click += async (_, _) => await RunSetting(action);
            return btn;
        }
    }

    private async Task PickAgentFolder(string agentName)
    {
        var folder = await Pick($"选择 {agentName} 的 skills 目录");
        if (folder is null) return;
        folder = SkillStore.Full(folder);
        SkillStore.CheckPath(folder);
        var choices = settings.Agents().ToArray();
        if (SkillStore.Overlaps(folder, settings.SourceRoot) || SkillStore.Overlaps(folder, BackupRoot) ||
            choices.Any(a => !a.Name.Equals(agentName, StringComparison.OrdinalIgnoreCase) && SkillStore.Overlaps(folder, a.Root)))
            throw new IOException("工具路径不能与技能源、备份或另一个工具目录重叠。");
        settings.CustomAgents[agentName] = folder;
        settings.Save();
        Notify("工具目录已更新", $"{agentName} → {folder}", ToastKind.Success);
        await Refresh();
    }

    private async Task ConfigureNewAgent()
    {
        var name = new TextBox { PlaceholderText = "例如 Windsurf / Roo Code" };
        var content = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                HeronUi.Text("工具名称", "textFieldLabel"),
                name,
                HeronUi.Text("下一步将选择该工具的 skills 目录。", "textSecondary")
            }
        };
        if (!await ShowDialogAsync("新增自定义工具", content, "选择目录…", ButtonRole.Primary, Glyph.FolderOpen, Glyph.Add, width: 460))
            return;
        var label = name.Text?.Trim();
        if (string.IsNullOrWhiteSpace(label) || label is "全部技能" or "已纳管" or "未纳管" or "需处理" or "技能源")
            throw new IOException("请输入有效的工具名称。");
        await PickAgentFolder(label);
    }

    private async Task CreateSkill()
    {
        var nameBox = new TextBox { PlaceholderText = "例如 my-awesome-skill" };
        var descBox = new TextBox { PlaceholderText = "一句话说明此技能的适用场景与触发条件（可选）", AcceptsReturn = false };
        var panel = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                HeronUi.Row(6, HeronUi.Icon(Glyph.Folder, 14, "FgSecondaryBrush"), HeronUi.Text($"创建位置：{settings.SourceRoot}", "textSecondary", ellipsis: true)),
                HeronUi.Text("技能目录名（小写字母、数字或连字符）", "textFieldLabel"),
                nameBox,
                HeronUi.Text("技能描述（写入 YAML description）", "textFieldLabel"),
                descBox
            }
        };
        if (!await ShowDialogAsync("新建技能", panel, "创建技能", ButtonRole.Primary, Glyph.Add, Glyph.DocumentEdit, width: 520))
            return;
        var id = SkillStore.ValidateName(nameBox.Text?.Trim() ?? "");
        if (source.Skills.ContainsKey(id) || source.Ambiguous?.Contains(id) == true)
            throw new IOException("技能源中已存在同名技能。");
        var desc = string.IsNullOrWhiteSpace(descBox.Text) ? "描述这个技能的用途与触发场景。" : descBox.Text.Trim();
        var initial = $"---\nname: {id}\ndescription: {desc}\n---\n\n# {id}\n\n";
        await Task.Run(() => SkillStore.SaveText(settings.SourceRoot, id, initial, null, BackupRoot));
        Notify("技能已创建", $"{id} 已创建于技能源，可直接开始编写。", ToastKind.Success);
        await Refresh();
        SelectSkill(id);
    }

    private async Task RestoreBackup()
    {
        var backups = await Task.Run(() => SkillStore.ListBackups(BackupRoot));
        var root = new Grid { RowDefinitions = new("Auto,*,Auto"), RowSpacing = 10, Height = 420 };

        var search = HeronUi.SearchInput("按技能名筛选历史备份…", out _);
        var browseExternal = HeronUi.Button("浏览其他文件夹…", Glyph.FolderOpen, ButtonRole.Quiet, ButtonSize.Small);
        var topRow = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
        topRow.Children.Add(search);
        HeronUi.SetCol(topRow, browseExternal, 1);
        root.Children.Add(topRow);

        var list = new ListBox();
        list.Classes.Add("compactList");
        list.ItemTemplate = new FuncDataTemplate<BackupEntry>((entry, _) =>
        {
            if (entry is null) return new Panel();
            var grid = new Grid { ColumnDefinitions = new("20,*,Auto"), ColumnSpacing = 8 };
            HeronUi.SetCol(grid, HeronUi.Icon(Glyph.History, 15, "FgSecondaryBrush"), 0);
            var info = new StackPanel { Spacing = 1 };
            var title = HeronUi.Text(entry.SkillName, "textBody", ellipsis: true);
            title.FontSize = 13;
            title.FontWeight = FontWeight.SemiBold;
            info.Children.Add(title);
            info.Children.Add(HeronUi.Text($"{entry.TimestampUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}  ·  {entry.FileCount} 个文件", "textMeta", ellipsis: true));
            HeronUi.SetCol(grid, info, 1);
            ToolTip.SetTip(grid, entry.Folder);
            return grid;
        });

        var emptyLabel = HeronUi.Text("暂无历史备份。每次保存、覆盖或移除技能时会自动生成备份。", "textSecondary");
        emptyLabel.HorizontalAlignment = HorizontalAlignment.Center;
        emptyLabel.VerticalAlignment = VerticalAlignment.Center;
        emptyLabel.Margin = new Thickness(16);

        void FilterBackups()
        {
            var q = search.Text?.Trim() ?? "";
            var filtered = backups.Where(b => b.SkillName.Contains(q, StringComparison.OrdinalIgnoreCase)).ToArray();
            list.ItemsSource = filtered;
            list.SelectedIndex = filtered.Length > 0 ? 0 : -1;
            emptyLabel.IsVisible = filtered.Length == 0;
        }
        search.TextChanged += (_, _) => FilterBackups();
        FilterBackups();

        var listContainer = new Border
        {
            BorderThickness = new Thickness(1),
            Child = new Panel { Children = { list, emptyLabel } }
        };
        listContainer.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultBrush"));
        listContainer.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgSurfaceSubtleBrush"));
        HeronUi.SetRow(root, listContainer, 1);

        var destinations = new[] { new Agent("技能源", settings.SourceRoot) }.Concat(targets.Select(t => t.Agent)).ToArray();
        var targetPicker = new ComboBox
        {
            ItemsSource = destinations.Select(d => d.Name).ToArray(),
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var destRow = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 10 };
        destRow.Children.Add(HeronUi.Text("恢复到目标", "textFieldLabel", wrap: false));
        HeronUi.SetCol(destRow, targetPicker, 1);
        HeronUi.SetRow(root, destRow, 2);

        string? pickedExternal = null;
        browseExternal.Click += async (_, _) =>
        {
            var provider = GetStorageProvider();
            if (provider is null) return;
            var start = Directory.Exists(BackupRoot)
                ? await provider.TryGetFolderFromPathAsync(BackupRoot)
                : null;
            var picked = await provider.OpenFolderPickerAsync(new()
            {
                Title = "选择备份中的具体技能文件夹",
                SuggestedStartLocation = start
            });
            pickedExternal = picked.FirstOrDefault()?.TryGetLocalPath();
            if (pickedExternal is not null) activeDialog?.Close(true);
        };

        if (!await ShowDialogAsync("备份历史与恢复", root, "恢复选中备份", ButtonRole.Primary, Glyph.ArrowUndo, Glyph.History, width: 640, maxHeight: 620, scrollableContent: false))
            return;

        var folder = pickedExternal ?? (list.SelectedItem as BackupEntry)?.Folder;
        if (folder is null)
        {
            Notify("未选择备份", "请先从列表中选择一份备份，或点击「浏览其他文件夹」。", ToastKind.Warning);
            return;
        }

        var backup = await Task.Run(() => SkillStore.Read(folder));
        var inSource = source.Skills.GetValueOrDefault(backup.Name);
        var idx = Math.Max(0, targetPicker.SelectedIndex);
        var destAgent = idx == 0 ? SourceLocation(inSource, backup.Name) : destinations[idx];
        var existing = idx == 0 ? inSource : SkillStore.Scan(destAgent.Root).Skills.GetValueOrDefault(backup.Name);
        await Transfer(backup, [(destAgent, existing)]);
        SelectSkill(backup.Name);
    }

    private Task ScanDetails() => ShowDialogAsync(
        "扫描详情",
        HeronUi.SelectableText(scanWarnings.Length == 0 ? "所有技能源与 Agent 目录均正常，没有发现扫描问题。" : string.Join("\n\n", scanWarnings), "textBody", wrap: true, ellipsis: false),
        "关闭",
        titleIcon: scanWarnings.Length == 0 ? Glyph.CheckmarkCircle : Glyph.Warning,
        width: 600);
}
