using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Skia;
using OpenMind.MindView;
using OpenMind.Services;
using SkiaSharp;
using Xunit;

namespace OpenMind.Editor.Tests;

[Collection("Avalonia")]
public sealed class TopicClipboardTests
{
    [Fact]
    public Task PastingExplorerFilePreservesOriginalJpegEvenWhenTextIsPresent() => WithClipboard(async (window, clipboard, directory) =>
    {
        var bytes = CreateImage(SKEncodedImageFormat.Jpeg);
        var path = Path.Combine(directory, "示例图片.JPEG");
        await File.WriteAllBytesAsync(path, bytes);
        using var file = await window.StorageProvider.TryGetFileFromPathAsync(path);
        Assert.NotNull(file);
        var item = DataTransferItem.CreateFile(file);
        item.SetText(path);
        var data = new DataTransfer();
        data.Add(item);
        await clipboard.SetDataAsync(data);

        var (branches, picture) = await TopicClipboard.ReadAsync(clipboard);
        Assert.Empty(branches);
        Assert.NotNull(picture);
        Assert.EndsWith(".jpg", picture.Path);
        Assert.Equal(bytes, picture.Bytes.ToArray());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
    });

    [Fact]
    public Task PastingBitmapStillWorksAndNativeTopicsTakePriorityOverText() => WithClipboard(async (_, clipboard, _) =>
    {
        using var stream = new MemoryStream(CreateImage(SKEncodedImageFormat.Png));
        using var bitmap = new Bitmap(stream);
        await clipboard.SetBitmapAsync(bitmap);
        var imagePaste = await TopicClipboard.ReadAsync(clipboard);
        Assert.Empty(imagePaste.Branches);
        Assert.NotNull(imagePaste.Picture);
        Assert.EndsWith(".png", imagePaste.Picture.Path);

        const string title = "[主题](https://example.com/)";
        await TopicClipboard.WriteAsync(clipboard, [new MindMapNode(title) { Note = "原生备注" }]);
        var topicPaste = await TopicClipboard.ReadAsync(clipboard);
        Assert.Null(topicPaste.Picture);
        var node = Assert.Single(topicPaste.Branches);
        Assert.Equal(title, node.Title);
        Assert.Equal("原生备注", node.Note);
    });

    [Fact]
    public Task MultiplePicturesAreRejectedAndNonImageFilesAreNotImported() => WithClipboard(async (window, clipboard, directory) =>
    {
        var firstPath = Path.Combine(directory, "first.png");
        var secondPath = Path.Combine(directory, "second.webp");
        var unrelatedPath = Path.Combine(directory, "note.txt");
        await File.WriteAllBytesAsync(firstPath, CreateImage(SKEncodedImageFormat.Png));
        await File.WriteAllBytesAsync(secondPath, CreateImage(SKEncodedImageFormat.Webp));
        await File.WriteAllTextAsync(unrelatedPath, "不是图片");
        using var first = await window.StorageProvider.TryGetFileFromPathAsync(firstPath);
        using var second = await window.StorageProvider.TryGetFileFromPathAsync(secondPath);
        using var unrelated = await window.StorageProvider.TryGetFileFromPathAsync(unrelatedPath);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotNull(unrelated);
        await clipboard.SetFilesAsync([first, second]);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => TopicClipboard.ReadAsync(clipboard));
        Assert.Contains("一张图片", error.Message);

        await clipboard.SetFilesAsync([unrelated]);
        var paste = await TopicClipboard.ReadAsync(clipboard);
        Assert.Empty(paste.Branches);
        Assert.Null(paste.Picture);

        await clipboard.SetTextAsync("- 普通文本\n  - 子主题");
        paste = await TopicClipboard.ReadAsync(clipboard);
        Assert.Null(paste.Picture);
        Assert.Equal("子主题", Assert.Single(Assert.Single(paste.Branches).Children).Title);
    });

    internal static byte[] CreateImage(SKEncodedImageFormat format)
    {
        using var bitmap = new SKBitmap(16, 12);
        bitmap.Erase(SKColors.OrangeRed);
        using var encoded = bitmap.Encode(format, 88);
        return encoded.ToArray();
    }

    private static async Task WithClipboard(Func<Window, IClipboard, string, Task> test)
    {
        var session = EditorTestApplication.Session;
        await session.Dispatch(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("openmind-clipboard-");
            var window = new Window();
            try
            {
                Assert.NotNull(window.Clipboard);
                await test(window, window.Clipboard, directory.FullName);
                await window.Clipboard.ClearAsync();
                return true;
            }
            finally
            {
                window.Close();
                directory.Delete(recursive: true);
            }
        }, CancellationToken.None);
    }
}
