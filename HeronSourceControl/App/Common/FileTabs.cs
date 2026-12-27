using Avalonia.Interactivity;

namespace GitDeck.Desktop;

internal static class FileTabs
{
    public static Control Strip(MainWindow host, StackPanel tabs, Func<IEnumerable<Choice>> choices)
    {
        var scroller = Scroll(tabs, true);
        scroller.HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden;
        var menu = Tool(IconId.ChevronDown, T("所有标签页", "All tabs"), () => { });
        menu.Click += (_, _) =>
        {
            var picker = new ChoicePanel(host, T("搜索已打开的文件", "Search open files"));
            picker.Changed = term => picker.Show(choices().Where(item =>
                item.Text.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                item.Detail.Contains(term, StringComparison.OrdinalIgnoreCase)));
            picker.Changed("");
            host.ShowDropdown(menu, picker, picker.Search, 385);
        };
        menu.IsVisible = false;
        var panel = Columns("*,Auto", scroller, menu);
        // Account for the button's own width so shrinking the strip can hide it again.
        scroller.ScrollChanged += (_, _) => menu.IsVisible = scroller.Extent.Width > panel.Bounds.Width + .5;
        scroller.PointerWheelChanged += (_, e) =>
        {
            if (!menu.IsVisible || e.Delta.Y == 0) return;
            scroller.Offset = new(scroller.Offset.X - e.Delta.Y * 96, 0);
            e.Handled = true;
        };
        return panel;
    }

    public static Control Header(MainWindow host, Button title, string tooltip, Func<Task> close,
        Func<Task> closeOthers, Func<string> path, Func<Control[]>? extra = null)
    {
        title.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(title).Properties.IsMiddleButtonPressed) return;
            e.Handled = true;
            _ = Guard(close, host);
        }, RoutingStrategies.Tunnel, true);
        MenuFor(title, () =>
        [
            Item(Tr("menu.file.closeTab"), close),
            Item(T("关闭其他标签", "Close other tabs"), closeOthers),
            Item(T("复制路径", "Copy path"), () => CopyText(host, path())),
            .. extra?.Invoke() ?? []
        ]);
        return Line(0, Tip(title, tooltip), Tool(IconId.Close, Tr("menu.file.closeTab") + "   Ctrl+W", close, 12));
    }
}
