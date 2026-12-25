using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Heron.ClientControls.Text;
using OpenMind.MindView;
using OpenMind.MindView.Controls;
using OpenMind.ViewModels;
using System.ComponentModel;

namespace OpenMind.Views;

public partial class OpenMindWorkspace
{
    private MindMapNode? _inspectedTopic;
    private TabControl? _inspectorTabs;
    private ScrollViewer? _styleScroll;
    private ContentControl? _topicExtras;
    private bool _inspectorRefreshQueued;
    private bool _inspectedPreview;
    private MindMapNode[] _inspectorSelection = [];
    private MainWindowViewModel.DocumentTab? _inspectedDocument;
    private readonly List<MindMapNode> _inspectorExpanded = [];
    private Action? _refreshTopicMetadata;
    private RenderAsEdit? _topicNoteEditor;

    private void ConfigureTopicInspector()
    {
        MindMap.TopicInspectorRequested += OpenTopicInspector;
        MindMap.MarqueeFinished += SyncInspectorSelection;
        MindMap.TopicSelectionReaffirmed += SyncInspectorSelection;
        WorkspaceOutlineView.RequestTopicInspector = OpenTopicInspector;
        TopicInspector.Closed += (_, _) => ResetTopicInspector();
        _titleBarLeftAddOn.TopicInspectorRequested += (_, _) => ToggleTopicInspector();
    }

    private void ToggleTopicInspector()
    {
        if (TopicInspector.IsOpen) TopicInspector.Close();
        else OpenTopicInspector(false);
    }

    internal void OpenTopicInspector(bool style)
    {
        if (_viewModel?.SelectedNodes.Count is not > 0) return;
        EndFind();
        TopicInspector.Open();
        RefreshTopicInspector();
        if (_inspectorTabs != null && _viewModel.SelectedNodes.Count == 1)
            _inspectorTabs.SelectedIndex = style && !_viewModel.IsPreview ? 1 : 0;
    }

    private void ResetTopicInspector()
    {
        _topicNoteEditor?.CommitPendingEdit();
        _topicNoteEditor = null;
        RestoreInspectorPath();
        WatchInspectedTopic(null);
        TopicInspector.Content = null;
        TopicInspector.HeaderActions = null;
        _inspectedDocument = null;
        _inspectorTabs = null;
        _styleScroll = null;
        _topicExtras = null;
        _inspectorSelection = [];
        _refreshTopicMetadata = null;
    }

    private void WatchInspectedTopic(MindMapNode? topic)
    {
        if (ReferenceEquals(topic, _inspectedTopic)) return;
        if (_inspectedTopic != null) _inspectedTopic.PropertyChanged -= InspectedTopicChanged;
        _inspectedTopic = topic;
        if (_inspectedTopic != null) _inspectedTopic.PropertyChanged += InspectedTopicChanged;
    }

    private void InspectedTopicChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(MindMapNode.Title) && _viewModel is { } vm) UpdateInspectorHeader(vm);
        if (args.PropertyName == nameof(MindMapNode.Appearance)) ScheduleInspectorRefresh();
    }

    private void SyncInspectorSelection()
    {
        if (MindMap.IsMarqueeSelecting || FindBar.IsVisible) return;
        if (_viewModel?.SelectedNodes.Count is not > 0)
        {
            if (TopicInspector.IsOpen) TopicInspector.Close();
            return;
        }
        if (!TopicInspector.IsOpen) TopicInspector.Open();
        ScheduleInspectorRefresh();
    }

    private void ScheduleInspectorRefresh()
    {
        if (!TopicInspector.IsOpen || _inspectorRefreshQueued) return;
        _inspectorRefreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _inspectorRefreshQueued = false;
            RefreshTopicInspector();
        }, DispatcherPriority.Background);
    }

    private void RefreshTopicInspector()
    {
        if (!TopicInspector.IsOpen || _viewModel is not { } vm) return;
        var selection = vm.SelectedNodes;
        var single = selection.Count == 1 ? selection.First() : null;
        var changed = _inspectedDocument != vm.ActiveDocumentTab || _inspectedPreview != vm.IsPreview
            || _inspectorSelection.Length != selection.Count || !_inspectorSelection.All(selection.Contains);
        var preferStyle = _inspectorTabs?.SelectedItem is TabItem { Header: "样式" };
        WatchInspectedTopic(single);
        UpdateInspectorHeader(vm);
        if (!changed && _inspectorTabs != null)
        {
            if (_styleScroll is { } scroll)
            {
                var offset = scroll.Offset;
                scroll.Content = MindMap.CreateTopicStyleFields();
                Dispatcher.UIThread.Post(() => scroll.Offset = offset, DispatcherPriority.Loaded);
            }
            if (single != null && _topicExtras != null) _topicExtras.Content = TopicExtras(vm, single);
            _refreshTopicMetadata?.Invoke();
            return;
        }
        if (_inspectedDocument == vm.ActiveDocumentTab) _topicNoteEditor?.CommitPendingEdit();
        _topicNoteEditor = null;
        _inspectedDocument = vm.ActiveDocumentTab;
        _inspectedPreview = vm.IsPreview;
        _inspectorSelection = selection.ToArray();
        _inspectorTabs = null;
        _styleScroll = null;
        _topicExtras = null;
        _refreshTopicMetadata = null;
        TopicInspector.HeaderActions = single == null ? null : InspectorButton("定位", () => RevealTopic(single));
        if (selection.Count == 0 || vm.IsPreview && single == null)
        {
            TopicInspector.Content = new TextBlock
            {
                Text = "在画布或大纲中选择一个主题，即可查看详情。", Classes = { "textSecondary" }, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(14)
            };
            return;
        }
        var tabs = new TabControl { Classes = { "workspaceTabs" } };
        if (single != null) tabs.Items.Add(new TabItem { Header = "详情", Content = InspectorScroll(CreateTopicDetails(vm, single)) });
        if (!vm.IsPreview)
        {
            _styleScroll = InspectorScroll(MindMap.CreateTopicStyleFields());
            tabs.Items.Add(new TabItem { Header = "样式", Content = _styleScroll });
        }
        tabs.SelectedIndex = preferStyle && single != null && !vm.IsPreview ? 1 : 0;
        _inspectorTabs = tabs;
        TopicInspector.Content = tabs;
    }

    private void UpdateInspectorHeader(MainWindowViewModel vm)
    {
        TopicInspector.Detail = vm.SelectedNodes.Count switch
        {
            0 => "未选择主题",
            1 when _inspectedTopic is { } node => TopicName(node) + (vm.IsPreview ? " · 只读预览" : ""),
            var count => $"已选 {count} 个主题 · 样式同时应用到所选主题"
        };
    }

    private Control CreateTopicDetails(MainWindowViewModel vm, MindMapNode node)
    {
        var panel = new StackPanel { Spacing = 9 };
        var metadata = new StackPanel { Spacing = 5 };
        panel.Children.Add(metadata);
        _refreshTopicMetadata = () =>
        {
            metadata.Children.Clear();
            var ancestors = vm.TopicAncestors(node);
            var kind = vm.IsRoot(node) ? "中心主题" : node.Layout.Floating ? "独立主题" : $"第 {vm.GetLevel(node)} 层主题";
            metadata.Children.Add(new TextBlock { Classes = { "textMeta" }, Text = $"{kind} · {node.Children.Count(n => !n.Layout.Floating)} 个直接子主题" });
            if (ancestors.Count == 0) return;
            var path = string.Join(" / ", ancestors.Select(TopicName).Append(TopicName(node)));
            var breadcrumb = new TextBlock { Text = path, TextTrimming = TextTrimming.CharacterEllipsis, Classes = { "textSecondary" } };
            ToolTip.SetTip(breadcrumb, path);
            metadata.Children.Add(breadcrumb);
            metadata.Children.Add(InspectorButton("定位到父主题", () => RevealTopic(ancestors[^1])));
        };
        _refreshTopicMetadata();
        panel.Children.Add(InspectorLabel("标题"));
        var title = InspectorTextBox("主题标题", true, vm.IsPreview);
        title.Bind(TextBox.TextProperty, TopicBinding(node, nameof(MindMapNode.Title), vm.IsPreview));
        panel.Children.Add(title);
        var note = new RenderAsEdit { Compact = true, IsReadOnly = vm.IsPreview, MinHeight = 96, MaxHeight = 230 };
        AutomationProperties.SetName(note, "主题备注");
        note.Bind(RenderAsEdit.TextProperty, TopicBinding(node, nameof(MindMapNode.Note), vm.IsPreview));
        _topicNoteEditor = note;
        var noteMode = new Button { Content = "源码", Classes = { "workbenchAction" } };
        noteMode.Click += (_, _) =>
        {
            note.ShowSource = !note.ShowSource;
            noteMode.Content = note.ShowSource ? "渲染" : "源码";
        };
        var noteHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { InspectorLabel("备注"), noteMode } };
        Grid.SetColumn(noteMode, 1);
        panel.Children.Add(noteHeader);
        panel.Children.Add(note);
        var links = new StackPanel { Spacing = 3 };
        panel.Children.Add(links);
        _topicExtras = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = TopicExtras(vm, node) };
        panel.Children.Add(_topicExtras);
        void UpdateLinks()
        {
            links.Children.Clear();
            var items = TopicLinks.Parse(node.Title).Concat(TopicLinks.Parse(node.Note)).DistinctBy(link => link.Address).ToArray();
            links.IsVisible = items.Length > 0;
            if (items.Length == 0) return;
            links.Children.Add(InspectorLabel("链接"));
            foreach (var link in items)
            {
                var button = InspectorButton(link.Label, () => _ = TopicLinkPreview.OpenAsync(links, link.Address, vm.ShowMessage));
                button.Content = new TextBlock { Text = link.Label, TextTrimming = TextTrimming.CharacterEllipsis };
                ToolTip.SetTip(button, link.Address.AbsoluteUri);
                links.Children.Add(button);
            }
        }
        title.LostFocus += (_, _) => UpdateLinks();
        note.PropertyChanged += (_, args) =>
        {
            if (args.Property == IsKeyboardFocusWithinProperty && !note.IsKeyboardFocusWithin) UpdateLinks();
        };

        void TopicTextChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName is nameof(MindMapNode.Title) or nameof(MindMapNode.Note)
                && !title.IsKeyboardFocusWithin && !note.IsKeyboardFocusWithin) UpdateLinks();
        }
        panel.AttachedToVisualTree += (_, _) => node.PropertyChanged += TopicTextChanged;
        panel.DetachedFromVisualTree += (_, _) => node.PropertyChanged -= TopicTextChanged;
        UpdateLinks();
        return panel;
    }

    private Control TopicExtras(MainWindowViewModel vm, MindMapNode node)
    {
        var panel = new StackPanel { Spacing = 6 };
        var style = node.Layout.Style;
        if (!vm.IsPreview)
        {
            panel.Children.Add(InspectorLabel("表情与徽标"));
            panel.Children.Add(InspectorInlineAction("表情 · Win + .", style.Emoji, 32,
                value => vm.StyleSelection(s => s with { Emoji = value }, "修改主题表情")));
            panel.Children.Add(InspectorInlineAction("徽标 · 例如 P1", style.Badge, TopicStyle.MaxBadgeLength,
                value => vm.StyleSelection(s => s with { Badge = value }, "修改主题徽标")));
        }
        if (style.Picture == null && vm.IsPreview) return panel;
        panel.Children.Add(InspectorLabel("图片"));
        if (style.Picture is { } data && TopicPictures.Preview(data, style.Visual) is { } preview)
        {
            preview.HorizontalAlignment = HorizontalAlignment.Left;
            panel.Children.Add(preview);
        }
        var actions = new WrapPanel { ItemSpacing = 5 };
        if (!vm.IsPreview)
            actions.Children.Add(InspectorButton(style.Picture == null ? "插入图片" : "更换图片", () => _ = MindMap.ChoosePictureAsync()));
        if (style.Picture != null)
        {
            actions.Children.Add(InspectorButton("保存原图", () => _ = MindMap.SavePictureAsync(style)));
            if (!vm.IsPreview) actions.Children.Add(InspectorButton("移除图片", () => vm.StyleSelection(s => s.WithPicture(null), "移除图片")));
        }
        panel.Children.Add(actions);
        return panel;
    }

    private void RevealTopic(MindMapNode node)
    {
        if (_viewModel is not { } vm) return;
        foreach (var ancestor in vm.TopicAncestors(node).Where(n => n.IsCollapsed).Reverse())
        {
            _inspectorExpanded.Add(ancestor);
            ancestor.ExpandForFind(true);
        }
        vm.SelectNodes([node]);
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(vm.SelectedNode, node)) return;
            var bounds = MindMap.ViewportBounds;
            var margin = Math.Min(bounds.Width * .4, TopicInspector.PaneWidth / Math.Max(1, MindMap.Bounds.Width) * bounds.Width / 2);
            MindMap.CenterViewportAt(new Point(node.X + node.ArrangedSize.Width / 2 + margin, node.Y + node.ArrangedSize.Height / 2));
        }, DispatcherPriority.Loaded);
    }

    private void RestoreInspectorPath()
    {
        for (var i = _inspectorExpanded.Count - 1; i >= 0; i--) _inspectorExpanded[i].ExpandForFind(false);
        _inspectorExpanded.Clear();
    }

    private static string TopicName(MindMapNode node) => string.IsNullOrWhiteSpace(node.Title) ? "未命名主题" : node.Title.Replace('\r', ' ').Replace('\n', ' ');
    private static TextBlock InspectorLabel(string text) => new() { Text = text, Classes = { "textFieldLabel" } };
    private static Binding TopicBinding(MindMapNode node, string field, bool readOnly) => new(field)
    {
        Source = node, Mode = readOnly ? BindingMode.OneWay : BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
    };
    private static TextBox InspectorTextBox(string name, bool multiline, bool readOnly)
    {
        var input = new TextBox { PlaceholderText = name, AcceptsReturn = multiline, IsReadOnly = readOnly,
            TextWrapping = TextWrapping.Wrap, MinWidth = 0, Classes = { "workbenchField" } };
        AutomationProperties.SetName(input, name);
        return input;
    }
    private static Control InspectorInlineAction(string name, string? current, int maxLength, Action<string?> update)
    {
        var input = InspectorTextBox(name, false, false);
        input.MaxLength = maxLength;
        input.Text = current;
        var button = InspectorButton("应用", () => update(input.Text?.Trim() is { Length: > 0 } value ? value : null));
        Grid.SetColumn(button, 1);
        return new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 5, Children = { input, button } };
    }
    private static Button InspectorButton(string text, Action click)
    {
        var button = new Button { Content = text, Classes = { "contentButton", "buttonSecondary", "buttonSmall" } };
        AutomationProperties.SetName(button, text);
        button.Click += (_, _) => click();
        return button;
    }

    private static ScrollViewer InspectorScroll(Control content) => new()
    {
        Content = content, Padding = new Thickness(12, 9, 12, 12), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
}
