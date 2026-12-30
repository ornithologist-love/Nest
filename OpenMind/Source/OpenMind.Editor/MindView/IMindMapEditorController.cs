namespace OpenMind.MindView;

/// <summary>
/// 大纲与画布使用同一组树操作，统一更新选中节点、文件修改状态与撤销历史。
/// </summary>
public interface IMindMapEditorController
{
    bool IsPreview => false;
    IReadOnlySet<MindMapNode> SelectedNodes { get; }
    void SelectNodes(IEnumerable<MindMapNode> nodes);
    void SelectRange(MindMapNode target);
    bool CanDeleteSelectedNode { get; }
    bool CanToggleCollapse { get; }
    string CollapseCommandText { get; }
    void ToggleSelectedBranch();
    void DeleteSelected();
    void DuplicateSelected();
    Task CopySelectedAsync();
    Task CutSelectedAsync();
    Task PasteTopicsAsync();
    internal bool TryPasteTopicReference(MindMapNode node, string text) => false;
    internal void PastePicture(MindMapNode node, PictureAsset picture)
    {
        if (SelectedNodes.Count == 1 && SelectedNodes.Contains(node))
            StyleSelection(style => style.WithPicture(picture), Tr("history.pasteImage"));
    }
    void ToggleCollapse(MindMapNode node);
    MindMapNode AddFloating(double x, double y);
    void AttachBranch(MindMapNode node);
    void DetachBranch(MindMapNode node);
    void SetPalette(MapPalette palette);
    void SetLine(BranchLine line);
    void SetArrangement(MapArrangement arrangement);
    void StyleSelection(Func<TopicStyle, TopicStyle> update, string label);
    void StyleMap(Func<OpenMind.Formats.XMind.TopicVisual, OpenMind.Formats.XMind.TopicVisual> update, string label);
    void CopyFormatting(bool toChildren);
    bool HasSelectedBoundary { get; }
    void StyleBoundary(Func<OpenMind.Formats.XMind.BoundaryVisual, OpenMind.Formats.XMind.BoundaryVisual> update);
    void ShowMessage(string message);
    string BoundaryCommandText { get; }
    void ToggleBoundary();
    void SetBoundaryComment(int id, string? comment) { }
    bool CanResetPosition { get; }
    void ResetPosition();
    void MoveOnCanvas(MindMapNode node, double deltaX, double deltaY);

    /// <summary>
    /// 返回节点层级，根节点为 1。
    /// </summary>
    int GetLevel(MindMapNode node);

    /// <summary>
    /// 判断节点是否为中心主题。
    /// </summary>
    bool IsRoot(MindMapNode? node);

    /// <summary>
    /// 处理脑图标题输入框中的 Enter。默认根节点加子级，普通节点加同级。
    /// </summary>
    MindMapNode HandleMapEnter(MindMapNode node);

    /// <summary>
    /// Tab 在当前主题下新建子主题。
    /// </summary>
    MindMapNode HandleMapTab(MindMapNode node);

    /// <summary>
    /// 给指定父节点添加子主题，并返回需要获得焦点的新节点。
    /// </summary>
    MindMapNode AddChild(MindMapNode? parent, string title = "");

    /// <summary>
    /// 在指定节点后添加同级主题，并返回需要获得焦点的新节点。
    /// </summary>
    MindMapNode AddSibling(MindMapNode? node, string title = "");

    /// <summary>
    /// 判断节点是否可提升为父节点的同级。
    /// </summary>
    bool CanPromoteNode(MindMapNode? node);

    /// <summary>
    /// 将节点提升一级，成功时返回 true。
    /// </summary>
    bool PromoteNode(MindMapNode? node);

    /// <summary>
    /// 判断节点是否可降级为上一个同级节点的子节点。
    /// </summary>
    bool CanDemoteNode(MindMapNode? node);

    /// <summary>
    /// 将节点降级一级，成功时返回 true。
    /// </summary>
    bool DemoteNode(MindMapNode? node);

    /// <summary>
    /// 判断节点是否可以在同级中上移。
    /// </summary>
    bool CanMoveNodeUp(MindMapNode? node) => false;

    /// <summary>
    /// 将节点在同级中上移。
    /// </summary>
    bool MoveNodeUp(MindMapNode? node) => false;

    /// <summary>
    /// 判断节点是否可以在同级中下移。
    /// </summary>
    bool CanMoveNodeDown(MindMapNode? node) => false;

    /// <summary>
    /// 将节点在同级中下移。
    /// </summary>
    bool MoveNodeDown(MindMapNode? node) => false;

    /// <summary>
    /// 删除节点，并返回删除后应该获得焦点的节点。
    /// </summary>
    MindMapNode DeleteNode(MindMapNode? node);

    /// <summary>
    /// 判断拖拽节点是否可以移动到目标节点附近。
    /// </summary>
    bool CanMoveNode(MindMapNode? node, MindMapNode? target);

    /// <summary>
    /// 按指定落点移动节点，成功时返回 true。
    /// </summary>
    bool MoveNode(MindMapNode? node, MindMapNode? target, MindMapDropPlacement placement);
}
