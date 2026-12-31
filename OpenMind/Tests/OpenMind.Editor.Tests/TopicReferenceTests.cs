using OpenMind.MindView;
using OpenMind.ViewModels;
using Xunit;

namespace OpenMind.Editor.Tests;

[Collection("Avalonia")]
public sealed class TopicReferenceTests
{
    // Anchor: OpenMind/manual.md#external-references
    [Fact]
    public void LocalReferencesMoveWithTheDocumentAndWebTargetsDoNotChange()
    {
        var origin = Path.Combine(Path.GetTempPath(), "original", "index.omind");
        var moved = Path.Combine(Path.GetTempPath(), "moved", "index.omind");
        var local = Path.Combine(Path.GetDirectoryName(origin)!, "assets", "guide.md");
        var web = TopicReference.Create("https://example.org/guide", "跟进")!;
        var document = new MindMapNode("index") { Layout = new TopicLayout(References: [TopicReference.Create(local)!, web]) };
        using var stream = new MemoryStream();
        MindMapDocumentCodec.CapturePackageWriter(document, origin)(stream);
        stream.Position = 0;
        var copy = MindMapDocumentCodec.FromPackage(stream, moved);
        Assert.Equal(Path.Combine(Path.GetDirectoryName(moved)!, "assets", "guide.md"), copy.References[0].Target);
        Assert.Equal(web, copy.References[1]);
        Assert.Equal(local, document.References[0].Target);
    }

    // Anchor: OpenMind/manual.md#external-references
    [Theory]
    [InlineData("file:///C:/tools/run.exe")]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://user:pass@example.com/")]
    [InlineData("//server/share/index.omind")]
    public void UnsafeTargetsAreNotAccepted(string target) => Assert.Null(TopicReference.Create(target));

    // Anchor: OpenMind/manual.md#external-references
    [Fact]
    public Task SavingEditingAndUndoingReferencesNeverModifyTheTarget() => EditorTestApplication.Session.Dispatch(async () =>
    {
        var dir = Directory.CreateTempSubdirectory("openmind-ref-");
        var target = Path.Join(dir.FullName, "guide.md");
        await File.WriteAllTextAsync(target, "# Original source");
        var vm = new MainWindowViewModel(null!, null!, dir.FullName);
        try
        {
            var item = TopicReference.Create(target)!;
            var edited = item with { Label = "新标题" };
            vm.ChangeTopicReference(vm.Root, null, item);
            vm.ChangeTopicReference(vm.Root, item, edited);
            Assert.Equal(edited, Assert.Single(vm.Root.References));
            vm.Undo();
            Assert.Equal(item, Assert.Single(vm.Root.References));
            await vm.FlushAutomaticSavesAsync();
            using var file = File.OpenRead(vm.CurrentFilePath!);
            Assert.Equal(item, Assert.Single(MindMapDocumentCodec.FromPackage(file, vm.CurrentFilePath).References));
            vm.ChangeTopicReference(vm.Root, item, null);
            Assert.True(vm.Root.References.IsDefaultOrEmpty);
            Assert.Equal("# Original source", await File.ReadAllTextAsync(target));
            return true;
        }
        finally
        {
            await vm.FlushAutomaticSavesAsync();
            dir.Delete(recursive: true);
        }
    }, CancellationToken.None);
}
