using Avalonia.Headless;
using OpenMind.MindView;
using OpenMind.Services;
using OpenMind.ViewModels;
using Xunit;

namespace OpenMind.Editor.Tests;

[Collection("Avalonia")]
public sealed class DocumentAutosaveTests
{
    [Fact]
    public Task FirstEditCreatesARealLocalDocumentAndLaterEditsUpdateIt() => OnUiAsync(async (directory, vm) =>
    {
        Assert.Null(vm.CurrentFilePath);
        var node = vm.AddChild(vm.Roots[0], "开始");
        node.Title = "已经编辑";
        await WaitUntilAsync(() => vm.CurrentFilePath != null && !vm.IsDirty);
        var path = Assert.Single(Directory.GetFiles(Path.Combine(directory, "Documents"), "*.omind"));
        Assert.Equal(path, vm.CurrentFilePath);
        Assert.Equal("已经编辑", Assert.Single(Read(path).Children).Title);
        Assert.Contains(vm.RecentFiles, item => item.FilePath == path);
        Assert.False(Directory.Exists(Path.Combine(directory, "recovery")));

        node.Title = "继续修改";
        await vm.FlushAutomaticSavesAsync();
        Assert.Equal("继续修改", Assert.Single(Read(path).Children).Title);
        vm.Undo();
        // Several title keystrokes may be a single undo step even though autosave has persisted them.
        var expected = Assert.Single(vm.Roots[0].Children).Title;
        Assert.True(await vm.ConfirmCloseAsync());
        Assert.Equal(expected, Assert.Single(Read(path).Children).Title);
        Assert.Single(Directory.GetFiles(Path.Combine(directory, "Documents")));
    });

    [Fact]
    public Task MarkdownPreviewDoesNotChangeSourceAndConvertsToNativeForEditing() => OnUiAsync(async (directory, vm) =>
    {
        var path = Path.Combine(directory, "input.md");
        const string source = "# 标题\n## 原主题";
        await File.WriteAllTextAsync(path, source);
        await vm.OpenRecentFileAsync(path);
        var preview = vm.ActiveDocumentTab;
        Assert.True(vm.IsPreview);
        Assert.False(vm.IsDirty);
        vm.AddChild(vm.Roots[0], "不能新增");
        vm.ToggleCollapse(vm.Roots[0]);
        Assert.True(vm.Roots[0].IsCollapsed);
        Assert.False(vm.Roots[0].Layout.Collapsed);
        vm.ToggleEditorMode();
        vm.MarkdownText = "# 不能写回";
        await vm.FlushAutomaticSavesAsync();
        Assert.Equal("标题", vm.Roots[0].Title);
        Assert.Equal("原主题", Assert.Single(vm.Roots[0].Children).Title);
        Assert.Equal(source, await File.ReadAllTextAsync(path));
        Assert.False(Directory.Exists(Path.Combine(directory, "Documents")));

        await vm.ConvertPreviewAsync();
        Assert.False(vm.IsPreview);
        Assert.False(vm.IsDirty);
        Assert.NotSame(preview, vm.ActiveDocumentTab);
        Assert.Contains(preview, vm.DocumentTabs);
        var native = Assert.Single(Directory.GetFiles(Path.Combine(directory, "Documents"), "*.omind"));
        Assert.Equal(native, vm.CurrentFilePath);
        Assert.Equal("原主题", Assert.Single(Read(native).Children).Title);
        vm.ToggleEditorMode();
        vm.MarkdownText = "# 新标题\n## 条目 A";
        await vm.FlushAutomaticSavesAsync();
        Assert.Equal("新标题", Read(native).Title);
        Assert.Equal("条目 A", Assert.Single(Read(native).Children).Title);
        Assert.Equal(source, await File.ReadAllTextAsync(path));
    });

    [Fact]
    public Task TwoEditorsNeverOverwriteEachOtherAndConflictCanBeSavedAs() => OnUiAsync(async (directory, first) =>
    {
        var path = Path.Combine(directory, "shared.omind");
        await MindMapDocumentCodec.SavePackageAsync(path, new MindMapNode("共同版本"));
        var copy = Path.Combine(directory, "second.omind");
        var picker = new SavePicker(copy);
        var second = new MainWindowViewModel(picker, null!, directory);
        await first.OpenRecentFileAsync(path);
        await second.OpenRecentFileAsync(path);
        first.Roots[0].Title = "第一窗口";
        second.Roots[0].Title = "第二窗口";

        await first.FlushAutomaticSavesAsync();
        await second.FlushAutomaticSavesAsync();
        Assert.Equal("第一窗口", Read(path).Title);
        Assert.True(second.IsDirty);
        Assert.True(second.HasSaveConflict);
        Assert.Contains("未覆盖", second.StatusText);
        Assert.False(File.Exists(copy));
        Assert.Single(Directory.GetFiles(directory, "*.omind"));
        Assert.False(await second.ConfirmCloseAsync());

        await second.SaveAsync();
        Assert.False(second.IsDirty);
        Assert.False(second.HasSaveConflict);
        Assert.Equal(copy, second.CurrentFilePath);
        Assert.Equal("第二窗口", Read(copy).Title);
        Assert.Equal("第一窗口", Read(path).Title);
        second.Roots[0].Title = "另存后继续编辑";
        await second.FlushAutomaticSavesAsync();
        Assert.Equal("另存后继续编辑", Read(copy).Title);
    });

    [Fact]
    public Task ReadOnlyImportFormatBecomesANativeFileWithoutChangingSource() => OnUiAsync(async (directory, vm) =>
    {
        var source = Path.Combine(directory, "source.txt");
        await File.WriteAllTextAsync(source, "原始文字");
        await vm.OpenRecentFileAsync(source);
        Assert.True(vm.IsPreview);
        await vm.ConvertPreviewAsync();
        vm.Roots[0].Title = "编辑导入内容";
        await vm.FlushAutomaticSavesAsync();
        Assert.EndsWith(".omind", vm.CurrentFilePath);
        Assert.Equal("编辑导入内容", Read(vm.CurrentFilePath!).Title);
        Assert.Equal("原始文字", await File.ReadAllTextAsync(source));
        Assert.False(vm.IsDirty);
    });

    [Fact]
    public async Task CompetingCommitsWithSameVersionOnlyAllowOneAndMissingNeverOverwrites()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Info.FullName, "shared.txt");
        await File.WriteAllTextAsync(path, "aaaa");
        var expected = DocumentFileStore.GetVersion(path);
        var modifiedAt = File.GetLastWriteTimeUtc(path);
        await File.WriteAllTextAsync(path, "bbbb");
        File.SetLastWriteTimeUtc(path, modifiedAt);
        Assert.Throws<DocumentVersionConflictException>(() => DocumentFileStore.Save(path, expected, s => s.Write("cccc"u8)));
        Assert.Throws<DocumentVersionConflictException>(() => DocumentFileStore.Save(path, DocumentFileStore.MissingVersion, s => s.Write("cccc"u8)));
        expected = DocumentFileStore.GetVersion(path);
        var results = await Task.WhenAll(Task.Run(() => Commit("1111")), Task.Run(() => Commit("2222")));
        Assert.Single(results.Where(ok => ok));
        var saved = results[0] ? "1111" : "2222";
        Assert.Equal(saved, await File.ReadAllTextAsync(path));
        var current = DocumentFileStore.GetVersion(path);
        Assert.Throws<IOException>(() => DocumentFileStore.Save(path, current, stream =>
        {
            stream.Write("partial"u8);
            throw new IOException("simulated write failure");
        }));
        Assert.Equal(saved, await File.ReadAllTextAsync(path));
        Assert.Single(Directory.GetFiles(directory.Info.FullName));

        bool Commit(string payload)
        {
            try { DocumentFileStore.Save(path, expected, s => s.Write(System.Text.Encoding.UTF8.GetBytes(payload))); return true; }
            catch (DocumentVersionConflictException) { return false; }
        }
    }

    private static MindMapNode Read(string path)
    {
        using var stream = File.OpenRead(path);
        return MindMapDocumentCodec.FromPackage(stream);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition() && !timeout.IsCancellationRequested) await Task.Delay(15);
        Assert.True(condition(), "等待自动保存超时");
    }

    private static async Task OnUiAsync(Func<string, MainWindowViewModel, Task> run)
    {
        using var folder = new TemporaryDirectory();
        var session = EditorTestApplication.Session;
        await session.Dispatch(async () =>
        {
            await run(folder.Info.FullName, new MainWindowViewModel(null!, null!, folder.Info.FullName));
            return true;
        }, CancellationToken.None);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        internal DirectoryInfo Info { get; } = Directory.CreateTempSubdirectory("openmind-autosave-");
        public void Dispose() => Info.Delete(recursive: true);
    }

    private sealed class SavePicker(string path) : IMindMapFileService
    {
        public Task<MindMapFileSaveTarget?> PickSaveTargetAsync(MindMapFileFormat format, string name, CancellationToken token) =>
            Task.FromResult<MindMapFileSaveTarget?>(new(path, MindMapFileFormat.OpenMind));
        public Task<MindMapSaveChangesDecision> ConfirmSaveChangesAsync(string name, CancellationToken token) =>
            Task.FromResult(MindMapSaveChangesDecision.Cancel);
        public Task<IReadOnlyList<string>> PickDocumentPathsAsync(bool import) => throw new NotImplementedException();
        public Task<string?> OpenTextAsync(MindMapFileFormat format, CancellationToken token) => throw new NotImplementedException();
        public Task<byte[]?> OpenBinaryAsync(MindMapFileFormat format, CancellationToken token) => throw new NotImplementedException();
        public Task<string?> PickFolderAsync(CancellationToken token) => throw new NotImplementedException();
        public Task SaveTextAsync(MindMapFileFormat format, string content, CancellationToken token) => throw new NotImplementedException();
        public Task SaveBinaryAsync(MindMapFileFormat format, byte[] content, CancellationToken token) => throw new NotImplementedException();
    }
}
