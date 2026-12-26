using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Heron.ClientControls.Overlays;
using OpenMind.MindView;
using OpenMind.MindView.Controls;
using OpenMind.ViewModels;
using OpenMind.Views;
using Xunit;

namespace OpenMind.Editor.Tests;

[Collection("Avalonia")]
public sealed class TopicInspectorTests
{
    [Fact]
    public Task DetailsAndStyleFollowSelectionAndUseTheDocumentEditHistory() => EditorTestApplication.Session.Dispatch(async () =>
    {
        var dir = Directory.CreateTempSubdirectory("openmind-inspector-");
        var workspace = new OpenMindWorkspace();
        workspace.InitializeSession(dir.FullName, () => { }, () => { }, rememberWorkspace: false);
        var model = Assert.IsType<MainWindowViewModel>(workspace.DataContext);
        var root = model.Root;
        root.Title = "规划";
        var a = model.AddChild(root, "目标");
        var b = model.AddChild(root, "计划");
        var window = new Window { Width = 1200, Height = 780, Content = workspace };
        window.Show();
        try
        {
            var peek = workspace.FindControl<SidePeek>("TopicInspector")!;
            var map = workspace.FindControl<MindMapEditor>("MindMap")!;
            map.FrameMap();
            Dispatcher.UIThread.RunJobs();
            model.SelectNodes([a]);
            Dispatcher.UIThread.RunJobs();
            Assert.True(peek.IsOpen);
            Assert.Equal("目标", peek.Detail);

            // No explicit inspector command is needed for a canvas click or a blank click.
            var blank = map.TranslatePoint(new Point(22, map.Bounds.Height - 85), window)!.Value;
            window.MouseDown(blank, MouseButton.Left);
            window.MouseUp(blank, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(model.SelectedNodes);
            Assert.False(peek.IsOpen);
            var frame = Assert.Single(map.GetVisualDescendants().OfType<TopicFrame>().Where(f => ReferenceEquals(f.DataContext, a)));
            var point = frame.TranslatePoint(new Rect(frame.Bounds.Size).Center, window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.True(peek.IsOpen);
            Assert.Equal("目标", peek.Detail);
            var note = Assert.Single(peek.GetVisualDescendants().OfType<Heron.ClientControls.Text.RenderAsEdit>(), x => AutomationProperties.GetName(x) == "主题备注");
            note.Text = "第一行\n**交付项**";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(note.Text, a.Note);
            Assert.Empty(b.Note);

            workspace.OpenTopicInspector(style: true);
            Dispatcher.UIThread.RunJobs();
            var shape = Assert.Single(peek.GetVisualDescendants().OfType<Button>(), x => AutomationProperties.GetName(x) == "矩形");
            shape.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(TopicShape.Rectangle, a.Layout.Style.Shape);
            Assert.Equal(TopicShape.Auto, b.Layout.Style.Shape);
            model.Undo();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(TopicShape.Auto, model.Root.Children[0].Layout.Style.Shape);

            model.SelectNodes([model.Root.Children[1]]);
            workspace.OpenTopicInspector(style: false);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("计划", peek.Detail);
            var title = Assert.Single(peek.GetVisualDescendants().OfType<TextBox>(), x => AutomationProperties.GetName(x) == "主题标题");
            title.Text = "发布计划";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("发布计划", model.Root.Children[1].Title);
            Assert.Equal("目标", model.Root.Children[0].Title);
            return true;
        }
        finally
        {
            await model.FlushAutomaticSavesAsync();
            window.Close();
            dir.Delete(recursive: true);
        }
    }, CancellationToken.None);
}
