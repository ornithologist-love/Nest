using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenMind.MindView;
using OpenMind.MindView.Controls;
using OpenMind.ViewModels;
using OpenMind.Views;
using Xunit;

namespace OpenMind.Editor.Tests;

[Collection("Avalonia")]
public sealed class MindMapDragTests
{
    [Fact]
    public async Task CanvasDragChangesTreeButOnlyRootsHaveFreeCoordinates()
    {
        var session = EditorTestApplication.Session;
        await session.Dispatch(async () =>
        {
            // Test editing commands only. Do not perform any file operations or run application commands.
            var directory = Directory.CreateTempSubdirectory("openmind-drag-");
            var model = new MainWindowViewModel(null!, null!, directory.FullName);
            var root = model.Roots[0];
            var branch = model.AddChild(root, "普通分支");
            var leaf = model.AddChild(branch, "叶子");
            var target = model.AddChild(root, "其他分支");
            var floating = model.AddFloating(230, 185);
            var floatingChild = model.AddChild(floating, "独立主题的子项");
            var editor = new MindMapEditor { Controller = model, Roots = model.Roots };
            editor.Bind(MindMapEditor.SelectedNodesProperty, new Binding(nameof(model.SelectedNodes)) { Source = model });
            editor.Bind(MindMapEditor.SelectedNodeProperty, new Binding(nameof(model.SelectedNode)) { Source = model, Mode = BindingMode.TwoWay });
            var window = new Window { Width = 1000, Height = 680, WindowDecorations = WindowDecorations.None, Content = editor };
            window.Show();
            try
            {
                editor.FrameMap();
                Dispatcher.UIThread.RunJobs();
                var original = new Point(branch.X, branch.Y);
                Drag(branch, PointOn(branch) + new Vector(-12, 75));
                Assert.Equal(original, new Point(branch.X, branch.Y));
                Assert.Contains(branch, root.Children);
                Assert.Same(leaf, Assert.Single(branch.Children));
                Assert.Empty(target.Children);
                Drag(branch, PointOn(leaf));
                Assert.Same(leaf, Assert.Single(branch.Children));
                Drag(branch, PointOn(target));
                Assert.Same(branch, Assert.Single(target.Children));
                Assert.Same(leaf, Assert.Single(branch.Children));
                Assert.DoesNotContain(branch, root.Children);

                model.MoveOnCanvas(branch, 100, 100);
                Assert.False(branch.Layout.HasOffset);

                Drag(floating, PointOn(floating) + new Vector(-32, 32));
                Assert.NotEqual(230d, floating.Layout.OffsetX);
                Assert.True(floating.Layout.Floating);
                Assert.Same(floatingChild, Assert.Single(floating.Children));
                Assert.False(floatingChild.Layout.HasOffset);

                Drag(root, PointOn(root) + new Vector(58, 30));
                Assert.True(root.Layout.OffsetX > 0);
                Assert.Contains(floating, root.Children);
                return true;
            }
            finally
            {
                await model.FlushAutomaticSavesAsync();
                window.Close();
                directory.Delete(recursive: true);
            }

            void Drag(MindMapNode node, Point end)
            {
                // Consecutive synthetic presses at the same location otherwise become a double-click.
                Thread.Sleep(550);
                var origin = new Point(node.X, node.Y);
                var ghost = Assert.Single(editor.GetVisualDescendants().OfType<SubtreeDragGhost>());
                window.MouseDown(PointOn(node), MouseButton.Left);
                Assert.False(ghost.IsVisible);
                window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                Assert.True(ghost.IsVisible);
                Assert.False(ghost.IsHitTestVisible);
                Assert.InRange(ghost.Opacity, 0.1, 0.9);
                Assert.Equal(origin, new Point(node.X, node.Y));
                window.MouseUp(end, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.False(ghost.IsVisible);
            }

            Point PointOn(MindMapNode node)
            {
                var frame = Assert.Single(editor.GetVisualDescendants().OfType<TopicFrame>().Where(f => ReferenceEquals(node, f.DataContext)));
                var point = frame.TranslatePoint(new Rect(frame.Bounds.Size).Center, window);
                Assert.NotNull(point);
                Assert.True(new Rect(window.ClientSize).Contains(point.Value), $"{node.Title}: {point}");
                return point.Value;
            }
        }, CancellationToken.None);
    }
    [Fact]
    public Task OutlineDragReordersAndReparentsWithoutOffsets() => EditorTestApplication.Session.Dispatch(async () =>
    {
        var directory = Directory.CreateTempSubdirectory("openmind-outline-drag-");
        var model = new MainWindowViewModel(null!, null!, directory.FullName);
        var root = model.Root;
        var first = model.AddChild(root, "第一个分支");
        var second = model.AddChild(root, "第二个分支");
        var third = model.AddChild(root, "第三个分支");
        var child = model.AddChild(third, "跟随父节点");
        var outline = new OutlineEditor { Controller = model, Roots = model.Roots };
        var window = new Window { Width = 600, Height = 450, Content = outline };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Drag(third, first, 3);
            Assert.Equal(new[] { third, first, second }, root.Children.ToArray());
            Drag(first, second);
            Assert.Equal(new[] { third, second }, root.Children.ToArray());
            Assert.Same(first, Assert.Single(second.Children));
            Assert.Same(child, Assert.Single(third.Children));
            Assert.False(first.Layout.HasOffset);
            return true;
        }
        finally
        {
            await model.FlushAutomaticSavesAsync();
            window.Close();
            directory.Delete(recursive: true);
        }

        void Drag(MindMapNode source, MindMapNode target, double? targetY = null)
        {
            Thread.Sleep(550);
            var end = PointOn(target, targetY);
            window.MouseDown(PointOn(source, null), MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }

        Point PointOn(MindMapNode node, double? y)
        {
            var row = outline.GetVisualDescendants().OfType<Border>().First(f => ReferenceEquals(f.DataContext, node) && f.Focusable);
            return row.TranslatePoint(new Point(row.Bounds.Width / 2, y ?? row.Bounds.Height / 2), window)!.Value;
        }
    }, CancellationToken.None);

}
