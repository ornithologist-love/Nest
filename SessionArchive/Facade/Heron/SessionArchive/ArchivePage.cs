using FluentIcons.Avalonia;
using Avalonia.Automation;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Heron.ClientControls.Buttons;
using Heron.ClientControls.Dialogs;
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
    private sealed record FilterChoice(string? Source, string Label)
    {
        public override string ToString() => Label;
    }
    private readonly ArchiveLibrary _library;
    private readonly ComboBox _workspace = new() { HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0,0,0,8), IsVisible = false };
    private readonly IconButton _copy = ActionButton(Tr("archive.copy"), Icon.Copy);
    private readonly TextBlock _history = Line("", 12, "FgSecondaryBrush");
    private readonly TextBox _search = new() { PlaceholderText = Tr("archive.search.titleWorkspace"), MinWidth = 0 };
    private readonly ComboBox _scene = new() { ItemsSource = new[] { Tr("archive.scene.coding"), Tr("archive.scene.working"), Tr("archive.scene.chat"), Tr("archive.scene.history"), Tr("archive.scene.edits") }, SelectedIndex = 0,
        IsVisible = false, Margin = new Thickness(0, 0, 0, 5), MinHeight = 28, FontSize = 12 };
    private string MemoryScene => _scene.SelectedIndex switch { 1 => "working", 2 => "chat", _ => "coding" };
    private string? HistoryMode => _scene.SelectedIndex switch { 3 => "summary", 4 => "edits", _ => null };
    private readonly IconButton _receiptSearch = ActionButton(Tr("archive.receipt.search"), Icon.Note);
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
    private readonly IconButton _collect = ActionButton(Tr("archive.collect"), Icon.Archive, primary: true);
    private readonly StackPanel _bundleActions = new() { Orientation = Orientation.Horizontal };
    private readonly Grid _toolbar;
    private readonly TextBlock _summary = Line("", 12, "FgSecondaryBrush");
    private readonly CheckBox _full = new() { Content = Tr("archive.search.body"), MinWidth = 0 };
    private readonly CheckBox _tasks = new() { Content = Tr("archive.filter.automation"), MinWidth = 0 };
    private readonly IconButton _export = ActionButton(Tr("archive.export"), Icon.ArrowDownload);
    private readonly IconButton _attach = ActionButton(Tr("archive.attach"), Icon.Attach, primary: true);
    private readonly bool _pickerMode;
    private readonly IconButton _action = ActionButton("", Icon.ClipboardCheckmark);
    private readonly IconButton _back = ActionButton(Tr("archive.back"), Icon.ArrowLeft);
    private readonly RenderAsEdit _transcript = new() { IsReadOnly = true, Compact = true, IsVisible = false };
    private readonly ListBox _body = new() { IsVisible = false, BorderThickness = new Thickness(0), Background = Brushes.Transparent };
    private readonly Button[] _tabs = [SectionTab(Tr("archive.tab.sessions"), Icon.Chat), SectionTab(Tr("archive.tab.memory"), Icon.Note)];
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
    private CancellationTokenSource? _load, _preview, _find, _collection, _transfer;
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
        var reload = ActionButton("", Icon.ArrowClockwise, iconOnlyLabel: Tr("archive.refresh"));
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
            var close = ActionButton(Tr("archive.cancel"), Icon.Dismiss);
            close.Click += (_, _) => cancel();
            tabs.Children.Add(close);
        }
        _collect.IsVisible = !_pickerMode;
        _collect.MinWidth = 120;
        _collect.Margin = new Thickness(0, 0, 7, 0);
        ToolTip.SetTip(_collect, Tr("archive.collect.tip"));
        _collect.Click += async (_, _) => await CollectAsync();
        var exportAll = ActionButton(Tr("archive.bundle.export"), Icon.ArrowDownload);
        var import = ActionButton(Tr("archive.bundle.import"), Icon.ArrowUpload);
        ToolTip.SetTip(exportAll, Tr("archive.bundle.export.tip"));
        ToolTip.SetTip(import, Tr("archive.bundle.import.tip"));
        exportAll.Click += async (_, _) => await TransferAsync(exportAll, importing: false);
        import.Click += async (_, _) => await TransferAsync(import, importing: true);
        _bundleActions.Children.Add(exportAll);
        _bundleActions.Children.Add(import);
        _bundleActions.Bind(IsVisibleProperty, _collect.GetObservable(IsVisibleProperty));
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Children = { _bundleActions, reload } };
        var tabScroll = new ScrollViewer { Content = tabs, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        _toolbar = GridOf("Auto,*,Auto", "Auto,Auto", (_collect,0,0), (tabScroll,1,0), (tools,2,0));
        _toolbar.SizeChanged += (_, e) =>
        {
            var narrow = !_pickerMode && e.NewSize.Width < SinglePaneWidth;
            Grid.SetRow(tabScroll, narrow ? 1 : 0);
            Grid.SetColumn(tabScroll, narrow ? 0 : 1);
            Grid.SetColumnSpan(tabScroll, narrow ? 3 : 1);
        };
        _toolbar.Margin = new Thickness(8,0,6,0);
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
            var title = ArchiveLibrary.DisplayClean(e.Title);
            var label = Line(title, 13, "FgPrimaryBrush", FontWeight.Medium);
            ToolTip.SetTip(label, title);
            var icon = EntryIcon(e);
            icon.VerticalAlignment = VerticalAlignment.Center;
            var text = new StackPanel { Spacing = 1, Margin = new Thickness(8,0,0,0),
                Children = { label, Line(DisplayCaption(e), 11, "FgMetaBrush") } };
            return GridOf("Auto,*", "Auto", (icon,0,0), (text,1,0));
        });
        _body.ItemTemplate = new FuncDataTemplate<Message>((m, _) =>
        {
            if (m is null) return null;
            var text = new SelectableTextBlock { Text = ArchiveLibrary.DisplayClean(m.Text), TextWrapping = TextWrapping.Wrap, FontSize = 13,
                LineHeight = 21, Margin = new Thickness(0, 4, 0, 8) };
            text.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("FgDefaultBrush"));
            return new StackPanel { Children = {
                Line(ArchiveLibrary.DisplayLabel(m.Role), 12, m.Role == "user" ? "FgLinkBrush" : "FgSecondaryBrush", FontWeight.SemiBold), text } };
        });
        foreach (var list in new[] { _body, _list })
        {
            list.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
            list.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        }
        _search.CornerRadius = _filter.CornerRadius = _workspace.CornerRadius = new CornerRadius(0);
        _search.MinHeight = _filter.MinHeight = _workspace.MinHeight = 28;
        _search.FontSize = _filter.FontSize = _workspace.FontSize = _full.FontSize = _tasks.FontSize = 12;
        AutomationProperties.SetName(_search, Tr("archive.search.name"));
        AutomationProperties.SetName(_filter, Tr("archive.filter.name"));
        AutomationProperties.SetName(_workspace, Tr("archive.workspace.name"));
        _count.Margin = new Thickness(8, 0, 0, 0);
        var options = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center, Children = { _full, _tasks } };
        ToolTip.SetTip(_full, Tr("archive.search.body.tip"));
        var filterBody = GridOf("*,Auto,Auto,Auto", "Auto,Auto,Auto", (_search,0,0), (_filter,1,0),
            (options,2,0), (_count,3,0));
        filterBody.Margin = new Thickness(8,6,8,4);
        var scope = new StackPanel { Children = { _scene, _workspace, _receiptNotice } };
        filterBody.Children.Add(scope);
        Grid.SetColumnSpan(scope, 4);
        AutomationProperties.SetName(_scene, Tr("archive.scene.name"));
        void LayoutFilters(double width)
        {
            var inline = width >= 490;
            _filter.Width = inline ? 140 : double.NaN;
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
            confirm(new ClientConversationAttachment((title.Length == 0 ? Tr("archive.attach.fallback") : title) + ".md",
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
        Avalonia.Automation.AutomationProperties.SetName(_transcript, Tr("archive.transcript.name"));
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
        AutomationProperties.SetName(_divider, Tr("archive.divider.name"));
        _split.Children.Add(_left);
        _split.Children.Add(_divider);
        _divider.ZIndex = 2;
        _split.Children.Add(_right);
        _right.Bind(BackgroundProperty, new DynamicResourceExtension("BgSurfaceBrush"));
        var layout = GridOf("*","Auto,*,Auto", (Rule(_toolbar,new Thickness(0,0,0,1)),0,0), (_split,0,1), (statusBar,0,2));
        Content = layout;
        if (!_pickerMode)
        {
            var audit = SectionTab(Tr("archive.tab.audit"), Icon.ChartMultiple);
            var settings = SectionTab(Tr("archive.tab.settings"), Icon.Settings);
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
            _search.PlaceholderText = _full.IsChecked == true ? Tr("archive.search.titleBodyWorkspace") : Tr("archive.search.titleWorkspace");
            if (!_loading) Filter();
        };
        _tasks.IsCheckedChanged += (_, _) => { if (!_loading && _section == Section.Sessions) Filter(); };
        _typing.Tick += (_, _) => { _typing.Stop(); if (!_loading) Filter(); };
        _copy.Click += async (_, _) => await CopyAsync();
        _export.Click += async (_, _) => await SaveAsync();
        _action.Click += (_, _) => OpenEvidence();
        _back.Click += (_, _) => { _showDetail = false; _list.SelectedIndex = -1; LayoutPanels(); };
        SizeChanged += (_, _) => LayoutPanels();
        AttachedToVisualTree += (_, _) => { if (_split.IsVisible && _transfer == null) Load(); };
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (!_split.IsVisible || _transfer != null || e.Key != Key.F || e.KeyModifiers != KeyModifiers.Control) return;
            if (_singlePane == true && _showDetail)
            {
                _showDetail = false;
                LayoutPanels();
            }
            _search.Focus();
            _search.SelectAll();
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        ToolTip.SetTip(_search, Tr("archive.search.tip"));
        if (_pickerMode) Loaded += (_, _) => _search.Focus();
        DetachedFromVisualTree += (_, _) =>
        {
            _typing.Stop();
            _transfer?.Cancel();
            Stop(ref _load); Stop(ref _preview); Stop(ref _find); Stop(ref _collection);
            ClearPreviewBody();
            _messages = [];
            _collect.Text = Tr("archive.collect");
            _collect.IsEnabled = true;
            _bundleActions.IsEnabled = true;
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
        MemoryQueryException query => QueryError(query),
        SqliteException => Tr("archive.error.sqlite"),
        UnauthorizedAccessException => Tr("archive.error.denied"),
        IOException => Tr("archive.error.io"),
        _ => Tr("archive.error.generic")
    };

    private void Summary(string text, string details = "")
    {
        _summary.Text = text;
        _summary.IsVisible = text.Length > 0 && (_section == Section.Sessions || _collection != null);
        ToolTip.SetTip(_summary, string.IsNullOrEmpty(details) ? text : text + Environment.NewLine + details);
    }

    private async Task CollectAsync()
    {
        if (_transfer != null) return;
        if (_collection != null)
        {
            _collection.Cancel();
            _collect.IsEnabled = false;
            Summary(Tr("archive.collect.cancelling"));
            return;
        }
        var source = _collection = new CancellationTokenSource();
        _bundleActions.IsEnabled = false;
        var token = source.Token;
        _collect.Text = Tr("archive.collect.cancel");
        Summary(Tr("archive.collect.scanning"));
        var progress = new Progress<int>(n =>
        {
            if (_collection == source && !token.IsCancellationRequested) Summary(Tr("archive.collect.progress", n));
        });
        try
        {
            var report = await Task.Run(() => _library.Collect(token, progress));
            if (_collection != source) return;
            _sessions = null;
            Stop(ref _collection);
            Summary(report.Status switch
            {
                "cancelled" => Tr("archive.collect.cancelled"), "failed" => Tr("archive.collect.failed"),
                _ => Tr("archive.collect.result", report.Saved, report.Unchanged, report.Failed)
            });
            if (_section == Section.Sessions) Load(_list.SelectedItem is Entry e && ArchiveLibrary.Digest(e.Key) ? e.Key : null);
        }
        catch (Exception ex)
        {
            if (_collection != source) return;
            Stop(ref _collection);
            Summary(ex is IOException ? Tr("archive.collect.writeFailed") : Error(ex));
        }
        finally
        {
            if (_collection == null)
            {
                _collect.IsEnabled = true;
                _bundleActions.IsEnabled = true;
                _collect.IsVisible = _section == Section.Sessions;
                _collect.Text = Tr("archive.collect");
            }
        }
    }

    private async Task TransferAsync(IconButton action, bool importing)
    {
        if (_transfer != null || _collection != null || TopLevel.GetTopLevel(this) is not Window owner) return;
        using var source = _transfer = new CancellationTokenSource();
        var token = source.Token;
        _toolbar.IsEnabled = _split.IsEnabled = false;
        var refresh = false;
        try
        {
            var type = new FilePickerFileType(Tr("archive.bundle.type")) { Patterns = ["*.ksfarchive"] };
            using var file = importing
                ? (await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = Tr("archive.bundle.import"), AllowMultiple = false, FileTypeFilter = [type]
                })).FirstOrDefault()
                : await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = Tr("archive.bundle.export"), FileTypeChoices = [type], DefaultExtension = "ksfarchive",
                    SuggestedFileName = $"session-archive-{DateTime.Now:yyyyMMdd-HHmmss}.ksfarchive", ShowOverwritePrompt = true
                });
            if (file == null || token.IsCancellationRequested) return;
            if (file.TryGetLocalPath() is not { } path) { Summary(Tr("archive.bundle.localFile")); return; }
            if (importing)
            {
                var dialog = new ConfirmDialog(Tr("archive.bundle.import"), Tr("archive.bundle.confirm", file.Name),
                    Tr("archive.bundle.accept"), isDanger: true, cancelText: Tr("archive.cancel"))
                    { Width = 500, Height = double.NaN, SizeToContent = SizeToContent.Height, ShowInTaskbar = false };
                await dialog.ShowDialog(owner);
                if (!dialog.Result || token.IsCancellationRequested) return;
                refresh = true;
                _typing.Stop();
                Stop(ref _load); Stop(ref _preview); Stop(ref _find);
            }

            action.IsLoading = true;
            Summary(importing ? Tr("archive.bundle.importing") : Tr("archive.bundle.exporting"));
            var result = await Task.Run(() => importing
                ? _library.ImportBundle(path, token)
                : _library.ExportBundle(path, token), token);
            if (token.IsCancellationRequested) return;
            var summary = importing
                ? Tr("archive.bundle.imported", result.Sessions, result.Versions, result.MemoryFiles)
                : Tr("archive.bundle.exported", result.Sessions, result.Versions, result.MemoryFiles);
            if (result.Incomplete > 0) summary = Tr("archive.bundle.incomplete", result.Incomplete) + " · " + summary;
            Summary(summary, path);
            if (importing) _search.Text = "";
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                Summary(importing ? Tr("archive.bundle.importFailed", ex.Message) : Tr("archive.bundle.exportFailed", ex.Message));
        }
        finally
        {
            _transfer = null;
            action.IsLoading = false;
            _toolbar.IsEnabled = _split.IsEnabled = true;
            if ((refresh || token.IsCancellationRequested) && this.IsAttachedToVisualTree())
                Load(preserveSummary: !token.IsCancellationRequested);
        }
    }

    private async void Load(string? select = null, bool reuseSessions = false, bool preserveSummary = false)
    {
        _typing.Stop();
        Stop(ref _load); Stop(ref _preview); Stop(ref _find);
        var token = (_load = new()).Token;
        var section = _section;
        _loading = true;
        _all = []; _list.ItemsSource = null; _count.Text = _emptyList.Text = Tr("archive.loading"); _emptyList.IsVisible = true;
        for (int i = 0; i < _tabs.Length; ++i) _tabs[i].Classes.Set("selected", i == (int)section);
        var lastRoot = (_workspace.SelectedItem as WorkspaceChoice)?.Root;
        var lastFilter = select != null ? (_filter.SelectedItem as FilterChoice)?.Source : null;
        _filter.IsEnabled = _workspace.IsEnabled = _scene.IsEnabled = false;
        _workspace.IsVisible = _scene.IsVisible = section == Section.Cards;
        _receiptNotice.IsVisible = false;
        if (section != Section.Cards) { _receiptSource = null; _receiptRoot = null; _receiptScene = null; }
        var scene = MemoryScene;
        _full.IsVisible = _tasks.IsVisible = section == Section.Sessions;
        _collect.IsVisible = !_pickerMode && (section == Section.Sessions || _collection != null);
        if (_collection == null && section != Section.Sessions) Summary("");
        _search.PlaceholderText = section == Section.Sessions && _full.IsChecked != true ? Tr("archive.search.titleWorkspace") : Tr("archive.search.titleBodyWorkspace");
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
                if (_collection == null && _transfer == null && !preserveSummary) Summary(snapshot.Summary, snapshot.Details);
            }
            _all = snapshot.Entries;
            _skipped = snapshot.Skipped;
            var kinds = new List<FilterChoice> { new(null, section == Section.Sessions ? Tr("archive.filter.allSources") : Tr("archive.filter.allTypes")) };
            foreach (var source in _all.Select(e => e.Source).Distinct().Order())
                kinds.Add(new(source, DisplaySource(source)));
            _filter.ItemsSource = kinds;
            _filter.SelectedIndex = Math.Max(0, kinds.FindIndex(k => k.Source == lastFilter));
            if (section == Section.Cards)
            {
                var workspaces = new List<WorkspaceChoice> { new(null, Tr("archive.workspace.all")) };
                foreach (var group in _all.GroupBy(e => e.Memory!.Root).OrderByDescending(g => g.Count()).ThenBy(g => g.Key))
                {
                    var root = group.Key;
                    var label = root.Length == 0 ? Tr("archive.workspace.uncategorized") : root;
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
            _loading = false; _scene.IsEnabled = true; _count.Text = _emptyList.Text = Tr("archive.load.failed"); Status(Error(ex));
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
        var selectedSource = (_filter.SelectedItem as FilterChoice)?.Source;
        var rows = _all.Where(e => (_filter.SelectedIndex <= 0 || e.Source == selectedSource)
            && (root == null || e.Memory?.Root == root)
            && (!e.Automation || _tasks.IsChecked == true || e.Key == select)).ToList();
        var skipped = _skipped;
        var receiptText = query.Length == 0 && root != null && root == _receiptRoot && _receiptSource != null
            ? Tr("archive.receipt.prompt") : "";
        var receiptDetails = "";
        _receiptNotice.IsVisible = false;
        if (query.Length > 0)
        {
            var fullText = _section == Section.Sessions && _full.IsChecked == true;
            _count.Text = Tr("archive.searching");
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
                if (!token.IsCancellationRequested) { _list.ItemsSource = null; _emptyList.IsVisible = true; _emptyList.Text = ex is MemoryQueryException ? QueryError(ex) : Error(ex);
                    _count.Text = Tr("archive.search.failed"); ToolTip.SetTip(_count, _emptyList.Text); }
                return;
            }
        }
        _count.Text = skipped > 0 ? Tr("archive.count.skipped", rows.Count, skipped) : Tr("archive.count", rows.Count);
        ToolTip.SetTip(_count, null);
        _receiptNotice.Text = receiptText;
        _receiptNotice.IsVisible = receiptText.Length > 0;
        ToolTip.SetTip(_receiptNotice, receiptDetails.Length == 0 ? null : receiptDetails);
        _emptyList.Text = query.Length > 0 ? Tr("archive.empty.noMatch") : _section switch
        {
            Section.Cards when MemoryScene == "chat" => Tr("archive.empty.chat"),
            Section.Cards => Tr("archive.empty.memory"), _ => Tr("archive.empty.sessions")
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
            _title.Text = Tr("archive.source.missing");
            Status(Tr("archive.source.moved"));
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
            _title.Text = _loading ? Tr("archive.reading") : _list.ItemCount > 0 ? Tr("archive.select") : Tr("archive.empty.filtered");
            _path.Text = "";
            Status("");
            return;
        }
        _showDetail = true; LayoutPanels();
        var token = (_preview = new()).Token;
        _title.Text = ArchiveLibrary.DisplayClean(item.Title);
        _path.Text = string.Join("  ·  ", new[] { DisplaySource(item.Source), DisplayWorkspace(item.Workspace),
            item.Time == default ? "" : item.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm", Catalog.FormatCulture) }.Where(x => x.Length > 0));
        ToolTip.SetTip(_title, _title.Text);
        ToolTip.SetTip(_path, item.Memory?.Root is {Length: > 0} root ? root : _path.Text);
        if (item.Memory is { } card)
        {
            _history.Text = string.Join(" · ", new[] { card.Provider, card.Kind == "chat" ? "" :
                card.Branch.Length == 0 ? Tr("archive.branch.unknown") : Tr("archive.branch.recorded", card.Branch) }.Where(x => x.Length > 0));
            _history.IsVisible = _history.Text.Length > 0;
            ToolTip.SetTip(_history, _history.Text);
        }
        Status(Tr("archive.reading"));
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
                messages = messages.Select(m => m with { Text = ArchiveLibrary.DisplayClean(m.Text) }).ToList();
                if (item.Evolution is { } evolution) messages.Add(new("assistant", Tr("archive.evolution.heading", ArchiveLibrary.DisplayClean(evolution))));
                if (item.Edits is { } edits) messages.Add(new("assistant", Tr("archive.edits.heading", ArchiveLibrary.DisplayClean(edits))));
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
            _copy.Text = item.Memory == null ? Tr("archive.copy.markdown") : Tr("archive.copy.summary");
            _action.IsVisible = !_pickerMode && !string.IsNullOrEmpty(item.Evidence);
            _action.Text = Tr("archive.viewSource");
            Status(messages.Count == 0 ? Tr("archive.empty.body") : "");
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
                { _history.Text = Tr("archive.receipt.failed"); _history.IsVisible = true; ToolTip.SetTip(_history, QueryError(error)); }
            }
        }
        catch (Exception ex) { if (!token.IsCancellationRequested) Status(Error(ex)); }
    }

    private void OpenEvidence()
    {
        if (_list.SelectedItem is not Entry item || string.IsNullOrEmpty(item.Evidence)) return;
        SelectSection(Section.Sessions, item.Evidence);
    }

    private async Task CopyAsync()
    {
        if (_list.SelectedItem is not Entry item || _preview == null) return;
        var token = _preview.Token;
        var messages = _messages;
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) { Status(Tr("archive.clipboard.unavailable")); return; }
        try
        {
            var content = item.Memory?.Summary is { } summary ? ArchiveLibrary.DisplayClean(summary)
                : await Task.Run(() => ArchiveLibrary.Export(item, messages, false), token);
            token.ThrowIfCancellationRequested();
            await clipboard.SetTextAsync(content);
            if (!token.IsCancellationRequested) Status(item.Memory == null ? Tr("archive.copied.session") : Tr("archive.copied.summary"));
        }
        catch (Exception) { if (!token.IsCancellationRequested) Status(Tr("archive.copy.failed")); }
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
                Title = Tr("archive.export.title"), SuggestedFileName = Tr("archive.export.fileName", item.Key[..Math.Min(12,item.Key.Length)]),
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
            if (!token.IsCancellationRequested) Status(Tr("archive.exported"));
        }
        catch (Exception ex) { if (!token.IsCancellationRequested) Status(Error(ex)); }
    }
}
