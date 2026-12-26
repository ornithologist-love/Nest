using Avalonia.Controls;
using Avalonia.Input;

namespace OpenMind.MindView.Controls;

internal static class MindMapNodeMenu
{
    public const string AddChildText = "添加子主题";
    public const string AddSiblingText = "添加同级主题";
    public const string PromoteText = "提升一级";
    public const string DemoteText = "降低一级";
    public const string MoveUpText = "上移";
    public const string MoveDownText = "下移";
    public const string AddNoteText = "添加备注";
    public const string DeleteNodeText = "删除";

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
            Add("剪切", "Ctrl+X", canRemove, async () => { await controller.CutSelectedAsync(); RestoreFocus(); });
        Add("复制", "Ctrl+C", true, async () => await controller.CopySelectedAsync());
        if (!controller.IsPreview)
        {
            Add("粘贴", "Ctrl+V", true, async () => { await controller.PasteTopicsAsync(); RestoreFocus(); });
            Add("创建副本", "Ctrl+D", canRemove, () => { controller.DuplicateSelected(); RestoreFocus(); });
        }
        menu.Items.Add(new Separator());
        if (inspect != null) Add(multiple ? "所选主题样式" : "主题详情…", null, true, inspect);
        if (!multiple)
        {
            var links = TopicLinks.Parse(node.Title).Concat(TopicLinks.Parse(node.Note)).DistinctBy(link => link.Address).ToArray();
            if (links is [var single])
                Add("打开链接", null, true, async () => await TopicLinkPreview.OpenAsync(anchor, single.Address, controller.ShowMessage));
            else if (links.Length > 1)
            {
                var open = new MenuItem { Header = "打开链接" };
                menu.Items.Add(open);
                foreach (var link in links)
                    Add(link.Label, null, true, async () => await TopicLinkPreview.OpenAsync(anchor, link.Address, controller.ShowMessage), open);
            }
        }
        if (!multiple && !controller.IsPreview)
        {
            if (openReferences != null) Add("外部引用…", null, true, openReferences);
            Add("编辑主题", "F2", true, () => editTitle(node));
            Add(string.IsNullOrWhiteSpace(node.Note) ? AddNoteText : "编辑备注", "Shift+F2", true, () => editNote(node));
            Add(AddChildText, "Tab", true, () => editTitle(controller.AddChild(node)));
            Add(AddSiblingText, "Enter", !isRoot, () => editTitle(controller.AddSibling(node)));
            if (!isRoot)
                Add(node.Layout.Floating ? "接回中心主题" : "转为独立主题", null, true, () =>
                {
                    if (node.Layout.Floating) controller.AttachBranch(node);
                    else controller.DetachBranch(node);
                    focusNode(node);
                });
            var move = new MenuItem { Header = "移动" };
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
        if (controller.CanResetPosition) Add("重置中心主题位置", null, true, controller.ResetPosition);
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
