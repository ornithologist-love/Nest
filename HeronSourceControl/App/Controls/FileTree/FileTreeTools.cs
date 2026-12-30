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
        layout = TreeButton(toggleLayout);
        fold = TreeButton(() => setExpanded(hasCollapsed == true));
        Panel = Line(1, layout, fold);
        Update(true, false, false);
    }

    static Button TreeButton(Action action)
    {
        var button = Btn("", action);
        button.Classes.Remove("buttonSecondary");
        button.Classes.Add("buttonQuiet");
        button.MinWidth = 0;
        button.Width = 30;
        button.Padding = new(0);
        return button;
    }

    internal void Update(bool tree, bool collapsed, bool canFold)
    {
        if (treeMode != tree)
        {
            treeMode = tree;
            SetButton(layout, tree ? IconId.List : IconId.Tree,
                tree ? Tr("tree.viewAsList") : Tr("tree.viewAsTree"));
        }
        if (hasCollapsed != collapsed)
        {
            hasCollapsed = collapsed;
            SetButton(fold, collapsed ? IconId.ExpandAll : IconId.CollapseAll,
                collapsed ? Tr("tree.expandAll2") : Tr("tree.collapseAll2"));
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
