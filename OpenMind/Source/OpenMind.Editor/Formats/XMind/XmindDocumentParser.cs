using System.Globalization;
using System.IO.Compression;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

namespace OpenMind.Formats.XMind;

public static partial class XmindDocumentParser
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true, MaxDepth = 512,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task<XmindDocumentResult> ParseFileAsync(string xmindFilePath, CancellationToken cancellationToken = default)
    {
        var file = new FileInfo(xmindFilePath);
        return await Task.Run(() =>
        {
            using var stream = file.OpenRead();
            return Parse(stream, file.FullName, cancellationToken);
        }, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<(XmindDocumentResult Result, string OutputFilePath)> ParseToDirectoryAsync(
        string xmindFilePath, string? outputDirectory = null, CancellationToken cancellationToken = default)
    {
        var result = await ParseFileAsync(xmindFilePath, cancellationToken).ConfigureAwait(false);
        var folder = string.IsNullOrWhiteSpace(outputDirectory) ? Directory.GetCurrentDirectory() : outputDirectory;
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Path.GetFileNameWithoutExtension(result.FileName) + ".json");
        await File.WriteAllTextAsync(path, result.CleanJson, cancellationToken).ConfigureAwait(false);
        return (result, path);
    }

    public static XmindDocumentResult Parse(Stream input, string path = "", CancellationToken token = default)
    {
        using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        var json = archive.GetEntry("content.json");
        var version = 1;
        JsonObject sheet;
        if (json != null)
        {
            sheet = Sheet(Read(json, 32 << 20));
            version = archive.GetEntry("metadata.json") is { } meta &&
                int.TryParse(JsonNode.Parse(Read(meta, 1 << 20))?["dataStructureVersion"]?.ToString(), out var v)
                ? Math.Max(2, v) : 2;
        }
        else sheet = XmlSheet(archive);
        var root = Build(sheet, archive, token);
        return new(path, Path.GetFileName(path), input.Length, version,
            json == null ? "v1 (content.xml)" : $"v{version} (content.json)", root,
            sheet.ToJsonString(JsonOptions), XmindDocumentResult.BuildMarkdownOutline(root),
            root.CountNodes(), root.GetMaxDepth());
    }

    public static string ReadTitle(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        var sheet = archive.GetEntry("content.json") is { } json ? Sheet(Read(json, 32 << 20)) : XmlSheet(archive);
        return sheet["rootTopic"]?["title"]?.ToString() ?? "";
    }

    public static XmindTopicNode ParseJson(string json) =>
        Build(Sheet(System.Text.Encoding.UTF8.GetBytes(json)), null, default);

    private static JsonObject Sheet(byte[] bytes)
    {
        var data = JsonNode.Parse(bytes, documentOptions: new JsonDocumentOptions { MaxDepth = 512 });
        return (data is JsonArray sheets ? sheets.FirstOrDefault() : data) as JsonObject
            ?? throw new InvalidDataException(Tr("xmind.missingSheet"));
    }

    private static byte[] Read(ZipArchiveEntry entry, int limit)
    {
        if (entry.Length <= 0 || entry.Length > limit) throw new InvalidDataException(Tr("xmind.entrySize", entry.FullName));
        using var input = entry.Open();
        var result = new byte[(int)entry.Length];
        input.ReadExactly(result);
        if (input.ReadByte() >= 0) throw new InvalidDataException(Tr("xmind.entryLength"));
        return result;
    }

    private static XmindTopicNode Build(JsonObject sheet, ZipArchive? archive, CancellationToken token)
    {
        var theme = sheet["theme"] as JsonObject;
        var canvas = sheet["style"]?["properties"]?["svg:fill"] ?? theme?["map"]?["properties"]?["svg:fill"];
        var pictures = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var remaining = 128 << 20;
        byte[]? Picture(string? source)
        {
            if (archive == null || string.IsNullOrEmpty(source)) return null;
            var name = Uri.UnescapeDataString(source.StartsWith("xap:", StringComparison.OrdinalIgnoreCase)
                ? source[4..] : source).TrimStart('/');
            if (!name.StartsWith("resources/", StringComparison.OrdinalIgnoreCase) &&
                !name.StartsWith("attachments/", StringComparison.OrdinalIgnoreCase)) return null;
            if (name.Contains('\\') || name.Split('/').Contains("..")) return null;
            if (pictures.TryGetValue(name, out var cached)) return cached;
            if (archive.GetEntry(name) is not { } entry) return null;
            var bytes = Read(entry, Math.Min(remaining, 32 << 20));
            remaining -= bytes.Length;
            return pictures[name] = bytes;
        }

        var layers = new Dictionary<string, int>();
        if (sheet["arrangeableLayerOrder"] is JsonArray order)
            foreach (var id in order.OfType<JsonValue>()) layers.TryAdd(id.ToString(), layers.Count);
        XmindTopicNode Topic(JsonObject topic, int level, TopicVisual? parent, string? kind = null)
        {
            token.ThrowIfCancellationRequested();
            var role = kind ?? (level == 0 ? "centralTopic" : level == 1 ? "mainTopic" : "subTopic");
            var defaults = theme?[role]?["properties"] as JsonObject;
            var special = topic["class"]?.ToString() is "importantTopic" or "minorTopic" or "expiredTopic"
                ? topic["class"]!.ToString() : null;
            var roleStyle = special == null ? null : theme?[special]?["properties"] as JsonObject;
            var local = topic["style"]?["properties"] as JsonObject;
            var image = topic["image"] as JsonObject;
            var src = (image?["src"] ?? image?["xhtml:src"])?.ToString();
            string? Property(string key)
            {
                var value = (local?[key] ?? roleStyle?[key] ?? defaults?[key])?.ToString();
                return value is "inherited" or "inherit" or "" ? null : value;
            }
            var visual = new TopicVisual(
                Property("fill-pattern") == "none" ? "transparent" : Property("svg:fill"),
                Property("fo:color"), Property("border-line-color"), Number(Property("border-line-width"), 12),
                Property("fo:font-family"), Number(Property("fo:font-size"), 144), Property("fo:font-weight"),
                Property("fo:font-style"), Property("fo:text-align"), Property("shape-class"),
                Property("line-color") ?? parent?.LineColor, Number(Property("line-width"), 12) ?? parent?.LineWidth,
                Property("line-class") ?? parent?.LineClass, Property("line-pattern") ?? parent?.LinePattern,
                level == 0 ? canvas?.ToString() : null,
                Number(image?["width"]?.ToString(), 4096), Number(image?["height"]?.ToString(), 4096),
                Property("border-line-pattern"), special,
                topic["markers"] is JsonArray markers ? string.Join(" ", markers.OfType<JsonObject>()
                    .Select(m => m["markerId"]?.ToString()).Where(id => !string.IsNullOrWhiteSpace(id))) : null,
                Property("alignment-by-level") == "actived");
            var node = new XmindTopicNode
            {
                Title = topic["title"]?.ToString() ?? "",
                Note = topic["notes"]?["plain"]?["content"]?.ToString() ?? "",
                Structure = topic["structureClass"]?.ToString(),
                Collapsed = topic["branch"]?.ToString() == "folded",
                LayoutJson = topic["openMindLayout"]?.ToJsonString(),
                Visual = visual == new TopicVisual() ? null : visual,
                ImageSource = src, Image = Picture(src),
                X = Coordinate(topic["position"]?["x"]), Y = Coordinate(topic["position"]?["y"]),
                Floating = kind == "floatingTopic"
            };
            foreach (var group in new[] { "attached", "detached" })
                if (topic["children"]?[group] is JsonArray children)
                    foreach (var child in group == "detached"
                        ? children.OfType<JsonObject>().OrderBy(c => layers.GetValueOrDefault(c["id"]?.ToString() ?? "", int.MaxValue))
                        : children.OfType<JsonObject>())
                        node.Children.Add(Topic(child, level + 1, visual, group == "detached" ? "floatingTopic" : null));
            if (topic["boundaries"] is JsonArray boundaries)
            {
                var common = theme?["boundary"]?["properties"] as JsonObject;
                foreach (var boundary in boundaries.OfType<JsonObject>())
                {
                    var own = boundary["style"]?["properties"] as JsonObject;
                    string? Value(string name) => (own?[name] ?? common?[name])?.ToString();
                    var border = new BoundaryVisual(Value("svg:fill"), Value("line-color"),
                        Number(Value("line-width"), 12), Value("line-pattern"));
                    var range = boundary["range"]?.ToString();
                    if (range == "master") { node.MasterBoundary = border; continue; }
                    var pair = range?.Trim('(', ')').Split(',');
                    if (pair?.Length != 2 || !int.TryParse(pair[0], out var first) || !int.TryParse(pair[1], out var last)
                        || first < 0 || last < first || last >= node.Children.Count || node.Children[last].Floating) continue;
                    node.Boundaries.Add(new(first, last, border));
                }
            }
            return node;
        }
        return Topic(sheet["rootTopic"] as JsonObject ?? throw new InvalidDataException(Tr("xmind.missingRoot")), 0, null);
    }

    private static double? Coordinate(JsonNode? value) =>
        double.TryParse(value?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
            && Math.Abs(n) <= 1_000_000 ? n : null;

    private static double? Number(string? text, double max)
    {
        if (text == null) return null;
        if (text.EndsWith("pt") || text.EndsWith("px")) text = text[..^2];
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
            && n >= 0 && n <= max ? n : null;
    }
}
