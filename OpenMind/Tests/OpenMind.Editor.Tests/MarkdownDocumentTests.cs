using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Heron.ClientControls.Text;
using OpenMind.MindView;
using OpenMind.MindView.Controls;
using OpenMind.ViewModels;
using OpenMind.Views;
using Xunit;

namespace OpenMind.Editor.Tests;

[Collection("Avalonia")]
public sealed class MarkdownDocumentTests
{
    [Fact]
    public Task RenderedBodyEditsTheOriginalNodeAndPersistsWithoutReparsingTheTree() => EditorTestApplication.Session.Dispatch(async () =>
    {
        var directory = Directory.CreateTempSubdirectory("openmind-markdown-");
        var model = new MainWindowViewModel(null!, null!, directory.FullName);
        var root = model.Root;
        root.Title = "测试文档";
        root.Note = "**正文** 和 [网页](https://example.com/)";
        var child = model.AddChild(root, "不应被替换");
        const string body = "### 小标题\r\n\r\n- 列表项\r\n- 另一项\r\n\r\n```cs\r\n# 代码\r\n```";
        var view = new WorkspaceOutlineView { DataContext = model };
        var window = new Window { Width = 650, Height = 700, Content = view };
        window.Show();
        try
        {
            Assert.False(view.FindControl<MarkdownDocumentView>("RenderedMarkdown")!.IsVisible);
            model.ToggleEditorMode();
            Dispatcher.UIThread.RunJobs();
            var rendered = view.FindControl<MarkdownDocumentView>("RenderedMarkdown")!;
            Assert.True(rendered.IsVisible);
            Assert.Contains(rendered.GetVisualDescendants().OfType<TopicLinkPreview>(),
                text => text.Inlines?.OfType<Span>().Any(span => span.Inlines.OfType<Run>().Any(run => run.Text == "正文")) == true);
            var button = Assert.Single(rendered.GetVisualDescendants().OfType<Button>(), b => AutomationProperties.GetName(b) == "编辑正文");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var input = Assert.Single(rendered.GetVisualDescendants().OfType<RenderAsEdit>());
            Assert.False(input.ShowSource);
            var document = Assert.IsAssignableFrom<AvaloniaEdit.TextEditor>(input.Content).Document;
            document.Replace(0, document.TextLength, body);
            var toggle = Assert.Single(rendered.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "源码"));
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(input.ShowSource);
            Assert.Same(document, Assert.IsAssignableFrom<AvaloniaEdit.TextEditor>(input.Content).Document);
            Assert.Equal(body, input.Text);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(root, model.Root);
            Assert.Same(child, Assert.Single(root.Children));
            Assert.Equal(body, root.Note);
            await model.FlushAutomaticSavesAsync();
            using var stream = File.OpenRead(model.CurrentFilePath!);
            Assert.Equal(body, MindMapDocumentCodec.FromPackage(stream).Note);
            var roundTrip = MindMapDocumentCodec.FromMarkdown(MindMapDocumentCodec.ToMarkdown(root, includeLayout: false));
            Assert.Equal(body, roundTrip.Note);
            Assert.Equal(child.Title, Assert.Single(roundTrip.Children).Title);
            return true;
        }
        finally
        {
            window.Close();
            await model.FlushAutomaticSavesAsync();
            directory.Delete(recursive: true);
        }
    }, CancellationToken.None);
}
