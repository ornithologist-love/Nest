using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenMind.MindView.Controls;
using OpenMind.ViewModels;
using OpenMind.MindView;
using Xunit;

namespace OpenMind.Editor.Tests;

[Collection("Avalonia")]
public sealed class MindMapTreeLayoutTests
{
    [Theory]
    [InlineData(MapArrangement.Right)]
    [InlineData(MapArrangement.Left)]
    [InlineData(MapArrangement.BothSides)]
    [InlineData(MapArrangement.Down)]
    [InlineData(MapArrangement.Up)]
    [InlineData(MapArrangement.TopAndBottom)]
    public void AllAttachedTopicsIgnoreLegacyAnchorsAndDragOffsets(MapArrangement arrangement)
    {
        var leaf = new MindMapNode("链接");
        var branch = new MindMapNode("普通分支", leaf);
        var peer = new MindMapNode("同级");
        var root = new MindMapNode("根", branch, peer) { Layout = new TopicLayout(Arrangement: arrangement) };
        Size Measure(MindMapNode node) => node == leaf ? new Size(380, 160) : new Size(120, 30);
        var before = MindMapTreeLayout.Plan(root, Measure);
        branch.Layout = new TopicLayout(OffsetX: -500, OffsetY: 300, Anchor: new BranchAnchor(BranchSide.Inward, 25, 0));
        leaf.Layout = new TopicLayout(OffsetX: 50, OffsetY: -60);
        Assert.False(MindMapTreeLayout.CanMoveFreely(branch));
        Assert.False(MindMapTreeLayout.CanMoveFreely(leaf));
        var after = MindMapTreeLayout.Plan(root, Measure, moving: branch, delta: new Vector(500, 500));
        foreach (var (node, placement) in before) Assert.Equal(placement, after[node]);
        AssertNoOverlap(after);
    }

    [Theory]
    [InlineData(MapArrangement.Right)]
    [InlineData(MapArrangement.Down)]
    public void RootsCanMoveWhileTheirAttachedSubtreesKeepAutomaticPositions(MapArrangement arrangement)
    {
        var floating = new MindMapNode("独立", new MindMapNode("子项"))
        { Layout = new TopicLayout(Floating: true, OffsetX: 700, OffsetY: 350) };
        var root = new MindMapNode("根", new MindMapNode("普通分支", new MindMapNode("链接")), floating)
        { Layout = new TopicLayout(Arrangement: arrangement) };
        Size Measure(MindMapNode _) => new(130, 42);
        var before = MindMapTreeLayout.Plan(root, Measure);
        var delta = new Vector(40, 30);
        var rootPreview = MindMapTreeLayout.Plan(root, Measure, moving: root, delta: delta);
        foreach (var (node, placement) in before)
            Assert.Equal(placement.Bounds.Translate(delta), rootPreview[node].Bounds);
        var floatingPreview = MindMapTreeLayout.Plan(root, Measure, moving: floating, delta: delta);
        Assert.Equal(before[root], floatingPreview[root]);
        Assert.Equal(before[floating].Bounds.Translate(delta), floatingPreview[floating].Bounds);
        Assert.Equal(before[floating.Children[0]].Bounds.Translate(delta), floatingPreview[floating.Children[0]].Bounds);
        floating.Layout = floating.Layout with { OffsetX = floating.Layout.OffsetX + delta.X, OffsetY = floating.Layout.OffsetY + delta.Y };
        var committed = MindMapTreeLayout.Plan(root, Measure);
        foreach (var (node, placement) in committed) Assert.Equal(placement, floatingPreview[node]);
    }

    [Fact]
    public void ResizeAndFloatingCollisionReflowWithoutChangingStoredPositions()
    {
        var nested = new MindMapNode("长链接", new MindMapNode("后续"));
        var first = new MindMapNode("右侧分支", nested);
        var second = new MindMapNode("另一个分支", new MindMapNode("另一个长标题"));
        var floating = new MindMapNode("独立主题", new MindMapNode("独立主题的子项"))
        { Layout = new TopicLayout(Floating: true, OffsetX: 150) };
        var root = new MindMapNode("根", first, second, floating);
        var small = MindMapTreeLayout.Plan(root, _ => new Size(100, 24));
        var large = MindMapTreeLayout.Plan(root, node => node == nested ? new Size(390, 190) : new Size(100, 24));
        AssertNoOverlap(small);
        AssertNoOverlap(large);
        Assert.Equal(BranchDirection.Right, large[nested].Direction);
        Assert.NotEqual(small[second].Bounds.Position, large[second].Bounds.Position);
        Assert.Equal(150d, floating.Layout.OffsetX);
        Assert.True(MindMapTreeLayout.CanMoveFreely(floating));
        nested.Layout = nested.Layout with { Collapsed = true };
        var folded = MindMapTreeLayout.Plan(root, _ => new Size(100, 24));
        Assert.DoesNotContain(nested.Children[0], folded.Keys);
        AssertNoOverlap(folded);
    }

    [Theory]
    [InlineData(MapArrangement.Right, false)]
    [InlineData(MapArrangement.Left, false)]
    [InlineData(MapArrangement.Down, true)]
    [InlineData(MapArrangement.Up, true)]
    public void ParentCentersOnDirectChildPortsEvenWithUnbalancedSubtreeBounds(MapArrangement arrangement, bool vertical)
    {
        var first = new MindMapNode("上面", new MindMapNode("子主题"), new MindMapNode("独立")
        { Layout = new TopicLayout(Floating: true, OffsetX: vertical ? 450 : 180, OffsetY: vertical ? 180 : 450) });
        var last = new MindMapNode("下面");
        var root = new MindMapNode("中心", first, last) { Layout = new TopicLayout(Arrangement: arrangement) };
        var plan = MindMapTreeLayout.Plan(root, _ => new Size(112, 36));
        double Cross(MindMapNode node) => vertical ? plan[node].Bounds.Center.X : plan[node].Bounds.Center.Y;
        Assert.Equal(Cross(root), (Cross(first) + Cross(last)) / 2, 8);
        AssertNoOverlap(plan);
    }

    [Theory]
    [InlineData(MapArrangement.BothSides)]
    [InlineData(MapArrangement.TopAndBottom)]
    public void EditFoldReparentAndRevertDoesNotLeaveAnyLayoutStateBehind(MapArrangement arrangement)
    {
        var leaf = new MindMapNode("原始标题");
        var first = new MindMapNode("第一个", leaf);
        var second = new MindMapNode("第二个");
        var third = new MindMapNode("第三个");
        var root = new MindMapNode("中心", first, second, third) { Layout = new TopicLayout(Arrangement: arrangement) };
        var initial = MindMapTreeLayout.Plan(root, Measure);
        for (var cycle = 0; cycle < 4; cycle++)
        {
            leaf.Title = "长度和高度变化的标题";
            var added = new MindMapNode("新分支", new MindMapNode("深层主题"));
            first.Children.Add(added);
            var expanded = MindMapTreeLayout.Plan(root, Measure);
            foreach (var branch in root.Children) Assert.Equal(initial[branch].Direction, expanded[branch].Direction);
            AssertNoOverlap(expanded);
            first.Layout = first.Layout with { Collapsed = true };
            var folded = MindMapTreeLayout.Plan(root, Measure);
            foreach (var branch in root.Children) Assert.Equal(initial[branch].Direction, folded[branch].Direction);
            first.Layout = first.Layout with { Collapsed = false };
            first.Children.Remove(added);
            second.Children.Add(added);
            AssertNoOverlap(MindMapTreeLayout.Plan(root, Measure));
            second.Children.Remove(added);
            leaf.Title = "原始标题";
            var restored = MindMapTreeLayout.Plan(root, Measure);
            foreach (var (node, placement) in initial) Assert.Equal(placement, restored[node]);
        }

        static Size Measure(MindMapNode node) => node.Title.Length > 6 ? new Size(258, 92) : new Size(90 + node.Title.Length, 35);
    }

    [Theory]
    [InlineData(MapArrangement.Right, false)]
    [InlineData(MapArrangement.Left, false)]
    [InlineData(MapArrangement.Down, true)]
    [InlineData(MapArrangement.Up, true)]
    public Task MiddleBranchIsStraightInTheRenderedCanvasWhenSiblingSubtreesAreUneven(MapArrangement arrangement, bool vertical)
        => EditorTestApplication.Session.Dispatch(async () =>
        {
            var dir = Directory.CreateTempSubdirectory("openmind-axis-");
            var model = new MainWindowViewModel(null!, null!, dir.FullName);
            var root = model.Root;
            root.Title = "产品规划";
            var first = model.AddChild(root, "需求与目标");
            model.AddChild(first, "用户场景");
            model.AddChild(first, "验收标准");
            var middle = model.AddChild(root, "交付计划");
            model.AddChild(middle, "开发");
            model.AddChild(middle, "验证与发布");
            var last = model.AddChild(root, "参考资料");
            model.AddChild(last, "设计记录");
            model.AddChild(last, "待确认事项");
            model.SetArrangement(arrangement);
            var editor = new MindMapEditor { Controller = model, Roots = model.Roots };
            var window = new Window { Width = 1200, Height = 860, Content = editor };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                AssertAxial();
                var extra = model.AddChild(first, "主题");
                first.Note = "一段改变首个子树尺寸的备注\n第二行";
                Dispatcher.UIThread.RunJobs();
                AssertAxial();
                model.DeleteNode(extra);
                first.Note = "";
                Dispatcher.UIThread.RunJobs();
                AssertAxial();
                return true;
            }
            finally
            {
                await model.FlushAutomaticSavesAsync();
                window.Close();
                dir.Delete(recursive: true);
            }

            void AssertAxial()
            {
                Rect Bounds(MindMapNode node) => new(node.X, node.Y, node.ArrangedSize.Width, node.ArrangedSize.Height);
                double Cross(Point p) => vertical ? p.X : p.Y;
                static double Distance(Point a, Point b) => new Vector(a.X - b.X, a.Y - b.Y).Length;
                var rootBounds = Bounds(root);
                var middleBounds = Bounds(middle);
                var flow = middle.Direction;
                var end = flow.Opposite().Anchor(middleBounds);
                var start = flow.Anchor(rootBounds, BranchGeometry.JoinDistance(rootBounds, middleBounds, flow));
                Assert.Equal(Cross(rootBounds.Center), Cross(middleBounds.Center), 6);
                var lines = editor.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>()
                    .Select(path => path.Data).OfType<Avalonia.Media.Geometry>().ToArray();
                var middleLine = Assert.Single(lines.Where(line => line.TryGetPointAtDistance(line.ContourLength, out var point)
                    && Distance(point, end) < 0.01));
                Assert.True(middleLine.TryGetPointAtDistance(0, out var origin));
                Assert.True(middleLine.TryGetPointAtDistance(middleLine.ContourLength / 2, out var half));
                Assert.InRange(Distance(origin, start), 0, .01);
                Assert.InRange(Math.Abs(Cross(half) - Cross(start)), 0, .01);
                Assert.InRange(Math.Abs(middleLine.ContourLength - Distance(end, start)), 0, .01);
                AssertOuterCurve(first);
                AssertOuterCurve(last);

                void AssertOuterCurve(MindMapNode branch)
                {
                    var port = flow.Opposite().Anchor(Bounds(branch));
                    var line = Assert.Single(lines.Where(line => line.TryGetPointAtDistance(line.ContourLength, out var point)
                        && Distance(point, port) < .01));
                    Assert.True(line.ContourLength > Distance(port, start) + .1);
                }
            }
        }, CancellationToken.None);

    [Fact]
    public Task CanvasReturnsToSameGeometryAfterRepeatedStructuralEditsAndZoom() => EditorTestApplication.Session.Dispatch(async () =>
    {
        var dir = Directory.CreateTempSubdirectory("openmind-layout-");
        var model = new MainWindowViewModel(null!, null!, dir.FullName);
        var root = model.Root;
        root.Title = "中心主题";
        var first = model.AddChild(root, "需求与目标");
        var child = model.AddChild(first, "用户场景");
        var last = model.AddChild(root, "参考资料");
        var editor = new MindMapEditor { Controller = model, Roots = model.Roots };
        var window = new Window { Width = 1100, Height = 720, Content = editor };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var initial = Positions();
            for (var i = 0; i < 3; i++)
            {
                var added = model.AddChild(first, "待删除主题");
                first.Note = "换行备注\n" + new string('文', 80);
                editor.ZoomOut(); editor.ZoomOut(); editor.ZoomOut();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(CenterY(root), (CenterY(first) + CenterY(last)) / 2, 6);
                Assert.True(model.MoveNode(added, last, MindMapDropPlacement.Child));
                model.DeleteNode(added);
                first.Note = "";
                editor.ResetZoom();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(initial, Positions());
            }
            return true;
        }
        finally
        {
            await model.FlushAutomaticSavesAsync();
            window.Close();
            dir.Delete(recursive: true);
        }

        Rect[] Positions() => new[] { root, first, child, last }
            .Select(node => new Rect(node.X - root.X, node.Y - root.Y, node.ArrangedSize.Width, node.ArrangedSize.Height)).ToArray();
        static double CenterY(MindMapNode node) => node.Y + node.ArrangedSize.Height / 2;
    }, CancellationToken.None);

    // Anchor: OpenMind/manual.md — Branches and Boundaries
    [Theory]
    [InlineData(MapArrangement.Right)]
    [InlineData(MapArrangement.Left)]
    [InlineData(MapArrangement.Up)]
    [InlineData(MapArrangement.Down)]
    public void BoundaryHeaderAndPaddingLeaveAdjacentBranchesClear(MapArrangement arrangement)
    {
        var leaf = new MindMapNode("leaf");
        var branch = new MindMapNode("branch", leaf);
        var previous = new MindMapNode("previous", new MindMapNode("peer leaf"));
        var next = new MindMapNode("next", new MindMapNode("another peer leaf"));
        var root = new MindMapNode("root", previous, branch, next) { Layout = new TopicLayout(Arrangement: arrangement) };
        var before = MindMapTreeLayout.Plan(root, Measure);
        branch.Layout = branch.Layout with { BoundaryId = 1 };
        leaf.Layout = leaf.Layout with { BoundaryId = 1 };
        var plan = MindMapTreeLayout.Plan(root, Measure);
        var frame = BoundaryGeometry.Frame(plan[branch].Bounds.Union(plan[leaf].Bounds));
        foreach (var peer in new[] { previous, previous.Children[0], next, next.Children[0] })
            Assert.False(frame.Intersects(plan[peer].Bounds), peer.Title);
        Assert.NotEqual(before[previous], plan[previous]);
        branch.Layout = leaf.Layout = default;
        var restored = MindMapTreeLayout.Plan(root, Measure);
        foreach (var (node, placement) in before) Assert.Equal(placement, restored[node]);

        static Size Measure(MindMapNode _) => new(120, 28);
    }

    // Anchor: OpenMind/manual.md — Branches and Boundaries
    [Fact]
    public Task BoundaryCommentBelongsToTheGroupAndSurvivesHistoryAndSave() => EditorTestApplication.Session.Dispatch(() =>
    {
        var dir = Directory.CreateTempSubdirectory("openmind-boundary-");
        try
        {
            var model = new MainWindowViewModel(null!, null!, dir.FullName);
            var first = model.AddChild(model.Root, "first");
            var second = model.AddChild(first, "second");
            model.SelectNodes([first, second]);
            model.ToggleBoundary();
            var id = first.Layout.BoundaryId;
            Assert.NotEqual(0, id);
            const string text = "生态优化：Ork 试点";
            model.SetBoundaryComment(id, text);
            Assert.Equal(text, second.Layout.BoundaryComment);
            Assert.Empty(first.Note);
            model.Undo();
            Assert.Null(first.Layout.BoundaryComment);
            model.Redo();
            model.SelectNodes([first]);
            model.DeleteSelected();
            model.Undo();
            using var stream = new MemoryStream(MindMapDocumentCodec.ToPackage(model.Root));
            var reopened = MindMapDocumentCodec.FromPackage(stream).Children[0];
            Assert.Equal(text, reopened.Layout.BoundaryComment);
            Assert.Equal(text, reopened.Children[0].Layout.BoundaryComment);
            model.SelectNodes([model.Root.Children[0]]);
            model.ToggleBoundary();
            Assert.Null(model.Root.Children[0].Layout.BoundaryComment);
            return true;
        }
        finally { dir.Delete(recursive: true); }
    }, CancellationToken.None);

    // Anchor: OpenMind/manual.md — Branches and Boundaries
    [Fact]
    public Task DoubleClickBoundaryHeaderEditsTheCommentWithoutAddingANode() => EditorTestApplication.Session.Dispatch(async () =>
    {
        var dir = Directory.CreateTempSubdirectory("openmind-boundary-input-");
        var model = new MainWindowViewModel(null!, null!, dir.FullName);
        var child = model.AddChild(model.Root, "测试外框");
        var editor = new MindMapEditor { Controller = model, Roots = model.Roots };
        var window = new Window { Width = 1100, Height = 720, Content = editor };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            model.SelectNodes([child]);
            model.ToggleBoundary();
            Dispatcher.UIThread.RunJobs();
            var label = Assert.Single(editor.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Text == "添加注释…"));
            var header = Assert.IsAssignableFrom<Border>(label.Parent);
            var target = new Point(Canvas.GetLeft(header), Canvas.GetTop(header));
            editor.CenterViewportAt(target);
            window.UpdateLayout();
            var point = label.TranslatePoint(new Rect(label.Bounds.Size).Center, window)!.Value;
            Assert.True(new Rect(window.ClientSize).Contains(point), $"{point} outside {window.ClientSize}");
            for (var i = 0; i < 2; i++)
            {
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
            }
            var input = Assert.IsType<MindMapTextBox>(window.FocusManager!.GetFocusedElement());
            input.Text = "typing something";
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("typing something", child.Layout.BoundaryComment);
            Assert.Single(model.Root.Children);
            return true;
        }
        finally
        {
            await model.FlushAutomaticSavesAsync();
            window.Close();
            dir.Delete(recursive: true);
        }
    }, CancellationToken.None);

    // Anchor: OpenMind/manual.md — Branches and Boundaries
    [Fact]
    public Task DeletingAndUndoingALargeBranchKeepTheRootAtTheSameViewportPosition() => EditorTestApplication.Session.Dispatch(async () =>
    {
        var dir = Directory.CreateTempSubdirectory("openmind-delete-viewport-");
        var model = new MainWindowViewModel(null!, null!, dir.FullName);
        model.Root.Title = "root";
        model.SetArrangement(MapArrangement.Left);
        var remove = model.AddChild(model.Root, "remove");
        model.AddChild(model.Root, "keep");
        var node = remove;
        for (var i = 0; i < 60; i++) node = model.AddChild(node, $"branch {i}");
        var editor = new MindMapEditor { Controller = model, Roots = model.Roots };
        var window = new Window { Width = 1100, Height = 720, Content = editor };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            editor.CenterViewportAt(Center());
            Dispatcher.UIThread.RunJobs();
            var expected = ScreenPosition();
            model.SelectNodes([remove]);
            model.DeleteSelected();
            Dispatcher.UIThread.RunJobs();
            AssertPosition();
            model.Undo();
            Dispatcher.UIThread.RunJobs();
            AssertPosition();
            model.Redo();
            Dispatcher.UIThread.RunJobs();
            AssertPosition();
            return true;

            Point Center() => new(model.Root.X + model.Root.ArrangedSize.Width / 2, model.Root.Y + model.Root.ArrangedSize.Height / 2);
            Vector ScreenPosition() => Center() - editor.ViewportBounds.Position;
            void AssertPosition() => Assert.InRange((ScreenPosition() - expected).Length, 0, 1);
        }
        finally
        {
            await model.FlushAutomaticSavesAsync();
            window.Close();
            dir.Delete(recursive: true);
        }
    }, CancellationToken.None);

    private static void AssertNoOverlap(IReadOnlyDictionary<MindMapNode, MindMapTreeLayout.Placement> plan)
    {
        var nodes = plan.Keys.ToArray();
        for (var i = 0; i < nodes.Length; i++)
        for (var j = i + 1; j < nodes.Length; j++)
        {
            var (a, b) = (nodes[i], nodes[j]);
            Assert.False(plan[a].Bounds.Intersects(plan[b].Bounds), $"{a.Title} intersects {b.Title}");
        }
    }
}
