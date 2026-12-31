using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using DocumentTab = OpenMind.ViewModels.MainWindowViewModel.DocumentTab;
using Glyph = FluentIcons.Common.Icon;

namespace OpenMind.Views;

public partial class OpenMindWorkspace
{
    private readonly Dictionary<DocumentTab, Border> _tabHeaders = [];

    private void ConfigureDocumentTabStrip(TitleBarLeftAddOn titleBar)
    {
        titleBar.TabScroller.ScrollChanged += (_, _) => UpdateTabOverflow();
        titleBar.TabsBar.SizeChanged += (_, _) => UpdateTabOverflow();
        titleBar.AllTabsButton.Click += ShowAllDocumentTabs;
        titleBar.AddTabButton.Click += NewDocumentTabClicked;
        titleBar.TabScroller.AddHandler(PointerWheelChangedEvent, (_, e) =>
        {
            if (!titleBar.AllTabsButton.IsVisible || e.Delta == default) return;
            var delta = e.Delta.X != 0 ? e.Delta.X : e.Delta.Y;
            titleBar.TabScroller.Offset = new Vector(titleBar.TabScroller.Offset.X - delta * 90, 0);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    private void UpdateTabOverflow()
    {
        if (_titleBarLeftAddOn is not { } titleBar || !titleBar.TabsBar.IsVisible) return;
        var available = titleBar.TabsBar.Bounds.Width - titleBar.AddTabButton.Bounds.Width;
        titleBar.AllTabsButton.IsVisible = titleBar.TabScroller.Extent.Width > available + .5;
    }

    private void OnDocumentTabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RefreshDocumentTabHeaders();
        WatchSessionTabs();
        ScheduleWorkspaceSave();
    }

    private void RefreshDocumentTabHeaders()
    {
        if (_titleBarLeftAddOn is not { } titleBar || !titleBar.TabsBar.IsVisible) return;
        var tabs = _viewModel?.DocumentTabs;
        foreach (var closed in _tabHeaders.Keys.Where(tab => tabs?.Contains(tab) != true).ToArray())
        {
            titleBar.TabHeaders.Children.Remove(_tabHeaders[closed]);
            _tabHeaders.Remove(closed);
        }
        if (tabs is not null)
        {
            for (var index = 0; index < tabs.Count; index++)
            {
                var tab = tabs[index];
                if (_tabHeaders.ContainsKey(tab)) continue;
                var header = CreateDocumentTabHeader(tab);
                _tabHeaders.Add(tab, header);
                titleBar.TabHeaders.Children.Insert(index, header);
            }
        }
        UpdateActiveDocumentTab();
    }

    private void UpdateActiveDocumentTab()
    {
        var active = _viewModel?.ActiveDocumentTab;
        foreach (var (tab, border) in _tabHeaders) border.Classes.Set("active", tab == active);
        if (active is not null && _tabHeaders.TryGetValue(active, out var header))
            Dispatcher.UIThread.Post(() =>
            {
                if (_viewModel?.ActiveDocumentTab == active) header.BringIntoView();
            }, DispatcherPriority.Loaded);
    }

    private Border CreateDocumentTabHeader(DocumentTab tab)
    {
        var text = new TextBlock { MaxWidth = 164, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center };
        text.Bind(TextBlock.TextProperty, new Binding(nameof(DocumentTab.Name)));
        var title = new Button
        {
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6,
                Children = { IconFace(Glyph.Document, 14), text } },
            Classes = { "workbenchAction", "documentTabTitle" }
        };
        title.Bind(AutomationProperties.NameProperty, new Binding(nameof(DocumentTab.Name)));
        title.Bind(ToolTip.TipProperty, new Binding(nameof(DocumentTab.Tooltip)));
        title.Click += (_, _) => _viewModel?.SwitchDocumentTab(tab);

        var dirty = new Avalonia.Controls.Shapes.Ellipse
        {
            Width = 6, Height = 6, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        dirty[!Avalonia.Controls.Shapes.Shape.FillProperty] = new DynamicResourceExtension("AccentBrush");
        dirty.Bind(IsVisibleProperty, new Binding(nameof(DocumentTab.IsDirty)));
        var closeIcon = IconFace(Glyph.Dismiss, 12);
        closeIcon.Classes.Add("tabDismissGlyph");
        var close = new Button
        {
            Content = new Grid { Children = { closeIcon, dirty } },
            Classes = { "workbenchAction", "documentTabClose" }
        };
        // The unsaved dot shares the close slot; hovering reveals × without shifting the title.
        void SyncDirtyBadge() => close.Classes.Set("dirty", tab.IsDirty);
        PropertyChangedEventHandler onTabChanged = (_, args) =>
        {
            if (args.PropertyName == nameof(DocumentTab.IsDirty)) SyncDirtyBadge();
        };
        close.AttachedToVisualTree += (_, _) => { tab.PropertyChanged += onTabChanged; SyncDirtyBadge(); };
        close.DetachedFromVisualTree += (_, _) => tab.PropertyChanged -= onTabChanged;
        close.Bind(AutomationProperties.NameProperty, new Binding(nameof(DocumentTab.Name)) { StringFormat = Tr("tabs.closeNamed") });
        ToolTip.SetTip(close, Tr("tabs.closeTip"));
        close.Click += async (_, _) => { if (_viewModel is { } vm) await vm.CloseDocumentTabAsync(tab); };

        var header = new Border
        {
            DataContext = tab, Classes = { "documentTab" },
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { title, close } }
        };
        header.AddHandler(PointerPressedEvent, async (_, e) =>
        {
            if (!e.GetCurrentPoint(header).Properties.IsMiddleButtonPressed) return;
            e.Handled = true;
            if (_viewModel is { } vm) await vm.CloseDocumentTabAsync(tab);
        }, RoutingStrategies.Tunnel);
        var menu = new ContextMenu();
        menu.Items.Add(MenuAction(Tr("tabs.close"), () => _viewModel?.CloseDocumentTabAsync(tab) ?? Task.CompletedTask));
        var closeOthers = MenuAction(Tr("tabs.closeOthers"), () => _viewModel?.CloseOtherTabsAsync(tab) ?? Task.CompletedTask);
        menu.Items.Add(closeOthers);
        var copyPath = MenuAction(Tr("tabs.copyPath"), () => _viewModel?.CopyDocumentPathAsync(tab) ?? Task.CompletedTask);
        menu.Items.Add(copyPath);
        menu.Opening += (_, _) =>
        {
            closeOthers.IsEnabled = _viewModel?.DocumentTabs.Count > 1;
            copyPath.IsEnabled = tab.FilePath is not null;
        };
        header.ContextMenu = menu;
        return header;
    }

    private static FluentIcon IconFace(Glyph icon, double size) => new()
    {
        Icon = icon, IconSize = IconSize.Resizable, Width = size, Height = size, FontSize = size,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false
    };

    private static MenuItem MenuAction(string name, Func<Task> action)
    {
        var item = new MenuItem { Header = name };
        item.Click += async (_, _) => await action();
        return item;
    }

    private async void NewDocumentTabClicked(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is { } vm) await vm.NewDocumentAsync();
    }

    private void ShowAllDocumentTabs(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not { } vm || sender is not Button button) return;
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        foreach (var tab in vm.DocumentTabs)
        {
            var item = new MenuItem { Header = tab.Name + (tab.IsDirty ? "  •" : ""),
                Icon = IconFace(tab == vm.ActiveDocumentTab ? Glyph.Checkmark : Glyph.Document, 14) };
            ToolTip.SetTip(item, tab.Tooltip);
            item.Click += (_, _) => vm.SwitchDocumentTab(tab);
            menu.Items.Add(item);
        }
        menu.ShowAt(button);
    }

    private void OnDocumentTabLeaving(DocumentTab tab)
    {
        CommitPendingMarkdownEdits();
        if (MindMap.CaptureDocumentViewport() is { } state) _viewModel?.RememberViewport(tab, state);
        RestoreInspectorPath();
        EndFind();
        MindMap.ResetDocumentViewportOrigin();
        MiniMapPopup.IsOpen = false;
        MindMap.DismissDocumentTools();
    }
}
