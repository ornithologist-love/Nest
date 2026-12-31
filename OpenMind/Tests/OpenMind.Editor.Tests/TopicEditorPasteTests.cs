using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenMind.MindView.Controls;
using OpenMind.ViewModels;
using OpenMind.Views;
using SkiaSharp;
using Xunit;

namespace OpenMind.Editor.Tests;

[Collection("Avalonia")]
public sealed class TopicEditorPasteTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CtrlVAttachesImageAndKeepsEditingTheSameField(bool outline, bool note)
    {
        var session = EditorTestApplication.Session;
        await session.Dispatch(async () =>
        {
            using var directory = new TemporaryDirectory();
            var model = new MainWindowViewModel(null!, null!, directory.Info.FullName);
            var node = model.AddChild(model.Roots[0], "标题文字");
            node.Note = "备注文字";
            var original = note ? node.Note : node.Title;
            var owner = CreateEditor(model, outline);
            var window = new Window { Width = 1000, Height = 680, WindowDecorations = WindowDecorations.None, Content = owner };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                var input = GetInput();
                Assert.True(input.Focus());
                input.SelectionStart = 1;
                input.SelectionEnd = 3;
                var caret = input.CaretIndex;
                var clipboard = window.Clipboard!;
                var bytes = TopicClipboardTests.CreateImage(outline ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png);
                var path = Path.Combine(directory.Info.FullName, "图片.jpg");
                if (outline) await File.WriteAllBytesAsync(path, bytes);
                using var file = outline ? await window.StorageProvider.TryGetFileFromPathAsync(path) : null;
                using var stream = new MemoryStream(bytes);
                using var bitmap = outline ? null : new Bitmap(stream);
                if (outline)
                {
                    Assert.NotNull(file);
                    await clipboard.SetFilesAsync([file]);
                }
                else await clipboard.SetBitmapAsync(bitmap!);
                PressPaste();
                await WaitForAsync(() => node.Layout.Style.Asset is not null);
                if (outline) Assert.Equal(bytes, node.Layout.Style.Asset!.Bytes.ToArray());
                Dispatcher.UIThread.RunJobs();
                var restored = GetInput();
                Assert.True(restored.IsFocused);
                Assert.Equal(caret, restored.CaretIndex);
                Assert.Equal(1, restored.SelectionStart);
                Assert.Equal(3, restored.SelectionEnd);
                Assert.Equal(original, restored.Text);
                Assert.Equal("粘贴图片", model.StatusText);

                await clipboard.SetTextAsync("OK");
                PressPaste();
                await WaitForAsync(() => restored.Text == original[..1] + "OK" + original[3..]);
                Assert.Single(model.Roots[0].Children);
            }
            finally
            {
                await model.FlushAutomaticSavesAsync();
                await window.Clipboard!.ClearAsync();
                window.Close();
            }
            return true;

            MindMapTextBox GetInput() => Assert.Single(owner.GetVisualDescendants().OfType<MindMapTextBox>()
                .Where(editor => ReferenceEquals(editor.DataContext, node) && editor.AcceptsReturn == note));

            void PressPaste()
            {
                window.KeyPressQwerty(PhysicalKey.V, RawInputModifiers.Control);
                window.KeyReleaseQwerty(PhysicalKey.V, RawInputModifiers.Control);
            }
        }, CancellationToken.None);
    }

    // Anchor: OpenMind/manual.md#external-references
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public Task PastePathIntoBlankTitleCreatesOneUndoableReference(bool outline, bool quoted) =>
        EditorTestApplication.Session.Dispatch(async () =>
        {
            using var directory = new TemporaryDirectory();
            var model = new MainWindowViewModel(null!, null!, directory.Info.FullName);
            var node = model.AddChild(model.Root, "");
            var owner = CreateEditor(model, outline);
            var window = new Window { Width = 1000, Height = 680, Content = owner };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                var input = Assert.Single(owner.GetVisualDescendants().OfType<MindMapTextBox>(),
                    box => ReferenceEquals(box.DataContext, node) && !box.AcceptsReturn);
                Assert.True(input.Focus());
                var path = Path.Join(directory.Info.FullName, "VSM 检查工具.OMIND");
                await window.Clipboard!.SetTextAsync(quoted ? $"\"{path}\"" : path);
                window.KeyPressQwerty(PhysicalKey.V, RawInputModifiers.Control);
                window.KeyReleaseQwerty(PhysicalKey.V, RawInputModifiers.Control);
                await WaitForAsync(() => node.Title == "VSM 检查工具");
                Assert.Equal(path, Assert.Single(node.References).Target);
                Assert.Equal("VSM 检查工具", input.Text);
                model.Undo();
                Assert.Empty(node.Title);
                Assert.True(node.References.IsDefaultOrEmpty);
                model.Redo();
                Assert.Equal(path, Assert.Single(node.References).Target);
                return true;
            }
            finally
            {
                await model.FlushAutomaticSavesAsync();
                await window.Clipboard!.ClearAsync();
                window.Close();
            }
        }, CancellationToken.None);

    private static Control CreateEditor(MainWindowViewModel model, bool outline)
    {
        Binding Bind(string property, BindingMode mode = BindingMode.OneWay) => new(property) { Source = model, Mode = mode };
        if (outline)
        {
            var editor = new OutlineEditor { Controller = model, Roots = model.Roots };
            editor.Bind(OutlineEditor.SelectedNodesProperty, Bind(nameof(model.SelectedNodes)));
            editor.Bind(OutlineEditor.SelectedNodeProperty, Bind(nameof(model.SelectedNode), BindingMode.TwoWay));
            return editor;
        }
        else
        {
            var editor = new MindMapEditor { Controller = model, Roots = model.Roots };
            editor.Bind(MindMapEditor.SelectedNodesProperty, Bind(nameof(model.SelectedNodes)));
            editor.Bind(MindMapEditor.SelectedNodeProperty, Bind(nameof(model.SelectedNode), BindingMode.TwoWay));
            return editor;
        }
    }

    private static async Task WaitForAsync(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (!predicate() && !timeout.IsCancellationRequested) await Task.Delay(10);
        Assert.True(predicate(), "等待粘贴完成超时");
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public DirectoryInfo Info { get; } = Directory.CreateTempSubdirectory("openmind-edit-paste-");
        public void Dispose() => Info.Delete(recursive: true);
    }
}
