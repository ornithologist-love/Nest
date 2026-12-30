namespace GitDeck.Desktop;

// Both Git and P4 report the visible tree state. Each provider owns its row model.
internal sealed class FileTreeTools
{
    readonly Button layout;
    readonly Button fold;
    bool? treeMode;
    bool? hasCollapsed;

    internal StackPanel Panel { get; }

    internal FileTreeTools(Action toggleLayout, Action<bool> setExpanded)
    {
        layout = Tool(IconId.List, "", toggleLayout);
        fold = Tool(IconId.CollapseAll, "", () => setExpanded(hasCollapsed == true));
        Panel = Line(1, layout, fold);
        Update(true, false, false);
    }

    internal void Update(bool tree, bool collapsed, bool canFold)
    {
        if (treeMode != tree)
        {
            treeMode = tree;
            SetButton(layout, tree ? IconId.List : IconId.Tree,
                tree ? T("切换到列表", "View as list") : T("切换到目录树", "View as tree"));
        }
        if (hasCollapsed != collapsed)
        {
            hasCollapsed = collapsed;
            SetButton(fold, collapsed ? IconId.ExpandAll : IconId.CollapseAll,
                collapsed ? T("展开全部", "Expand all") : T("折叠全部", "Collapse all"));
        }
        fold.IsEnabled = canFold;
    }

    static void SetButton(Button button, IconId icon, string hint)
    {
        button.Content = Icons.Create(icon, 15);
        Tip(button, hint);
        Avalonia.Automation.AutomationProperties.SetName(button, hint);
    }
}
