using System.Text.Json;
using OpenMind.MindView;
using OpenMind.MindView.Controls;
using OpenMind.Services;
using SkiaSharp;
using Xunit;

namespace OpenMind.Editor.Tests;

public sealed class CLITests
{
    [Fact]
    public async Task FindDryRunSetAndAddPreserveImagesAndRejectStalePaths()
    {
        var directory = Directory.CreateTempSubdirectory("openmind-cli-");
        try
        {
            var path = Path.Combine(directory.FullName, "计划.omind");
            var bytes = TopicClipboardTests.CreateImage(SKEncodedImageFormat.Jpeg);
            var topic = new MindMapNode("里程碑") { Note = "等待评审" };
            topic.Layout = topic.Layout with { Style = new TopicStyle(Shape: TopicShape.Diamond).WithPicture(TopicPictures.Import(bytes)) };
            await MindMapDocumentCodec.SavePackageAsync(path, new MindMapNode("计划", new MindMapNode("重复"), topic));
            var find = Invoke(0, "find", path, "评审");
            var match = Assert.Single(find.GetProperty("nodes").EnumerateArray());
            Assert.Equal("0/2", match.GetProperty("path").GetString());
            var version = find.GetProperty("version").GetString()!;
            var preview = Invoke(0, "set", path, "0/2", "--expect", version, "--note", "通过", "--dry-run");
            Assert.True(preview.GetProperty("dryRun").GetBoolean());
            Assert.Equal("等待评审", preview.GetProperty("before").GetProperty("note").GetString());
            Assert.Equal("通过", preview.GetProperty("after").GetProperty("note").GetString());
            Assert.Equal(version, DocumentFileStore.GetVersion(path));

            var saved = Invoke(0, "set", path, "0/2", "--expect", version, "--note", "通过");
            var nextVersion = saved.GetProperty("version").GetString()!;
            Assert.NotEqual(version, nextVersion);
            Invoke(3, "set", path, "0/2", "--expect", version, "--title", "不应覆盖");
            Invoke(2, "set", path, "0/2", "--title", "没有版本");
            Invoke(2, "set", path, "0/8", "--expect", nextVersion, "--title", "不存在");
            Invoke(2, "tree", Path.Combine(directory.FullName, "source.md"));
            var add = Invoke(0, "add", path, "0/2", "--expect", nextVersion, "--title", "发布");
            Assert.Equal("0/2/1", add.GetProperty("after").GetProperty("path").GetString());

            using var stream = File.OpenRead(path);
            var root = MindMapDocumentCodec.FromPackage(stream);
            Assert.Equal("重复", root.Children[0].Title);
            var edited = root.Children[1];
            Assert.Equal("里程碑", edited.Title);
            Assert.Equal("通过", edited.Note);
            Assert.Equal("发布", Assert.Single(edited.Children).Title);
            Assert.Equal(TopicShape.Diamond, edited.Layout.Style.Shape);
            Assert.Equal(bytes, edited.Layout.Style.Asset!.Bytes.ToArray());
        }
        finally { directory.Delete(recursive: true); }
    }

    private static JsonElement Invoke(int expected, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var actual = OpenMindCLI.Program.Run(args, output, error);
        Assert.True(expected == actual, $"Exit: {actual}; expected {expected}; {error}");
        if (actual != 0) return default;
        using var json = JsonDocument.Parse(output.ToString());
        return json.RootElement.Clone();
    }
}
