using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using OpenMind.MindView;
using OpenMind.MindView.Controls;
using Xunit;

namespace OpenMind.Editor.Tests;

[Collection("Avalonia")]
public sealed class TopicLinkTests
{
    [Theory]
    [InlineData("https://devops.example.com/console/pipeline/project/p-example/detail/b-example/executeDetail", "https://devops.example.com/console/pipeline/project/p-example/detail/b-example/executeDetail", "https://devops.example.com/console/pipeline/project/p-example/detail/b-example/executeDetail")]
    [InlineData("链接：[**耗时** &amp; `日志`](https://example.com/a(b)?x=1&y=2 \"备注\")。", "耗时 & 日志", "https://example.com/a(b)?x=1&y=2")]
    [InlineData("<https://example.com/>", "https://example.com/", "https://example.com/")]
    [InlineData("内网页面：http://localhost:8080/task，点击查看", "http://localhost:8080/task", "http://localhost:8080/task")]
    public void ParsesLinks(string source, string label, string url)
    {
        var link = Assert.Single(TopicLinks.Parse(source));
        Assert.Equal(label, link.Label);
        Assert.Equal(url, link.Address.AbsoluteUri);
    }

    [Theory]
    [InlineData("[本地文件](file:///C:/https)")]
    [InlineData("[脚本](javascript:alert('https'))")]
    [InlineData("[应用](custom://https)")]
    [InlineData("`https://example.com/`")]
    [InlineData("![图片](https://example.com/)")]
    [InlineData("<img src='https://example.com/' />")]
    public void NonWebDestinationsAndNonLinksAreNotClickable(string source) => Assert.Empty(TopicLinks.Parse(source));

    [Fact]
    public void KeepsLinkOffsetsAcrossLines()
    {
        const string source = "  [一](https://example.com/one)\r\n前置 [二](https://example.com/two)";
        var links = TopicLinks.Parse(source);
        Assert.Collection(links,
            first => Assert.Equal("[一](https://example.com/one)", source.Substring(first.SourceStart, first.SourceLength)),
            second => Assert.Equal("[二](https://example.com/two)", source.Substring(second.SourceStart, second.SourceLength)));
    }

    [Fact]
    public void MarkdownPasteKeepsHeadingAndListHierarchyAndSource()
    {
        const string link = "[部署记录](https://example.com/deploy)";
        var branches = MindMapDocumentCodec.TryReadMarkdownBranches($"# 进度\r\n## 耗时分析\r\n- {link}\r\n  - 子项\r\n- 另一个\r\n# 同级");
        Assert.NotNull(branches);
        Assert.Equal(new[] { "进度", "同级" }, branches.Select(node => node.Title));
        var analysis = Assert.Single(branches[0].Children);
        Assert.Equal(new[] { link, "另一个" }, analysis.Children.Select(node => node.Title));
        Assert.Equal("子项", Assert.Single(analysis.Children[0].Children).Title);
        Assert.Equal(new[] { link, "第二项" }, MindMapDocumentCodec.TryReadMarkdownBranches($"- {link}\n- 第二项")!.Select(node => node.Title));
        Assert.Null(MindMapDocumentCodec.TryReadMarkdownBranches("普通文本\n\t普通子项"));
        var root = new MindMapNode("测试", branches);
        Assert.Contains(link, MindMapDocumentCodec.ToMarkdown(root));
        using var package = new MemoryStream(MindMapDocumentCodec.ToPackage(root));
        Assert.Equal(link, MindMapDocumentCodec.FromPackage(package).Children[0].Children[0].Children[0].Title);
    }

    [Fact]
    public async Task ClickingWrappedLinkFiresOnceButDraggingItDoesNot()
    {
        var session = EditorTestApplication.Session;
        await session.Dispatch(() =>
        {
            const string source = "说明 [一个很长的链接名称 repeated words repeated words](https://example.com/path) 结尾";
            var preview = new TopicLinkPreview { Width = 130, TextWrapping = TextWrapping.Wrap };
            preview.SetSource(source, TopicLinks.Parse(source));
            var window = new Window { Width = 180, Height = 250, WindowDecorations = WindowDecorations.None, Content = preview };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                Assert.True(preview.TextLayout.TextLines.Count > 1);
                Assert.Null(preview.LinkAt(new Point(2, 5)));
                var points = (from y in Enumerable.Range(0, (int)preview.Bounds.Height)
                              from x in Enumerable.Range(0, 130)
                              where preview.LinkAt(new Point(x, y)) != null
                              select new Point(x, y)).ToArray();
                Assert.True(points[^1].Y - points[0].Y >= 12);
                var target = preview.TranslatePoint(points[^1], window)!.Value;
                var clicks = new List<Uri>();
                preview.LinkClicked += clicks.Add;
                window.MouseMove(target);
                window.MouseDown(target, MouseButton.Left);
                Assert.Empty(clicks);
                window.MouseUp(target, MouseButton.Left);
                Assert.Equal("https://example.com/path", Assert.Single(clicks).AbsoluteUri);
                var other = preview.TranslatePoint(points[10], window)!.Value;
                window.MouseDown(other, MouseButton.Left);
                window.MouseMove(target);
                window.MouseUp(target, MouseButton.Left);
                Assert.Single(clicks);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task FocusingEditorShowsSourceAndLosingFocusRestoresPreview()
    {
        var session = EditorTestApplication.Session;
        await session.Dispatch(() =>
        {
            const string original = "[流水线详情](https://example.com/old)";
            const string revised = "[更新后的名称](https://example.com/new)";
            var editor = new MindMapTextBox { Text = original, TextWrapping = TextWrapping.Wrap };
            var topic = new TopicText(editor, _ => { });
            var other = new Button { Content = "下一节点" };
            var window = new Window { Content = new StackPanel { Children = { topic, other } } };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                var preview = Assert.Single(topic.Children.OfType<TopicLinkPreview>());
                Assert.True(preview.IsVisible);
                Assert.Equal(0, editor.Opacity);
                Assert.True(editor.Focus());
                Assert.False(preview.IsVisible);
                Assert.Equal(1, editor.Opacity);
                Assert.Equal(original, editor.Text);
                editor.Text = revised;
                Assert.True(other.Focus());
                Assert.True(preview.IsVisible);
                Assert.Equal("更新后的名称", Assert.Single(preview.Inlines!.OfType<Avalonia.Controls.Documents.Run>()).Text);
                Assert.Equal(revised, editor.Text);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }
}
