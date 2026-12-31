using System.Text;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using OpenMind.MindView;
using OpenMind.MindView.Controls;

namespace OpenMind.Services;

internal static class TopicClipboard
{
    private static readonly DataFormat<byte[]> Topics = DataFormat.CreateBytesApplicationFormat("omind-topics");

    public static async Task WriteAsync(IClipboard clipboard, MindMapNode[] branches)
    {
        var text = new StringBuilder();
        void WriteTitle(MindMapNode node, int depth)
        {
            if (text.Length > 0) text.AppendLine();
            text.Append('\t', depth).Append(node.Title);
            foreach (var child in node.Children) WriteTitle(child, depth + 1);
        }
        foreach (var branch in branches) WriteTitle(branch, 0);

        // Other apps can paste the outline directly. Between mind map windows, prefer native data with notes, styles, and images.
        var item = DataTransferItem.CreateText(text.ToString());
        item.Set(Topics, MindMapDocumentCodec.ToPackage(new MindMapNode("", branches)));
        var data = new DataTransfer();
        data.Add(item);
        await clipboard.SetDataAsync(data);
        await clipboard.FlushAsync();
    }

    public static async Task<(MindMapNode[] Branches, PictureAsset? Picture)> ReadAsync(IClipboard clipboard)
    {
        using var data = await clipboard.TryGetDataAsync();
        if (data is null) return ([], null);
        if (await data.TryGetValueAsync(Topics) is { } bytes)
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var document = await Task.Run(() => MindMapDocumentCodec.FromPackage(stream));
            return (document.Children.ToArray(), null);
        }
        if (await ReadPictureAsync(data) is { } picture) return ([], picture);
        var text = await data.TryGetTextAsync();
        if (!string.IsNullOrWhiteSpace(text)) return (MindMapDocumentCodec.TryReadMarkdownBranches(text) ?? ReadOutline(text), null);
        return ([], null);
    }

    // When editing text, paste only plain text even from native topics. Do not insert branches or attachments into the current node.
    public static async Task<(PictureAsset? Picture, string? Text)> ReadForEditorAsync(IClipboard clipboard)
    {
        using var data = await clipboard.TryGetDataAsync();
        if (data is null) return (null, null);
        if (!data.Formats.Contains(Topics) && await ReadPictureAsync(data) is { } picture) return (picture, null);
        return (null, await data.TryGetTextAsync());
    }

    private static async Task<PictureAsset?> ReadPictureAsync(IAsyncDataTransfer data)
    {
        // File Explorer copies a file list, not a bitmap. Prefer the original image over any file name or thumbnail supplied alongside it.
        if (await data.TryGetFilesAsync() is { Length: > 0 } items)
        {
            try
            {
                var images = items.OfType<IStorageFile>().Where(file => TopicPictures.IsSupportedFileName(file.Name)).ToArray();
                if (images.Length > 1) throw new InvalidDataException(Tr("error.oneImage"));
                if (images.Length == 1)
                {
                    await using var stream = await images[0].OpenReadAsync();
                    return await Task.Run(() => TopicPictures.Import(stream));
                }
            }
            finally
            {
                foreach (var item in items) item.Dispose();
            }
        }

        using var bitmap = await data.TryGetBitmapAsync();
        if (bitmap is not null)
        {
            if ((long)bitmap.PixelSize.Width * bitmap.PixelSize.Height > 50_000_000)
                throw new InvalidDataException(Tr("error.imageTooLarge"));
            using var png = new MemoryStream();
            bitmap.Save(png, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
            png.Position = 0;
            return await Task.Run(() => TopicPictures.Import(png));
        }
        return null;
    }

    // Each non-empty line is a topic. Use an indentation stack to identify parent-child relationships, accepting both spaces and Tab.
    private static MindMapNode[] ReadOutline(string text)
    {
        var root = new MindMapNode("");
        var stack = new Stack<(int Indent, MindMapNode Topic)>();
        stack.Push((-1, root));
        using var lines = new StringReader(text);
        while (lines.ReadLine() is { } line)
        {
            var title = line.Trim();
            if (title.Length == 0) continue;
            var indent = 0;
            foreach (var ch in line)
            {
                if (!char.IsWhiteSpace(ch)) break;
                indent += ch == '\t' ? 4 : 1;
            }
            while (stack.Peek().Indent >= indent) stack.Pop();
            if (stack.Count > 250) throw new InvalidDataException(Tr("error.pasteTooDeep"));
            var topic = new MindMapNode(title);
            stack.Peek().Topic.Children.Add(topic);
            stack.Push((indent, topic));
        }
        return root.Children.ToArray();
    }
}
