using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Heron.ClientControls.Text;
using FluentIcons.Avalonia;
using FluentIcons.Common;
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
    private ContentControl? _topicReferences;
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
        MindMap.ReferenceOpened += OpenReferenceAsync;
        MindMap.ReferenceEditorRequested += node => { _viewModel?.SelectNodes([node]); OpenTopicInspector(false); };
        MindMap.MarqueeFinished += SyncInspectorSelection;
        MindMap.TopicSelectionReaffirmed += SyncInspectorSelection;
        WorkspaceOutlineView.RequestTopicInspector = OpenTopicInspector;
        TopicInspector.TemplateApplied += (_, e) =>
        {
            if (e.NameScope.Find<Button>("PART_Close") is not { } close) return;
            close.Classes.Remove("contentButton");
            close.Classes.Remove("buttonQuiet");
            close.Classes.Remove("buttonSmall");
            close.Classes.Add("workbenchAction");
            close.Classes.Add("inspectorAction");
            close.Classes.Add("inspectorIcon");
            close.Content = new FluentIcon { Icon = Icon.Dismiss, IconSize = IconSize.Size16, IsHitTestVisible = false };
            ToolTip.SetTip(close, Tr("inspector.close"));
        };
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
        _topicReferences = null;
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
        if (args.PropertyName == nameof(MindMapNode.References) && _topicReferences != null && _viewModel is { } model && _inspectedTopic is { } topic)
            _topicReferences.Content = ReferenceFields(model, topic);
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
        var preferStyle = _inspectorTabs?.SelectedItem is TabItem { Tag: "style" };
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
        _topicReferences = null;
        _refreshTopicMetadata = null;
        TopicInspector.HeaderActions = single == null ? null : InspectorButton(Tr("inspector.locate"), () => RevealTopic(single), Icon.MyLocation, iconOnly: true);
        if (selection.Count == 0 || vm.IsPreview && single == null)
        {
            TopicInspector.Content = new TextBlock
            {
                Text = Tr("inspector.empty"), Classes = { "textSecondary" }, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(14)
            };
            return;
        }
        var tabs = new TabControl { Classes = { "workspaceTabs" } };
        if (single != null) tabs.Items.Add(new TabItem { Header = Tr("inspector.details"), Content = InspectorScroll(CreateTopicDetails(vm, single)) });
        if (!vm.IsPreview)
        {
            _styleScroll = InspectorScroll(MindMap.CreateTopicStyleFields());
            tabs.Items.Add(new TabItem { Header = Tr("inspector.style"), Tag = "style", Content = _styleScroll });
        }
        tabs.SelectedIndex = preferStyle && single != null && !vm.IsPreview ? 1 : 0;
        _inspectorTabs = tabs;
        TopicInspector.Content = tabs;
    }

    private void UpdateInspectorHeader(MainWindowViewModel vm)
    {
        TopicInspector.Detail = vm.SelectedNodes.Count switch
        {
            0 => Tr("inspector.none"),
            1 when _inspectedTopic is { } node => TopicName(node) + (vm.IsPreview ? Tr("inspector.previewSuffix") : ""),
            var count => Tr("inspector.multi", count)
        };
    }

    private Control CreateTopicDetails(MainWindowViewModel vm, MindMapNode node)
    {
        var panel = new StackPanel { Spacing = 10 };
        var metadata = new StackPanel { Spacing = 4 };
        panel.Children.Add(new Border { Classes = { "inspectorMetaCard" }, Child = metadata });
        _refreshTopicMetadata = () =>
        {
            metadata.Children.Clear();
            var ancestors = vm.TopicAncestors(node);
            var kind = vm.IsRoot(node) ? Tr("defaults.center") : node.Layout.Floating ? Tr("topic.floating") : Tr("topic.level", vm.GetLevel(node));
            metadata.Children.Add(new TextBlock { Classes = { "textMeta" }, FontSize = 11, Text = Tr("inspector.meta", kind, node.Children.Count(n => !n.Layout.Floating)) });
            if (ancestors.Count == 0) return;
            var path = string.Join(" / ", ancestors.Select(TopicName).Append(TopicName(node)));
            var breadcrumb = new TextBlock { Text = path, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis, Classes = { "textSecondary" } };
            ToolTip.SetTip(breadcrumb, path);
            var locate = InspectorButton(Tr("inspector.parent"), () => RevealTopic(ancestors[^1]), Icon.ArrowUp, iconOnly: true);
            Grid.SetColumn(locate, 1);
            breadcrumb.VerticalAlignment = VerticalAlignment.Center;
            metadata.Children.Add(new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 6, Children = { breadcrumb, locate } });
        };
        _refreshTopicMetadata();

        var titleSection = new StackPanel { Spacing = 5 };
        titleSection.Children.Add(InspectorLabel(Tr("inspector.title")));
        var title = InspectorTextBox(Tr("inspector.topicTitle"), true, vm.IsPreview);
        title.Bind(TextBox.TextProperty, TopicBinding(node, nameof(MindMapNode.Title), vm.IsPreview));
        titleSection.Children.Add(title);
        panel.Children.Add(titleSection);

        var noteSection = new StackPanel { Spacing = 5 };
        var note = new RenderAsEdit { Compact = true, IsReadOnly = vm.IsPreview, MinHeight = 104, MaxHeight = 260 };
        AutomationProperties.SetName(note, Tr("inspector.topicNote"));
        note.Bind(RenderAsEdit.TextProperty, TopicBinding(node, nameof(MindMapNode.Note), vm.IsPreview));
        _topicNoteEditor = note;
        var notePlaceholder = new TextBlock
        {
            Text = vm.IsPreview ? Tr("inspector.noNote") : Tr("inspector.notePlaceholder"),
            FontSize = 12,
            Margin = new Thickness(9, 7, 9, 0),
            IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Top,
            [!TextBlock.ForegroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("FgDisabledBrush")
        };
        void UpdateNotePlaceholder() => notePlaceholder.IsVisible = string.IsNullOrEmpty(node.Note) && !note.IsKeyboardFocusWithin;
        UpdateNotePlaceholder();
        note.StateChanged += UpdateNotePlaceholder;

        var modeGlyph = new FluentIcon { Icon = Icon.Code, IconSize = IconSize.Size16, Width = 14, Height = 14, FontSize = 14, IsHitTestVisible = false };
        var modeText = new TextBlock { Text = Tr("markdown.source"), VerticalAlignment = VerticalAlignment.Center };
        var noteMode = new Button
        {
            Classes = { "workbenchAction", "inspectorAction", "inspectorSubtleToggle" },
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { modeGlyph, modeText } }
        };
        AutomationProperties.SetName(noteMode, Tr("markdown.source"));
        ToolTip.SetTip(noteMode, Tr("inspector.toggleNoteMode"));
        noteMode.Click += (_, _) =>
        {
            note.ShowSource = !note.ShowSource;
            modeGlyph.Icon = note.ShowSource ? Icon.Eye : Icon.Code;
            modeText.Text = note.ShowSource ? Tr("markdown.render") : Tr("markdown.source");
            AutomationProperties.SetName(noteMode, modeText.Text);
        };
        var noteLabel = InspectorLabel(Tr("defaults.note"));
        noteLabel.VerticalAlignment = VerticalAlignment.Center;
        var noteHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { noteLabel, noteMode } };
        Grid.SetColumn(noteMode, 1);
        noteSection.Children.Add(noteHeader);
        noteSection.Children.Add(new Border
        {
            Classes = { "inspectorNoteHost" },
            Child = new Grid { Children = { note, notePlaceholder } }
        });
        panel.Children.Add(noteSection);

        var links = new StackPanel { Spacing = 4 };
        panel.Children.Add(links);
        panel.Children.Add(InspectorDivider());
        _topicReferences = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = ReferenceFields(vm, node) };
        panel.Children.Add(_topicReferences);
        panel.Children.Add(InspectorDivider());
        _topicExtras = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = TopicExtras(vm, node) };
        panel.Children.Add(_topicExtras);
        void UpdateLinks()
        {
            links.Children.Clear();
            var items = TopicLinks.Parse(node.Title).Concat(TopicLinks.Parse(node.Note)).DistinctBy(link => link.Address).ToArray();
            links.IsVisible = items.Length > 0;
            if (items.Length == 0) return;
            links.Children.Add(InspectorLabel(Tr("inspector.links")));
            foreach (var link in items)
            {
                var button = InspectorButton(link.Label, () => _ = TopicLinkPreview.OpenAsync(links, link.Address, vm.ShowMessage), Icon.Open, outline: true);
                button.HorizontalAlignment = HorizontalAlignment.Stretch;
                button.HorizontalContentAlignment = HorizontalAlignment.Left;
                ToolTip.SetTip(button, link.Address.AbsoluteUri);
                links.Children.Add(button);
            }
        }
        title.LostFocus += (_, _) => UpdateLinks();
        note.PropertyChanged += (_, args) =>
        {
            if (args.Property == IsKeyboardFocusWithinProperty)
            {
                UpdateNotePlaceholder();
                if (!note.IsKeyboardFocusWithin) UpdateLinks();
            }
        };

        void TopicTextChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(MindMapNode.Note)) UpdateNotePlaceholder();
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
        var panel = new StackPanel { Spacing = 8 };
        var style = node.Layout.Style;
        if (!vm.IsPreview)
        {
            var markerSection = new StackPanel { Spacing = 6 };
            markerSection.Children.Add(InspectorLabel(Tr("inspector.emojiBadge")));
            markerSection.Children.Add(InspectorInlineAction(Tr("inspector.emojiHint"), style.Emoji, 32,
                value => vm.StyleSelection(s => s with { Emoji = value }, Tr("history.topicEmoji"))));
            markerSection.Children.Add(InspectorInlineAction(Tr("inspector.badgeHint"), style.Badge, TopicStyle.MaxBadgeLength,
                value => vm.StyleSelection(s => s with { Badge = value }, Tr("history.topicBadge"))));
            panel.Children.Add(markerSection);
        }
        if (style.Picture == null && vm.IsPreview) return panel;
        var pictureSection = new StackPanel { Spacing = 6 };
        pictureSection.Children.Add(InspectorLabel(Tr("topic.picture")));
        if (style.Picture is { } data && TopicPictures.Preview(data, style.Visual) is { } preview)
        {
            pictureSection.Children.Add(new Border { Classes = { "inspectorPictureFrame" }, Child = preview });
        }
        var actions = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
        if (!vm.IsPreview)
            actions.Children.Add(InspectorButton(style.Picture == null ? Tr("image.insert") : Tr("image.replace"), () => _ = MindMap.ChoosePictureAsync(), Icon.Image, outline: true));
        if (style.Picture != null)
        {
            actions.Children.Add(InspectorButton(Tr("image.saveOriginalShort"), () => _ = MindMap.SavePictureAsync(style), Icon.ArrowDownload, outline: true));
            if (!vm.IsPreview)
            {
                var remove = InspectorButton(Tr("image.remove"), () => vm.StyleSelection(s => s.WithPicture(null), Tr("image.remove")), Icon.Delete, outline: true);
                remove.Classes.Add("inspectorRemove");
                actions.Children.Add(remove);
            }
        }
        pictureSection.Children.Add(actions);
        panel.Children.Add(pictureSection);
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

    private static string TopicName(MindMapNode node) => string.IsNullOrWhiteSpace(node.Title) ? Tr("defaults.untitledTopic") : node.Title.Replace('\r', ' ').Replace('\n', ' ');
    private static TextBlock InspectorLabel(string text) => new() { Text = text, Classes = { "textFieldLabel" } };
    private static Border InspectorDivider() => new() { Classes = { "inspectorDivider" } };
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
        var button = InspectorButton(Tr("common.apply"), Apply, outline: true);
        button.VerticalAlignment = VerticalAlignment.Stretch;
        button.Height = double.NaN;
        input.KeyDown += (_, e) =>
        {
            if (e.Key != Avalonia.Input.Key.Enter) return;
            e.Handled = true;
            Apply();
        };
        void Apply() => update(input.Text?.Trim() is { Length: > 0 } value ? value : null);
        Grid.SetColumn(button, 1);
        return new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 5, Children = { input, button } };
    }
    private static Button InspectorButton(string text, Action click, Icon? icon = null, bool iconOnly = false, bool outline = false)
    {
        var button = new Button { Content = text, Classes = { "workbenchAction", "inspectorAction" } };
        if (outline) button.Classes.Add("inspectorOutline");
        if (icon is { } symbol)
        {
            var glyph = new FluentIcon
            {
                Icon = symbol,
                IconSize = IconSize.Size16,
                Width = iconOnly ? 15 : 14,
                Height = iconOnly ? 15 : 14,
                FontSize = iconOnly ? 15 : 14,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            if (iconOnly)
            {
                button.Content = glyph;
                button.Classes.Add("inspectorIcon");
                ToolTip.SetTip(button, text);
            }
            else button.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6,
                Children = { glyph, new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis } } };
        }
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
