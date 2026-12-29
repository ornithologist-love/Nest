using FluentIcons.Avalonia;
using Avalonia.Automation;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Heron.ClientControls.Buttons;
using Heron.ClientControls.Icons;
using FluentIcons.Common;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using Heron.ClientFramework.Abstractions;
using Heron.ClientControls.Text;

namespace Heron.Plugins.SessionArchive;

internal sealed class ArchivePage : UserControl
{
    private sealed record WorkspaceChoice(string? Root, string Label)
    {
        public override string ToString() => Label;
    }
    private readonly ArchiveLibrary _library;
    private readonly ComboBox _workspace = new() { HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0,0,0,8), IsVisible = false };
    private readonly IconButton _copy = ActionButton("复制", Icon.Copy);
    private readonly TextBlock _history = Line("", 12, "FgSecondaryBrush");
    private readonly TextBox _search = new() { PlaceholderText = "搜索标题或工作区", MinWidth = 0 };
    private readonly ComboBox _scene = new() { ItemsSource = new[] { "当前代码", "任务进展", "个人偏好", "事实演化", "编辑历史" }, SelectedIndex = 0,
        IsVisible = false, Margin = new Thickness(0, 0, 0, 5), MinHeight = 28, FontSize = 12 };
    private string MemoryScene => _scene.SelectedIndex switch { 1 => "working", 2 => "chat", _ => "coding" };
    private string? HistoryMode => _scene.SelectedIndex switch { 3 => "summary", 4 => "edits", _ => null };
    private readonly IconButton _receiptSearch = ActionButton("查这场会话的记忆", Icon.Note);
    private readonly TextBlock _receiptNotice = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12,
        Classes = { "textSecondary" }, Margin = new Thickness(0, 0, 0, 5), IsVisible = false };
    private Entry? _receiptSource;
    private string? _receiptRoot;
    private string? _receiptScene;
    private readonly ComboBox _filter = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ListBox _list = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent };
    private readonly TextBlock _count = Line("", 12, "FgSecondaryBrush");
    private readonly TextBlock _title = Line("", 15, "FgPrimaryBrush", FontWeight.SemiBold);
    private readonly TextBlock _path = Line("", 12, "FgSecondaryBrush");
    private readonly TextBlock _notice = Line("", 13, "FgSecondaryBrush");
    private readonly IconButton _collect = ActionButton("立即归档", Icon.Archive, primary: true);
    private readonly TextBlock _summary = Line("", 12, "FgSecondaryBrush");
    private readonly CheckBox _full = new() { Content = "搜索正文", MinWidth = 0 };
    private readonly CheckBox _tasks = new() { Content = "含自动化", MinWidth = 0 };
    private readonly IconButton _export = ActionButton("导出", Icon.ArrowDownload);
    private readonly IconButton _attach = ActionButton("附加到草稿", Icon.Attach, primary: true);
    private readonly bool _pickerMode;
    private readonly IconButton _action = ActionButton("", Icon.ClipboardCheckmark);
    private readonly IconButton _back = ActionButton("返回列表", Icon.ArrowLeft);
    private readonly RenderAsEdit _transcript = new() { IsReadOnly = true, Compact = true, IsVisible = false };
    private readonly ListBox _body = new() { IsVisible = false, BorderThickness = new Thickness(0), Background = Brushes.Transparent };
    private readonly Button[] _tabs = [SectionTab("会话", Icon.Chat), SectionTab("HY 记忆", Icon.Note)];
    private const int SinglePaneWidth = 760;
    private readonly Grid _split = new() { ColumnDefinitions = new("278,5,*") };
    private readonly GridSplitter _divider = new() { ResizeDirection = GridResizeDirection.Columns,
        ResizeBehavior = GridResizeBehavior.PreviousAndNext, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _emptyList = Line("", 12, "FgSecondaryBrush");
    private bool? _singlePane;
    private double _listWidth = 278;
    private readonly Border _left;
    private readonly Grid _right;
    private readonly DispatcherTimer _typing = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private CancellationTokenSource? _load, _preview, _find, _collection;
    private Snapshot? _sessions;
    private List<Entry> _all = [];
    private List<Message> _messages = [];
    private Section _section;
    private bool _loading, _showDetail;
    private int _skipped;

    private static TextBlock Line(string value, double size, string brush, FontWeight? weight = null)
    {
        var label = new TextBlock { Text = value, FontSize = size, FontWeight = weight ?? FontWeight.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        label.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(brush));
        return label;
    }
    private static FluentIcon Glyph(Icon icon, double size = 14) => new()
        { Icon = icon, FontSize = size, VerticalAlignment = VerticalAlignment.Center };

    private static IconButton ActionButton(string text, Icon icon, bool primary = false, string? iconOnlyLabel = null)
    {
        var button = new IconButton { Text = text, Icon = Glyph(icon), IconSize = 14, Spacing = 5,
            MinWidth = iconOnlyLabel == null ? 0 : 28, MinHeight = 28, FontSize = 12,
            Padding = iconOnlyLabel == null ? new Thickness(7, 3) : new Thickness(4),
            CornerRadius = new CornerRadius(0), VerticalAlignment = VerticalAlignment.Center };
        button.Classes.Add(primary ? "primary" : "flat");
        if (iconOnlyLabel != null)
        {
            AutomationProperties.SetName(button, iconOnlyLabel);
            ToolTip.SetTip(button, iconOnlyLabel);
        }
        return button;
    }

    private static Button SectionTab(string name, Icon icon)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5,
            Children = { Glyph(icon), new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center } } };
        var tab = new Button { Content = content, Height = 32, MinWidth = 0, Padding = new Thickness(9, 0),
            FontSize = 12, CornerRadius = new CornerRadius(0), BorderThickness = new Thickness(0, 0, 0, 2),
            Classes = { "archiveSection" } };
        AutomationProperties.SetName(tab, name);
        return tab;
    }

    private void InstallWorkspaceStyles()
    {
        void StyleFor(Func<Selector?, Selector> select, params Setter[] setters)
        {
            var style = new Style(select);
            foreach (var setter in setters) style.Setters.Add(setter);
            Styles.Add(style);
        }
        static DynamicResourceExtension Brush(string key) => new(key);
        StyleFor(s => s.OfType<Button>().Class("archiveSection"),
            new Setter(BackgroundProperty, Brushes.Transparent), new Setter(BorderBrushProperty, Brushes.Transparent),
            new Setter(ForegroundProperty, Brush("FgSecondaryBrush")));
        StyleFor(s => s.OfType<Button>().Class("archiveSection").Class(":pointerover"),
            new Setter(BackgroundProperty, Brush("BgHoverBrush")));
        StyleFor(s => s.OfType<Button>().Class("archiveSection").Class("selected"),
            new Setter(BorderBrushProperty, Brush("TabItemLinePipeSelectedBackground")),
            new Setter(ForegroundProperty, Brush("FgPrimaryBrush")), new Setter(FontWeightProperty, FontWeight.SemiBold));
        StyleFor(s => s.OfType<ListBoxItem>().Class("archiveRow"),
            new Setter(BackgroundProperty, Brushes.Transparent), new Setter(BorderBrushProperty, Brushes.Transparent));
        StyleFor(s => s.OfType<ListBoxItem>().Class("archiveRow").Class(":pointerover"),
            new Setter(BackgroundProperty, Brush("BgHoverBrush")));
        StyleFor(s => s.OfType<ListBoxItem>().Class("archiveRow").Class(":selected"),
            new Setter(BackgroundProperty, Brush("BgSelectedBrush")), new Setter(BorderBrushProperty, Brush("NavIndicatorBrush")));
    }

    private static Grid GridOf(string columns, string rows, params (Control Child, int Column, int Row)[] children)
    {
        var grid = new Grid { ColumnDefinitions = new(columns), RowDefinitions = new(rows) };
        foreach (var (child, col, row) in children)
        {
            Grid.SetColumn(child, col);
            Grid.SetRow(child, row);
            grid.Children.Add(child);
        }
        return grid;
    }
    private static Border Rule(Control child, Thickness border)
    {
        var b = new Border { Child = child, BorderThickness = border };
        b.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultBrush"));
        return b;
    }
    private Control EntryIcon(Entry entry)
    {
        if (_section != Section.Sessions)
            return Glyph(_section == Section.Cards ? Icon.Note : Icon.ClipboardCheckmark);
        return AIToolIcons.TryResolve(entry.Source, filledHeron: true) is { } icon
            ? AIToolIcons.Create(icon, 15) : Glyph(Icon.Chat);
    }

    public ArchivePage(ArchiveLibrary library, Action<ClientConversationAttachment>? confirm = null, Action? cancel = null, bool showSettings = false, bool showAudit = false)
    {
        _library = library;
        _pickerMode = confirm != null;
        InstallWorkspaceStyles();
        var reload = ActionButton("", Icon.ArrowClockwise, iconOnlyLabel: "刷新");
        reload.Click += (_, _) => Load(_list.SelectedItem is Entry e ? e.Key : null);
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0 };
        foreach (var tab in _tabs)
        {
            if (_pickerMode) break;
            tabs.Children.Add(tab);
            tab.Click += (_, _) => SelectSection((Section)Array.IndexOf(_tabs, tab));
        }
        if (cancel != null)
        {
            var close = ActionButton("取消", Icon.Dismiss);
            close.Click += (_, _) => cancel();
            tabs.Children.Add(close);
        }
        _collect.IsVisible = !_pickerMode;
        _collect.MinWidth = 94;
        _collect.Margin = new Thickness(0, 0, 7, 0);
        ToolTip.SetTip(_collect, "立即扫描本机会话并更新归档");
        _collect.Click += async (_, _) => await CollectAsync();
        var tabScroll = new ScrollViewer { Content = tabs, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var toolbar = GridOf("Auto,*,Auto", "Auto", (_collect,0,0), (tabScroll,1,0), (reload,2,0));
        reload.HorizontalAlignment = HorizontalAlignment.Right;
        toolbar.Margin = new Thickness(8,0,6,0);
        _summary.Margin = new Thickness(9,3,8,3);
        _summary.IsVisible = false;
        var statusBar = Rule(_summary, new Thickness(0,1,0,0));
        statusBar.Bind(IsVisibleProperty, _summary.GetObservable(IsVisibleProperty));
        statusBar.Bind(BackgroundProperty, new DynamicResourceExtension("BgSurfaceSubtleBrush"));
        _list.Padding = new Thickness(0);
        _list.PreparingContainer += (_, args) =>
        {
            if (args.Container is ListBoxItem row)
            {
                row.Height = double.NaN;
                row.Classes.Add("archiveRow");
                row.Margin = new Thickness(0);
                row.BorderThickness = new Thickness(2, 0, 0, 0);
                row.CornerRadius = new CornerRadius(0);
                row.Padding = new Thickness(7,4);
                row.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            }
        };
        _list.ItemTemplate = new FuncDataTemplate<Entry>((e, _) =>
        {
            if (e is null) return null;
            var label = Line(e.Title, 13, "FgPrimaryBrush", FontWeight.Medium);
            ToolTip.SetTip(label, e.Title);
            var icon = EntryIcon(e);
            icon.VerticalAlignment = VerticalAlignment.Center;
            var text = new StackPanel { Spacing = 1, Margin = new Thickness(8,0,0,0),
                Children = { label, Line(e.Caption, 11, "FgMetaBrush") } };
            return GridOf("Auto,*", "Auto", (icon,0,0), (text,1,0));
        });
        _body.ItemTemplate = new FuncDataTemplate<Message>((m, _) =>
        {
            if (m is null) return null;
            var text = new SelectableTextBlock { Text = m.Text, TextWrapping = TextWrapping.Wrap, FontSize = 13,
                LineHeight = 21, Margin = new Thickness(0, 4, 0, 8) };
            text.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("FgDefaultBrush"));
            return new StackPanel { Children = {
                Line(ArchiveLibrary.Label(m.Role), 12, m.Role == "user" ? "FgLinkBrush" : "FgSecondaryBrush", FontWeight.SemiBold), text } };
        });
        foreach (var list in new[] { _body, _list })
        {
            list.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
            list.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        }
        _search.CornerRadius = _filter.CornerRadius = _workspace.CornerRadius = new CornerRadius(0);
        _search.MinHeight = _filter.MinHeight = _workspace.MinHeight = 28;
        _search.FontSize = _filter.FontSize = _workspace.FontSize = _full.FontSize = _tasks.FontSize = 12;
        AutomationProperties.SetName(_search, "搜索会话或记忆");
        AutomationProperties.SetName(_filter, "筛选来源或类型");
        AutomationProperties.SetName(_workspace, "筛选工作区");
        _count.Margin = new Thickness(8, 0, 0, 0);
        var options = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center, Children = { _full, _tasks } };
        ToolTip.SetTip(_full, "在本机逐条查找会话内容，输入变化后自动取消旧搜索");
        var filterBody = GridOf("*,Auto,Auto,Auto", "Auto,Auto,Auto", (_search,0,0), (_filter,1,0),
            (options,2,0), (_count,3,0), (_workspace,0,2));
        filterBody.Margin = new Thickness(8,6,8,4);
        var scope = new StackPanel { Children = { _scene, _workspace, _receiptNotice } };
        filterBody.Children.Remove(_workspace);
        filterBody.Children.Add(scope);
        Grid.SetColumnSpan(scope, 4);
        AutomationProperties.SetName(_scene, "HY 记忆场景");
        void LayoutFilters(double width)
        {
            var inline = width >= 490;
            _filter.Width = inline ? 112 : double.NaN;
            _filter.Margin = inline ? new Thickness(6,0,0,0) : new Thickness(0,4,0,0);
            options.Margin = inline ? new Thickness(8,0,0,0) : new Thickness(0,3,0,0);
            Grid.SetColumnSpan(_search, inline ? 1 : 4);
            Grid.SetColumn(_filter, inline ? 1 : 0);
            Grid.SetRow(_filter, inline ? 0 : 1);
            Grid.SetColumnSpan(_filter, 1);
            Grid.SetColumn(options, inline ? 2 : 0);
            Grid.SetRow(options, inline ? 0 : 2);
            Grid.SetColumnSpan(options, inline ? 1 : 4);
            Grid.SetRow(_count, inline ? 0 : 1);
            Grid.SetRow(scope, inline ? 2 : 3);
        }
        filterBody.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        LayoutFilters(0);
        filterBody.SizeChanged += (_, e) => LayoutFilters(e.NewSize.Width);
        _emptyList.Margin = new Thickness(9,8);
        _emptyList.VerticalAlignment = VerticalAlignment.Top;
        _emptyList.IsHitTestVisible = false;
        var side = GridOf("*", "Auto,*", (Rule(filterBody, new Thickness(0,0,0,1)),0,0), (_list,0,1), (_emptyList,0,1));
        _left = Rule(side, new Thickness(0));
        _left.Bind(Border.BackgroundProperty, new DynamicResourceExtension("NavBgBrush"));
        var actions = new WrapPanel { Orientation = Orientation.Horizontal, Children = { _back, _action, _copy, _export, _attach, _receiptSearch } };
        _attach.IsVisible = _receiptSearch.IsVisible = false;
        _receiptSearch.Click += (_, _) =>
        {
            if (_list.SelectedItem is not Entry item || _receiptRoot == null) return;
            _receiptSource = item;
            _scene.SelectedIndex = _receiptScene switch { "working" => 1, "chat" => 2, _ => 0 };
            SelectSection(Section.Cards);
            _search.Focus();
        };
        _attach.Click += (_, _) =>
        {
            if (confirm == null || _list.SelectedItem is not Entry item || _messages.Count == 0) return;
            string title = new string(item.Title.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).Take(60).ToArray()).Trim();
            confirm(new ClientConversationAttachment((title.Length == 0 ? "历史会话" : title) + ".md",
                ArchiveLibrary.Export(item, _messages, json: false)));
        };
        foreach (var button in actions.Children) button.Margin = new Thickness(3,0,0,0);
        _title.Margin = new Thickness(0,0,12,0);
        _path.Margin = new Thickness(0,2,0,0);
        _history.Margin = new Thickness(0,2,0,0);
        _history.IsVisible = false;
        var heading = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(actions, Dock.Right);
        heading.Children.Add(actions);
        heading.Children.Add(new StackPanel { Children = { _title, _path, _history } });
        heading.SizeChanged += (_, e) =>
        {
            var narrow = e.NewSize.Width < 460;
            DockPanel.SetDock(actions, narrow ? Dock.Bottom : Dock.Right);
            actions.Margin = narrow ? new Thickness(0,8,0,0) : default;
        };
        heading.Margin = new Thickness(12,7,9,6);
        _notice.Margin = new Thickness(12,5);
        _body.Margin = new Thickness(8,0,8,4);
        _transcript.Margin = _body.Margin;
        Avalonia.Automation.AutomationProperties.SetName(_transcript, "会话正文");
        _right = GridOf("*","Auto,Auto,*", (Rule(heading,new Thickness(0,0,0,1)),0,0), (_notice,0,1), (_body,0,2), (_transcript,0,2));
        Grid.SetColumn(_right, 2);
        Grid.SetColumn(_divider, 1);
        _divider.Cursor = new Cursor(StandardCursorType.SizeWestEast);
        _divider.Background = Brushes.Transparent;
        _divider.Focusable = true;
        var dividerRule = new Border { Width = 1, HorizontalAlignment = HorizontalAlignment.Center, IsHitTestVisible = false };
        dividerRule.Bind(BackgroundProperty, new DynamicResourceExtension("BorderDefaultBrush"));
        Grid.SetColumn(dividerRule, 1);
        _split.Children.Add(dividerRule);
        AutomationProperties.SetName(_divider, "调整会话列表宽度");
        _split.Children.Add(_left);
        _split.Children.Add(_divider);
        _divider.ZIndex = 2;
        _split.Children.Add(_right);
        _right.Bind(BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
        var layout = GridOf("*","Auto,*,Auto", (Rule(toolbar,new Thickness(0,0,0,1)),0,0), (_split,0,1), (statusBar,0,2));
        Content = layout;
        if (!_pickerMode)
        {
            var audit = SectionTab("审计", Icon.ChartMultiple);
            var settings = SectionTab("设置", Icon.Settings);
            tabs.Children.Add(audit);
            tabs.Children.Add(settings);
            Control? panel = null;
            Button? active = null;
            void ShowPanel(Button tab, Func<Control> create)
            {
                if (active == tab || _collection != null) return;
                if (panel != null) layout.Children.Remove(panel);
                active?.Classes.Remove("selected");
                foreach (var item in _tabs) item.Classes.Remove("selected");
                active = tab;
                tab.Classes.Add("selected");
                _split.IsVisible = false;
                _collect.IsVisible = reload.IsVisible = false;
                statusBar.SetCurrentValue(IsVisibleProperty, false);
                panel = create();
                Grid.SetRow(panel, 1);
                layout.Children.Add(panel);
            }
            audit.Click += (_, _) => ShowPanel(audit, () => new ArchiveAuditView(_library));
            settings.Click += (_, _) => ShowPanel(settings, () => new MemorySettingsView(_library.Settings));
            if (showAudit) ShowPanel(audit, () => new ArchiveAuditView(_library));
            else if (showSettings) ShowPanel(settings, () => new MemorySettingsView(_library.Settings));
            foreach (var tab in _tabs) tab.Click += (_, _) =>
            {
                if (panel == null) return;
                layout.Children.Remove(panel);
                panel = null;
                active?.Classes.Remove("selected");
                active = null;
                _split.IsVisible = reload.IsVisible = true;
                statusBar.SetCurrentValue(IsVisibleProperty, _summary.IsVisible);
                _collect.IsVisible = _section == Section.Sessions || _collection != null;
            };
        }
        _list.SelectionChanged += (_, _) => Preview();
        // In a narrow pane Ctrl+F can return to the list while keeping its selection.
        _list.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (_singlePane == true && !_showDetail && _list.SelectedItem is Entry
                && e.Source is Avalonia.Visual source && source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { IsSelected: true })
            {
                _showDetail = true;
                LayoutPanels();
            }
        }, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        _workspace.SelectionChanged += (_, _) =>
        {
            ToolTip.SetTip(_workspace, (_workspace.SelectedItem as WorkspaceChoice)?.Root);
            if (!_loading && _section == Section.Cards) Filter();
        };
        _scene.SelectionChanged += (_, _) => { if (!_loading && _section == Section.Cards) Load(); };
        _filter.SelectionChanged += (_, _) => { if (!_loading) Filter(); };
        _search.TextChanged += (_, _) => { Stop(ref _find); _typing.Stop(); _typing.Start(); };
        _full.IsCheckedChanged += (_, _) =>
        {
            if (_section != Section.Sessions) return;
            _search.PlaceholderText = _full.IsChecked == true ? "搜索标题、正文或工作区" : "搜索标题或工作区";
            if (!_loading) Filter();
        };
        _tasks.IsCheckedChanged += (_, _) => { if (!_loading && _section == Section.Sessions) Filter(); };
        _typing.Tick += (_, _) => { _typing.Stop(); if (!_loading) Filter(); };
        _copy.Click += async (_, _) => await CopyAsync();
        _export.Click += async (_, _) => await SaveAsync();
        _action.Click += async (_, _) => await ActAsync();
        _back.Click += (_, _) => { _showDetail = false; _list.SelectedIndex = -1; LayoutPanels(); };
        SizeChanged += (_, _) => LayoutPanels();
        AttachedToVisualTree += (_, _) => { if (_split.IsVisible) Load(); };
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (!_split.IsVisible || e.Key != Key.F || e.KeyModifiers != KeyModifiers.Control) return;
            if (_singlePane == true && _showDetail)
            {
                _showDetail = false;
                LayoutPanels();
            }
            _search.Focus();
            _search.SelectAll();
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        ToolTip.SetTip(_search, "查找会话或记忆（Ctrl+F）");
        if (_pickerMode) Loaded += (_, _) => _search.Focus();
        DetachedFromVisualTree += (_, _) =>
        {
            _typing.Stop();
            Stop(ref _load); Stop(ref _preview); Stop(ref _find); Stop(ref _collection);
            ClearPreviewBody();
            _messages = [];
            _collect.Text = "立即归档";
            _collect.IsEnabled = true;
        };
    }

    private void LayoutPanels()
    {
        var narrow = Bounds.Width is > 0 and < SinglePaneWidth;
        var list = _split.ColumnDefinitions[0];
        if (_singlePane != narrow)
        {
            if (_singlePane == false && list.Width.IsAbsolute) _listWidth = list.Width.Value;
            _singlePane = narrow;
            list.MinWidth = narrow ? 0 : 210;
            list.MaxWidth = narrow ? double.PositiveInfinity : 385;
            _split.ColumnDefinitions[1].Width = new GridLength(narrow ? 0 : 5);
            _split.ColumnDefinitions[2].MinWidth = narrow ? 0 : 310;
            if (!narrow) list.Width = new GridLength(_listWidth);
        }
        if (narrow) list.Width = _showDetail ? new GridLength(0) : GridLength.Star;
        _split.ColumnDefinitions[2].Width = narrow && !_showDetail ? new GridLength(0) : GridLength.Star;
        _left.IsVisible = !narrow || !_showDetail;
        _right.IsVisible = !narrow || _showDetail;
        _divider.IsVisible = !narrow;
        _back.IsVisible = narrow;
    }
    private void SelectSection(Section section, string? key = null)
    {
        _section = section;
        _showDetail = false;
        _search.Text = "";
        _typing.Stop();
        Load(key, reuseSessions: true);
    }
    private static void Stop(ref CancellationTokenSource? cts)
    {
        cts?.Cancel(); cts?.Dispose(); cts = null;
    }
    private void Status(string text)
    {
        _notice.Text = text;
        _notice.IsVisible = text.Length != 0;
        ToolTip.SetTip(_notice, text);
    }
    private static string Error(Exception error) => error switch
    {
        SqliteException => "无法读取闪卡库，请检查数据库版本或稍后刷新。",
        UnauthorizedAccessException => "无法访问所选目录。",
        IOException => "文件正在使用或已移动，请稍后刷新。",
        _ => "内容已变化或格式无效，请刷新。"
    };

    private void Summary(string text, string details = "")
    {
        _summary.Text = text;
        _summary.IsVisible = text.Length > 0 && (_section == Section.Sessions || _collection != null);
        ToolTip.SetTip(_summary, string.IsNullOrEmpty(details) ? text : text + Environment.NewLine + details);
    }

    private async Task CollectAsync()
    {
        if (_collection != null)
        {
            _collection.Cancel();
            _collect.IsEnabled = false;
            Summary("正在取消归档…");
            return;
        }
        var source = _collection = new CancellationTokenSource();
        var token = source.Token;
        _collect.Text = "取消归档";
        Summary("正在查找本机会话…");
        var progress = new Progress<int>(n =>
        {
            if (_collection == source && !token.IsCancellationRequested) Summary($"正在归档，已扫描 {n} 条");
        });
        try
        {
            var report = await Task.Run(() => _library.Collect(token, progress));
            if (_collection != source) return;
            _sessions = null;
            Stop(ref _collection);
            Summary(report.Status switch
            {
                "cancelled" => "已取消归档", "failed" => "归档失败，请检查索引和目录权限。",
                _ => $"新增或更新 {report.Saved} · 未变化 {report.Unchanged} · 失败 {report.Failed}"
            });
            if (_section == Section.Sessions) Load(_list.SelectedItem is Entry e && ArchiveLibrary.Digest(e.Key) ? e.Key : null);
        }
        catch (Exception ex)
        {
            if (_collection != source) return;
            Stop(ref _collection);
            Summary(ex is IOException ? "无法写入归档，请检查是否已有归档任务运行。" : Error(ex));
        }
        finally
        {
            if (_collection == null)
            {
                _collect.IsEnabled = true;
                _collect.IsVisible = _section == Section.Sessions;
                _collect.Text = "立即归档";
            }
        }
    }

    private async void Load(string? select = null, bool reuseSessions = false)
    {
        _typing.Stop();
        Stop(ref _load); Stop(ref _preview); Stop(ref _find);
        var token = (_load = new()).Token;
        var section = _section;
        _loading = true;
        _all = []; _list.ItemsSource = null; _count.Text = _emptyList.Text = "读取中…"; _emptyList.IsVisible = true;
        for (int i = 0; i < _tabs.Length; ++i) _tabs[i].Classes.Set("selected", i == (int)section);
        var lastRoot = (_workspace.SelectedItem as WorkspaceChoice)?.Root;
        var lastFilter = select != null ? _filter.SelectedItem as string : null;
        _filter.IsEnabled = _workspace.IsEnabled = _scene.IsEnabled = false;
        _workspace.IsVisible = _scene.IsVisible = section == Section.Cards;
        _receiptNotice.IsVisible = false;
        if (section != Section.Cards) { _receiptSource = null; _receiptRoot = null; _receiptScene = null; }
        var scene = MemoryScene;
        _full.IsVisible = _tasks.IsVisible = section == Section.Sessions;
        _collect.IsVisible = !_pickerMode && (section == Section.Sessions || _collection != null);
        if (_collection == null && section != Section.Sessions) Summary("");
        _search.PlaceholderText = section == Section.Sessions && _full.IsChecked != true ? "搜索标题或工作区" : "搜索标题、正文或工作区";
        Preview();
        LayoutPanels();
        try
        {
            if (!reuseSessions && section == Section.Sessions) _sessions = null;
            var snapshot = section == Section.Sessions && _sessions != null ? _sessions
                : await Task.Run(() => _library.Read(section, token, scene), token);
            var roots = section == Section.Cards ? await Task.Run(_library.RecallWorkspaceRoots, token) : [];
            if (token.IsCancellationRequested) return;
            if (section == Section.Sessions)
            {
                _sessions = snapshot;
                if (_collection == null) Summary(snapshot.Summary, snapshot.Details);
            }
            _all = snapshot.Entries;
            _skipped = snapshot.Skipped;
            string[] kinds = [section == Section.Sessions ? "全部来源" : "全部类型", .. _all.Select(e => e.Source).Distinct().Order()];
            _filter.ItemsSource = kinds;
            _filter.SelectedIndex = Math.Max(0, Array.IndexOf(kinds, lastFilter));
            if (section == Section.Cards)
            {
                var workspaces = new List<WorkspaceChoice> { new(null, "全部工作区") };
                foreach (var group in _all.GroupBy(e => e.Memory!.Root).OrderByDescending(g => g.Count()).ThenBy(g => g.Key))
                {
                    var root = group.Key;
                    var label = root.Length == 0 ? "未归类" : root;
                    workspaces.Add(new(root, $"{label}  ({group.Count()})"));
                }
                foreach (var root in roots.Concat(_receiptRoot == null ? [] : new[] { _receiptRoot }))
                    if (workspaces.All(w => w.Root != root)) workspaces.Add(new(root, root));
                _workspace.ItemsSource = workspaces;
                _workspace.SelectedIndex = Math.Max(0, workspaces.FindIndex(w => w.Root == (_receiptSource == null ? lastRoot : _receiptRoot)));
            }
            _filter.IsEnabled = _workspace.IsEnabled = _scene.IsEnabled = true;
            _loading = false;
            Filter(select);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            _loading = false; _scene.IsEnabled = true; _count.Text = _emptyList.Text = "加载失败"; Status(Error(ex));
        }
        catch (Exception) when (token.IsCancellationRequested) { }
    }

    private async void Filter(string? select = null)
    {
        _typing.Stop();
        Stop(ref _find);
        string query = _search.Text?.Trim() ?? "";
        var token = (_find = new()).Token;
        var root = _section == Section.Cards ? (_workspace.SelectedItem as WorkspaceChoice)?.Root : null;
        var rows = _all.Where(e => (_filter.SelectedIndex <= 0 || Equals(_filter.SelectedItem,e.Source))
            && (root == null || e.Memory?.Root == root)
            && (!e.Automation || _tasks.IsChecked == true || e.Key == select)).ToList();
        var skipped = _skipped;
        var receiptText = query.Length == 0 && root != null && root == _receiptRoot && _receiptSource != null
            ? "输入问题，核对所选会话最近一次 HY 写入是否在结果中。" : "";
        var receiptDetails = "";
        _receiptNotice.IsVisible = false;
        if (query.Length > 0)
        {
            var fullText = _section == Section.Sessions && _full.IsChecked == true;
            _count.Text = "搜索中…";
            try
            {
                var candidates = rows;
                var result = _section == Section.Cards
                    ? await _library.SearchMemoriesAsync(candidates, root, query, token, MemoryScene, HistoryMode,
                        root != null && root == _receiptRoot ? _receiptSource?.Key : null)
                    : await Task.Run(() => _library.Search(candidates, query, fullText, token), token);
                if (token.IsCancellationRequested) return;
                rows = result.Entries;
                skipped += result.Skipped;
                receiptText = result.Summary;
                receiptDetails = result.Details;
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested) { _list.ItemsSource = null; _emptyList.IsVisible = true; _emptyList.Text = ex is MemoryQueryException ? ex.Message : Error(ex);
                    _count.Text = "搜索失败"; ToolTip.SetTip(_count, _emptyList.Text); }
                return;
            }
        }
        _count.Text = $"{rows.Count} 条" + (skipped > 0 ? $" · 跳过 {skipped}" : "");
        ToolTip.SetTip(_count, null);
        _receiptNotice.Text = receiptText;
        _receiptNotice.IsVisible = receiptText.Length > 0;
        ToolTip.SetTip(_receiptNotice, receiptDetails.Length == 0 ? null : receiptDetails);
        _emptyList.Text = query.Length > 0 ? "没有匹配的记录" : _section switch
        {
            Section.Cards when MemoryScene == "chat" => "输入问题，查询个人偏好和对话事实",
            Section.Cards => "暂无记忆", Section.Reviews => "暂无待审核项目", _ => "暂无会话记录"
        };
        _emptyList.IsVisible = rows.Count == 0;
        _list.ItemsSource = rows;
        var selected = rows.FindIndex(e => e.Key == select);
        if (select != null && selected < 0)
        {
            _showDetail = true;
            LayoutPanels();
            _list.SelectedIndex = -1;
            Preview();
            _title.Text = "未找到来源会话";
            Status("来源可能尚未归档或已移动。");
            return;
        }
        _list.SelectedIndex = selected >= 0 ? selected : rows.Count > 0 && Bounds.Width >= SinglePaneWidth ? 0 : -1;
        if (selected >= 0) _list.ScrollIntoView(selected);
        if (_list.SelectedIndex < 0) { _showDetail = false; LayoutPanels(); Preview(); }
    }

    private void ClearPreviewBody()
    {
        _body.ItemsSource = null;
        _body.IsVisible = false;
        _transcript.IsVisible = false;
        _transcript.Text = "";
    }

    private async void Preview()
    {
        Stop(ref _preview);
        ClearPreviewBody();
        _messages = [];
        _history.IsVisible = _copy.IsVisible = _action.IsVisible = _export.IsVisible = _attach.IsVisible = _receiptSearch.IsVisible = false;
        if (_list.SelectedItem is not Entry item)
        {
            _title.Text = _loading ? "正在读取…" : _list.ItemCount > 0 ? "选择一条记录" : "暂无匹配记录";
            _path.Text = "";
            Status("");
            return;
        }
        _showDetail = true; LayoutPanels();
        var token = (_preview = new()).Token;
        _title.Text = item.Title;
        _path.Text = string.Join("  ·  ", new[] { item.Source, item.Workspace,
            item.Time == default ? "" : item.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm") }.Where(x => x.Length > 0));
        ToolTip.SetTip(_title, _title.Text);
        ToolTip.SetTip(_path, item.Memory?.Root is {Length: > 0} root ? root : _path.Text);
        if (item.Memory is { } card)
        {
            _history.Text = string.Join(" · ", new[] { card.Provider, card.Kind == "chat" ? "" :
                card.Branch.Length == 0 ? "分支未知" : "记录分支 " + card.Branch }.Where(x => x.Length > 0));
            _history.IsVisible = _history.Text.Length > 0;
            ToolTip.SetTip(_history, _history.Text);
        }
        Status("正在读取…");
        try
        {
            var session = _section == Section.Sessions;
            var query = session && _full.IsChecked == true ? _search.Text?.Trim() ?? "" : "";
            var (messages, document) = await Task.Run(() =>
            {
                var rows = _library.Preview(item, token);
                return (rows, session ? ArchiveTranscript.Build(rows, query, token) : null);
            }, token);
            if (token.IsCancellationRequested) return;
            if (!session)
            {
                if (item.Evolution is { } evolution) messages.Add(new("assistant", "HY 事实演化（历史，不是当前结论）\n" + evolution));
                if (item.Edits is { } edits) messages.Add(new("assistant", "HY 已记录的编辑历史（不代表当前文件）\n" + edits));
            }
            _messages = messages;
            if (document is not null && messages.Count > 0)
            {
                _transcript.SetReadOnlyDocument(document.Text, document.SectionStarts);
                _transcript.IsVisible = true;
                if (document.MatchOffset >= 0)
                {
                    // The editor needs a sized viewport before scrolling to a source offset.
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!token.IsCancellationRequested && _transcript.IsVisible)
                            _transcript.HighlightMatch(document.MatchOffset, query.Length);
                    }, DispatcherPriority.Loaded);
                }
            }
            else if (!session)
            {
                _body.ItemsSource = messages;
                _body.IsVisible = messages.Count > 0;
                if (messages.Count > 0) _body.ScrollIntoView(0);
            }
            _export.IsVisible = !_pickerMode && messages.Count > 0 && _section == Section.Sessions;
            _attach.IsVisible = _pickerMode && messages.Count > 0;
            _copy.IsVisible = !_pickerMode && (_export.IsVisible || item.Memory?.Summary.Length > 0);
            _copy.Text = item.Memory == null ? "复制 Markdown" : "复制摘要";
            _action.IsVisible = !_pickerMode && (item.Decision != null || !string.IsNullOrEmpty(item.Evidence));
            _action.Text = item.Decision switch { "keep" => "保留闪卡", "skip" => "跳过合并", _ => "查看来源" };
            Status(messages.Count == 0 ? "暂无正文" : "");
            if (session && !_pickerMode && item.File != null)
            {
                try
                {
                    var receipt = await _library.GetReceiptAsync(item.Key, token);
                    if (receipt != null && !token.IsCancellationRequested)
                    {
                        _history.Text = receipt.Label;
                        _history.IsVisible = true;
                        ToolTip.SetTip(_history, receipt.Description);
                        var resolved = receipt.status == "stored" ? await Task.Run(() => _library.RecallWorkspaceFor(item.Key), token) : null;
                        if (!token.IsCancellationRequested)
                        {
                            _receiptScene = receipt.scene;
                            _receiptRoot = resolved;
                            _receiptSearch.IsVisible = _receiptRoot != null;
                        }
                    }
                }
                catch (MemoryQueryException error) when (!token.IsCancellationRequested)
                { _history.Text = "未能读取 HY 回执"; _history.IsVisible = true; ToolTip.SetTip(_history, error.Message); }
            }
        }
        catch (Exception ex) { if (!token.IsCancellationRequested) Status(Error(ex)); }
    }

    private async Task ActAsync()
    {
        if (_list.SelectedItem is not Entry item || _load == null) return;
        if (item.Decision == null) { SelectSection(Section.Sessions, item.Evidence); return; }
        var token = _load.Token;
        _action.IsEnabled = false;
        try
        {
            await Task.Run(() => _library.Decide(item, token), token);
            if (!token.IsCancellationRequested) { _showDetail = false; Load(); }
        }
        catch (Exception ex) { if (!token.IsCancellationRequested) Status(Error(ex)); }
        finally { _action.IsEnabled = true; }
    }

    private async Task CopyAsync()
    {
        if (_list.SelectedItem is not Entry item || _preview == null) return;
        var token = _preview.Token;
        var messages = _messages;
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) { Status("剪贴板不可用"); return; }
        try
        {
            var content = item.Memory?.Summary ?? await Task.Run(() => ArchiveLibrary.Export(item, messages, false), token);
            token.ThrowIfCancellationRequested();
            await clipboard.SetTextAsync(content);
            if (!token.IsCancellationRequested) Status(item.Memory == null ? "已复制会话" : "已复制摘要");
        }
        catch (Exception) { if (!token.IsCancellationRequested) Status("复制失败，请重试。"); }
    }

    private async Task SaveAsync()
    {
        if (_list.SelectedItem is not Entry item || TopLevel.GetTopLevel(this) is not { } top) return;
        var messages = _messages;
        var token = _preview!.Token;
        try
        {
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出会话", SuggestedFileName = "会话-" + item.Key[..Math.Min(12,item.Key.Length)],
                DefaultExtension = "md", FileTypeChoices = [new("Markdown") { Patterns = ["*.md"] }, new("JSON") { Patterns = ["*.json"] }]
            });
            if (file == null) return;
            using (file)
            {
                token.ThrowIfCancellationRequested();
                var content = await Task.Run(() => ArchiveLibrary.Export(item, messages, file.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)), token);
                token.ThrowIfCancellationRequested();
                await using var stream = await file.OpenWriteAsync();
                if (stream.CanSeek) stream.SetLength(0);
                await using var writer = new StreamWriter(stream);
                await writer.WriteAsync(content);
            }
            if (!token.IsCancellationRequested) Status("已导出会话");
        }
        catch (Exception ex) { if (!token.IsCancellationRequested) Status(Error(ex)); }
    }
}
