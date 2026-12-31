using System.IO.Compression;
using System.Text.Json;
using OpenMind.Services;

namespace OpenMind.MindView;

public static partial class MindMapDocumentCodec
{
    private const string ContentEntry = "content.json";
    private const int PackageVersion = 1;
    private const int MaxContentBytes = 32 * 1024 * 1024;
    private const int MaxImageBytes = 256 * 1024 * 1024;
    private sealed record PackageDocument(int Version, PackageTopic Root);
    private sealed record PackageTopic(
        string Title, string? Note, string? AccentColor, TopicLayout Layout, PackageTopic[]? Children);

    // Take an immutable snapshot on the editing thread. Avoid reading the editable node collection during packaging.
    private static (PackageDocument Document, Dictionary<string, PictureAsset> Images) CapturePackage(MindMapNode root, string? document = null)
    {
        var images = new Dictionary<string, PictureAsset>(StringComparer.Ordinal);
        PackageTopic Capture(MindMapNode node)
        {
            var layout = document == null ? node.Layout : TopicReference.AtDocument(node.Layout, document, saving: true);
            if (!layout.IsValid) throw new InvalidDataException(Tr("error.invalidStyle"));
            if (layout.Style.Picture != null)
            {
                var asset = PictureAsset.For(layout.Style);
                images.TryAdd(asset.Path, asset);
                layout = layout with { Style = layout.Style with { Picture = asset.Path, Asset = null } };
            }
            return new PackageTopic(node.Title, node.Note.Length == 0 ? null : node.Note,
                string.IsNullOrEmpty(node.AccentColor) ? null : node.AccentColor, layout,
                node.Children.Count == 0 ? null : node.Children.Select(Capture).ToArray());
        }

        return (new PackageDocument(PackageVersion, Capture(root)), images);
    }

    // Use the same encoding and decoding for the clipboard and files, including images.
    internal static byte[] ToPackage(MindMapNode root)
    {
        var (document, images) = CapturePackage(root);
        using var stream = new MemoryStream();
        WritePackage(stream, document, images);
        return stream.ToArray();
    }

    public static Task SavePackageAsync(string filePath, MindMapNode root)
    {
        var write = CapturePackageWriter(root, filePath);
        return Task.Run(() => DocumentFileStore.Save(filePath, null, write));
    }

    internal static Action<Stream> CapturePackageWriter(MindMapNode root, string? filePath = null)
    {
        var (document, images) = CapturePackage(root, filePath);
        return output => WritePackage(output, document, images);
    }

    private static void WritePackage(Stream output, PackageDocument document, Dictionary<string, PictureAsset> images)
    {
        using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        var content = JsonSerializer.SerializeToUtf8Bytes(document, PackageOptions);
        if (content.Length > MaxContentBytes) throw new InvalidDataException(Tr("error.bodyTooLarge"));
        using (var json = archive.CreateEntry(ContentEntry, CompressionLevel.Optimal).Open())
            json.Write(content);
        var budget = MaxImageBytes;
        foreach (var (path, image) in images)
        {
            var bytes = image.Bytes.Span;

            budget -= bytes.Length;
            if (budget < 0) throw new InvalidDataException(Tr("error.imagesTooLarge"));
            using var entry = archive.CreateEntry(path, CompressionLevel.NoCompression).Open();
            entry.Write(bytes);
        }
    }

    public static MindMapNode FromPackage(Stream stream) => FromPackage(stream, null);

    internal static MindMapNode FromPackage(Stream stream, string? documentPath)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        var document = ReadPackageDocument(archive);
        var images = new Dictionary<string, PictureAsset>(StringComparer.Ordinal);
        var budget = MaxImageBytes;
        MindMapNode Restore(PackageTopic topic)
        {
            if (topic?.Title is null || !topic.Layout.IsValid)
                throw new InvalidDataException(Tr("error.nodeCorrupt"));
            var layout = documentPath == null ? topic.Layout : TopicReference.AtDocument(topic.Layout, documentPath, saving: false);
            if (layout.Style.Picture is { } path)
            {
                if (!images.TryGetValue(path, out var image))
                {
                    // Access only images in the package. Do not extract them to disk or resolve external paths.
                    var legacy = System.Text.RegularExpressions.Regex.IsMatch(path, @"\Aimages/[1-9][0-9]{0,9}\.png\z");
                    if (!legacy && !System.Text.RegularExpressions.Regex.IsMatch(path, @"\Aresources/[0-9a-f]{64}\.(png|jpg|webp|gif|bmp)\z"))
                        throw new InvalidDataException(Tr("error.imagePath"));
                    var bytes = ReadPackageEntry(archive, path, Math.Min(PictureAsset.Limit, budget));
                    budget -= bytes.Length;
                    image = Controls.TopicPictures.Import(bytes);
                    if (!legacy && image.Path != path) throw new InvalidDataException(Tr("error.imageMismatch"));
                    images.Add(path, image);
                }
                layout = layout with { Style = layout.Style.WithPicture(image) };
            }
            var node = new MindMapNode(topic.Title)
            {
                Note = topic.Note ?? string.Empty, AccentColor = topic.AccentColor ?? string.Empty, Layout = layout
            };
            if (topic.Children != null)
                foreach (var child in topic.Children) node.Children.Add(Restore(child));
            return node;
        }

        return Restore(document.Root);
    }

    public static string ReadPackageTitle(string filePath)
    {
        using var archive = ZipFile.OpenRead(filePath);
        return ReadPackageDocument(archive).Root.Title;
    }

    private static PackageDocument ReadPackageDocument(ZipArchive archive)
    {
        var content = ReadPackageEntry(archive, ContentEntry, MaxContentBytes);
        try
        {
            var document = JsonSerializer.Deserialize<PackageDocument>(content, PackageOptions);
            if (document?.Root?.Title is null) throw new InvalidDataException(Tr("error.missingCenter"));
            if (document.Version != PackageVersion) throw new InvalidDataException(Tr("error.unsupportedVersion"));
            return document;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(Tr("error.bodyCorrupt"), ex);
        }
    }

    private static byte[] ReadPackageEntry(ZipArchive archive, string name, int limit)
    {
        var entry = archive.GetEntry(name) ?? throw new InvalidDataException(Tr("error.missingEntry", name));
        if (entry.Length <= 0 || entry.Length > limit)
            throw new InvalidDataException(Tr("error.entrySize", name));
        var bytes = new byte[(int)entry.Length];
        using var stream = entry.Open();
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException(Tr("error.entryLength", name));
        return bytes;
    }
}
