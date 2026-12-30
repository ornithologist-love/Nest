using Avalonia.Controls;
using Avalonia.Input;

namespace OpenMind.MindView.Controls;

internal static class MindMapNodeMenu
{
    public static string AddChildText => Tr("topic.addChild");
    public static string AddSiblingText => Tr("topic.addSibling");
    public static string PromoteText => Tr("topic.promote");
    public static string DemoteText => Tr("topic.demote");
    public static string MoveUpText => Tr("topic.moveUp");
    public static string MoveDownText => Tr("topic.moveDown");
    public static string AddNoteText => Tr("topic.addNote");
    public static string DeleteNodeText => Tr("edit.delete");

    public static MenuFlyout Create(
        IMindMapEditorController controller,
        MindMapNode node,
        Control anchor,
        Action<MindMapNode> editTitle,
        Action<MindMapNode> focusNode,
        Action<MindMapNode> editNote, Action? inspect = null, Action<MindMapNode>? focusAfterDelete = null, Action? openReferences = null)
    {
        var menu = new MenuFlyout();
        var isRoot = controller.IsRoot(node);

        var multiple = controller.SelectedNodes.Count > 1 && controller.SelectedNodes.Contains(node);
        var canRemove = controller.CanDeleteSelectedNode;
        if (!controller.IsPreview)
            Add(Tr("edit.cut"), "Ctrl+X", canRemove, async () => { await controller.CutSelectedAsync(); RestoreFocus(); });
        Add(Tr("edit.copy"), "Ctrl+C", true, async () => await controller.CopySelectedAsync());
        if (!controller.IsPreview)
        {
            Add(Tr("edit.paste"), "Ctrl+V", true, async () => { await controller.PasteTopicsAsync(); RestoreFocus(); });
            Add(Tr("edit.duplicate"), "Ctrl+D", canRemove, () => { controller.DuplicateSelected(); RestoreFocus(); });
        }
        menu.Items.Add(new Separator());
        if (inspect != null) Add(multiple ? Tr("topic.selectedStyle") : Tr("topic.details"), null, true, inspect);
        if (!multiple)
        {
            var links = TopicLinks.Parse(node.Title).Concat(TopicLinks.Parse(node.Note)).DistinctBy(link => link.Address).ToArray();
            if (links is [var single])
                Add(Tr("topic.openLink"), null, true, async () => await TopicLinkPreview.OpenAsync(anchor, single.Address, controller.ShowMessage));
            else if (links.Length > 1)
            {
                var open = new MenuItem { Header = Tr("topic.openLink") };
                menu.Items.Add(open);
                foreach (var link in links)
                    Add(link.Label, null, true, async () => await TopicLinkPreview.OpenAsync(anchor, link.Address, controller.ShowMessage), open);
            }
        }
        if (!multiple && !controller.IsPreview)
        {
            if (openReferences != null) Add(Tr("refs.menu"), null, true, openReferences);
            Add(Tr("topic.edit"), "F2", true, () => editTitle(node));
            Add(string.IsNullOrWhiteSpace(node.Note) ? AddNoteText : Tr("topic.editNote"), "Shift+F2", true, () => editNote(node));
            Add(AddChildText, "Tab", true, () => editTitle(controller.AddChild(node)));
            Add(AddSiblingText, "Enter", !isRoot, () => editTitle(controller.AddSibling(node)));
            if (!isRoot)
                Add(node.Layout.Floating ? Tr("topic.reattach") : Tr("topic.makeFloating"), null, true, () =>
                {
                    if (node.Layout.Floating) controller.AttachBranch(node);
                    else controller.DetachBranch(node);
                    focusNode(node);
                });
            var move = new MenuItem { Header = Tr("topic.move") };
            menu.Items.Add(move);
            Add(PromoteText, "Shift+Tab", controller.CanPromoteNode(node), () => Move(controller.PromoteNode), move);
            Add(DemoteText, "Alt+Right", controller.CanDemoteNode(node), () => Move(controller.DemoteNode), move);
            Add(MoveUpText, "Alt+Up", controller.CanMoveNodeUp(node), () => Move(controller.MoveNodeUp), move);
            Add(MoveDownText, "Alt+Down", controller.CanMoveNodeDown(node), () => Move(controller.MoveNodeDown), move);
            menu.Items.Add(new Separator());
        }
        if (controller.CanToggleCollapse)
            Add(controller.CollapseCommandText, "Ctrl+OemQuestion", true,
                () => { controller.ToggleSelectedBranch(); RestoreFocus(); });
        if (controller.IsPreview) return menu;
        Add(controller.BoundaryCommandText, "Ctrl+Shift+B", true, controller.ToggleBoundary);
        if (controller.CanResetPosition) Add(Tr("topic.resetCenter"), null, true, controller.ResetPosition);
        menu.Items.Add(new Separator());
        Add(DeleteNodeText, "Delete", canRemove, () =>
        {
            controller.DeleteSelected();
            if (controller.SelectedNodes.FirstOrDefault() is { } target) (focusAfterDelete ?? focusNode)(target);
        });
        return menu;

        void RestoreFocus()
        {
            if (controller.SelectedNodes.FirstOrDefault() is { } target) focusNode(target);
        }

        void Move(Func<MindMapNode, bool> move)
        {
            if (move(node))
            {
                focusNode(node);
            }
        }

        void Add(string label, string? shortcut, bool enabled, Action action, MenuItem? parent = null)
        {
            var item = new MenuItem
            {
                Header = label,
                IsEnabled = enabled,
                InputGesture = string.IsNullOrWhiteSpace(shortcut) ? null : KeyGesture.Parse(shortcut)
            };
            item.Click += (_, _) =>
            {
                menu.Hide();
                action();
            };
            if (parent == null) menu.Items.Add(item);
            else parent.Items.Add(item);
        }
    }
}
