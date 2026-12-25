using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using OpenMind.MindView;
using OpenMind.MindView.Controls;
using OpenMind.ViewModels;
using OpenMind.Views;
using Xunit;

namespace OpenMind.Editor.Tests;

[Collection("Avalonia")]
public sealed class WorkspaceSessionTests
{
    [Fact]
    public Task ReopensTabsAndRestoresEachViewportAndSkipsMissingFiles() => EditorTestApplication.Session.Dispatch(async () =>
    {
        var folder = Directory.CreateTempSubdirectory("openmind-session-");
        var first = Path.Combine(folder.FullName, "第一张.omind");
        var second = Path.Combine(folder.FullName, "第二张.omind");
        var removed = Path.Combine(folder.FullName, "已删除.omind");
        foreach (var path in new[] { first, second, removed })
            await MindMapDocumentCodec.SavePackageAsync(path, new MindMapNode("中心", new MindMapNode("分支")));
        var initialBytes = await File.ReadAllBytesAsync(first);
        MindMapViewportState firstView, secondView;
        try
        {
            var (one, oneWindow, model, map) = Open([first, second, removed]);
            try
            {
                await model.StartupDocuments;
                var tabs = model.DocumentTabs;
                model.SwitchDocumentTab(tabs[0]);
                Dispatcher.UIThread.RunJobs();
                map.ZoomIn(); map.ZoomIn();
                Dispatcher.UIThread.RunJobs();
                map.CenterViewportAt(new Point(model.Root.X + 260, model.Root.Y + 130));
                firstView = map.CaptureDocumentViewport()!.Value;
                model.SwitchDocumentTab(tabs[1]);
                Dispatcher.UIThread.RunJobs();
                map.ZoomOut();
                Dispatcher.UIThread.RunJobs();
                map.CenterViewportAt(new Point(model.Root.X + 120, model.Root.Y + 74));
                secondView = map.CaptureDocumentViewport()!.Value;
                Assert.NotEqual(firstView.Zoom, secondView.Zoom);
                Assert.NotEqual(firstView.CenterFromRoot, secondView.CenterFromRoot);
                one.SaveWorkspaceState();
            }
            finally { oneWindow.Close(); }
            File.Delete(removed);

            var (_, twoWindow, restored, otherMap) = Open();
            try
            {
                await restored.StartupDocuments;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(new[] { first, second }, restored.DocumentTabs.Select(tab => tab.FilePath).ToArray());
                Assert.Equal(second, restored.ActiveDocumentTab.FilePath);
                AssertView(secondView, otherMap.CaptureDocumentViewport());
                restored.SwitchDocumentTab(restored.DocumentTabs[0]);
                Dispatcher.UIThread.RunJobs();
                AssertView(firstView, otherMap.CaptureDocumentViewport());
                Assert.False(restored.IsDirty);
                Assert.Equal(initialBytes, await File.ReadAllBytesAsync(first));
            }
            finally { twoWindow.Close(); }
            return true;
        }
        finally { folder.Delete(recursive: true); }

        (OpenMindWorkspace, Window, MainWindowViewModel, MindMapEditor) Open(IReadOnlyList<string>? files = null)
        {
            var workspace = new OpenMindWorkspace();
            workspace.InitializeSession(folder.FullName, () => { }, () => { }, files);
            var window = new Window { Width = 1050, Height = 720, Content = workspace };
            window.Show();
            return (workspace, window, (MainWindowViewModel)workspace.DataContext!, workspace.FindControl<MindMapEditor>("MindMap")!);
        }

        static void AssertView(MindMapViewportState expected, MindMapViewportState? actual)
        {
            Assert.NotNull(actual);
            var value = actual.Value;
            Assert.Equal(expected.Zoom, value.Zoom, 5);
            Assert.InRange(Math.Abs(expected.CenterFromRoot.X - value.CenterFromRoot.X), 0, 2);
            Assert.InRange(Math.Abs(expected.CenterFromRoot.Y - value.CenterFromRoot.Y), 0, 2);
        }
    }, CancellationToken.None);
}
