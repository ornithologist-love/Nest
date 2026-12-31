using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenMind.Formats.XMind;
using OpenMind.MindView.Controls;

namespace OpenMind.MindView;

public static partial class MindMapDocumentCodec
{
    internal static MindMapNode ReadXMind(string path)
    {
        using var stream = File.OpenRead(path);
        return ImportTopic(XmindDocumentParser.Parse(stream, path).RootTopic);
    }

    public static MindMapNode FromXMind(byte[] xmind)
    {
        using var stream = new MemoryStream(xmind, writable: false);
        return ImportTopic(XmindDocumentParser.Parse(stream).RootTopic);
    }

    private static MindMapNode ImportTopic(XmindTopicNode root)
    {
        var images = new Dictionary<byte[], PictureAsset>();
        int remaining = MaxImageBytes, boundaryId = 0;
        // XMind splits boundaries spanning independent topics into multiple masters. Map shared IDs from the extension to the ID space for this import.
        var savedGroups = new Dictionary<int, int>();
        int RestoreGroup(int savedId)
        {
            if (savedId == 0) return 0;
            if (!savedGroups.TryGetValue(savedId, out var id))
                savedGroups.Add(savedId, id = ++boundaryId);
            return id;
        }

        MindMapNode ConvertNode(XmindTopicNode source)
        {
            var visual = source.Visual;
            var shape = visual?.Shape?.Split('.').Last().ToLowerInvariant() switch
            {
                "rect" or "rectangle" => TopicShape.Rectangle,
                "roundedrect" or "roundedrectangle" => TopicShape.Rounded,
                "ellipse" or "pill" => TopicShape.Capsule,
                "circle" or "compact" when visual?.Shape?.Contains(".circle", StringComparison.OrdinalIgnoreCase) == true => TopicShape.Circle,
                "diamond" => TopicShape.Diamond,
                "hexagon" => TopicShape.Hexagon,
                "underline" => TopicShape.Underline,
                "noborder" or "none" => TopicShape.Plain,
                _ when visual?.Fill != null => TopicShape.Rounded,
                _ => TopicShape.Auto
            };
            var arrangement = source.Structure?.Replace("org.xmind.ui.", "").ToLowerInvariant() switch
            {
                "map" or "map.clockwise" or "map.anticlockwise" or "map.unbalanced" => MapArrangement.BothSides,
                "logic.left" or "tree.left" => MapArrangement.Left,
                "org-chart.up" or "logic.up" => MapArrangement.Up,
                "org-chart.down" or "logic.down" or "org-chart" => MapArrangement.Down,
                "map.vertical" => MapArrangement.TopAndBottom,
                _ => MapArrangement.Right
            };
            var layout = new TopicLayout(Collapsed: source.Collapsed, Arrangement: arrangement,
                OffsetX: source.X ?? 0, OffsetY: source.Y ?? 0, Line: LineFor(visual, BranchLine.Curve),
                Style: new TopicStyle(Shape: shape, Visual: visual));
            if (TryReadLayout(source.LayoutJson, out var saved))
                layout = saved with { BoundaryId = RestoreGroup(saved.BoundaryId) };
            if (source.Floating)
                layout = layout with { Floating = true, Anchor = null,
                    OffsetX = source.X ?? layout.OffsetX, OffsetY = source.Y ?? layout.OffsetY };
            if (source.MasterBoundary is { } master && layout.BoundaryId == 0)
            {
                var look = (layout.Style.Visual ?? new TopicVisual()) with { Boundary = master };
                layout = layout with { BoundaryId = ++boundaryId, Style = layout.Style with { Visual = look } };
            }
            if (source.Image is { } bytes)
            {
                if (!images.TryGetValue(bytes, out var picture))
                {

                    picture = TopicPictures.Import(bytes);
                    remaining -= picture.Bytes.Length;
                    if (remaining < 0) throw new InvalidDataException(Tr("error.imageBudget"));
                    images.Add(bytes, picture);
                }
                layout = layout with { Style = layout.Style.WithPicture(picture) };
            }
            var node = new MindMapNode(source.Title) { Note = source.Note, Layout = layout };
            foreach (var child in source.Children) node.Children.Add(ConvertNode(child));
            foreach (var range in source.Boundaries)
            {
                var rangeId = 0;
                for (var index = range.Start; index <= range.End; index++)
                {
                    var branch = node.Children[index];
                    if (branch.Layout.BoundaryId != 0) continue;
                    if (rangeId == 0) rangeId = ++boundaryId;
                    var style = branch.Layout.Style;
                    var look = (style.Visual ?? new TopicVisual()) with { Boundary = range.Style };
                    branch.Layout = branch.Layout with { BoundaryId = rangeId, Style = style with { Visual = look } };
                }
            }
            return node;
        }
        return ConvertNode(root);
    }

    internal static BranchLine LineFor(TopicVisual? visual, BranchLine fallback) =>
        visual?.LineClass?.Split('.').Last().ToLowerInvariant() switch
        {
            "straight" or "line" => BranchLine.Straight,
            "elbow" or "fold" => BranchLine.Elbow,
            "roundedelbow" => BranchLine.RoundedElbow,
            "roundedfold" => BranchLine.RoundedFold,
            "curve" or "curved" => BranchLine.Curve,
            _ => fallback
        };

    public static byte[] ToXMind(MindMapNode root)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            var files = new JsonObject { ["content.json"] = new JsonObject(), ["metadata.json"] = new JsonObject() };
            var images = new HashSet<string>();
            var layers = new JsonArray();
            static JsonObject Boundary(string range, BoundaryVisual? style)
            {
                var result = new JsonObject { ["id"] = CreateId(), ["range"] = range };
                if (style != null)
                    result["style"] = new JsonObject { ["id"] = CreateId(), ["properties"] = new JsonObject
                    {
                        ["svg:fill"] = style.Fill, ["line-color"] = style.Line,
                        ["line-pattern"] = style.Pattern, ["line-width"] = style.Width
                    }};
                return result;
            }

            JsonObject Topic(MindMapNode node)
            {
                var layout = node.Layout;
                var style = layout.Style;
                var v = style.Visual;
                var result = new JsonObject { ["id"] = CreateId(), ["class"] = v?.Role ?? "topic", ["title"] = node.Title };
                if (v?.Markers is { Length: > 0 } markers)
                    result["markers"] = new JsonArray(markers.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .Select(id => new JsonObject { ["markerId"] = id }).ToArray<JsonNode>());
                if (node == root || layout.Floating) layers.Add(result["id"]!.ToString());
                if (layout.Floating) result["position"] = new JsonObject { ["x"] = layout.OffsetX, ["y"] = layout.OffsetY };
                var attached = node.Children.Where(c => !c.Layout.Floating).ToArray();
                var detached = node.Children.Where(c => c.Layout.Floating).ToArray();
                var ranges = new JsonArray();
                if (layout.Floating && layout.BoundaryId > 0)
                    ranges.Add(Boundary("master", v?.Boundary));
                for (var start = 0; start < attached.Length; start++)
                {
                    var branch = attached[start].Layout;
                    if (branch.BoundaryId == 0) continue;
                    var end = start;
                    while (end + 1 < attached.Length && attached[end + 1].Layout.BoundaryId == branch.BoundaryId) end++;
                    ranges.Add(Boundary($"({start},{end})", branch.Style.Visual?.Boundary));
                    start = end;
                }
                if (ranges.Count != 0) result["boundaries"] = ranges;
                if (node == root || layout.Floating)
                    result["structureClass"] = "org.xmind.ui." + (layout.Arrangement switch
                    {
                        MapArrangement.Left => "logic.left", MapArrangement.BothSides => "map",
                        MapArrangement.Down => "org-chart.down", MapArrangement.Up => "org-chart.up",
                        MapArrangement.TopAndBottom => "map.vertical", _ => "logic.right"
                    });
                if (layout.Collapsed) result["branch"] = "folded";
                if (node.Note.Length != 0)
                    result["notes"] = new JsonObject { ["plain"] = new JsonObject { ["content"] = node.Note } };
                if (style.Picture != null)
                {
                    var asset = PictureAsset.For(style);
                    var path = asset.Path;
                    if (images.Add(path))
                    {
                        using var stream = zip.CreateEntry(path, CompressionLevel.NoCompression).Open();
                        stream.Write(asset.Bytes.Span);
                        files[path] = new JsonObject();
                    }
                    var image = new JsonObject { ["src"] = "xap:" + path };
                    if (v?.ImageWidth is { } w) image["width"] = w;
                    if (v?.ImageHeight is { } h) image["height"] = h;
                    result["image"] = image;
                }
                // The native extension stores only editor metadata. Store each image just once in the resource directory.
                result["openMindLayout"] = JsonSerializer.SerializeToNode(layout with { Style = style.WithPicture(null) }, LayoutOptions);
                var properties = new JsonObject();
                void Set(string name, string? value) { if (value != null) properties[name] = value; }
                static string? Pt(double? number) => number == null ? null : FormattableString.Invariant($"{number}pt");
                Set("svg:fill", v?.Fill);
                Set("fo:color", v?.Text);
                Set("fo:font-family", v?.FontFamily);
                Set("fo:font-size", Pt(v?.FontSize));
                Set("fo:font-weight", v?.FontWeight);
                Set("fo:font-style", v?.FontStyle);
                Set("fo:text-align", v?.Alignment);
                Set("border-line-width", Pt(v?.BorderWidth));
                Set("border-line-color", v?.Border);
                Set("border-line-pattern", v?.BorderPattern);
                if (v?.AlignLevels == true) Set("alignment-by-level", "actived");
                Set("line-color", v?.LineColor);
                Set("line-width", Pt(v?.LineWidth));
                Set("line-pattern", v?.LinePattern ?? (root.Layout.Line == BranchLine.Dashed ? "dash" : "solid"));
                Set("line-class", v?.LineClass ?? "org.xmind.branchConnection." + (root.Layout.Line switch
                {
                    BranchLine.Straight => "straight", BranchLine.Elbow => "elbow",
                    BranchLine.RoundedElbow => "roundedElbow", BranchLine.RoundedFold => "roundedfold", _ => "curve"
                }));
                Set("shape-class", v?.Shape ?? (style.Shape switch
                {
                    TopicShape.Rectangle => "org.xmind.topicShape.rect", TopicShape.Capsule => "org.xmind.topicShape.ellipse",
                    TopicShape.Plain => "org.xmind.topicShape.noBorder", TopicShape.Underline => "org.xmind.topicShape.underline",
                    TopicShape.Circle => "org.xmind.topicShape.circle", TopicShape.Diamond => "org.xmind.topicShape.diamond",
                    TopicShape.Hexagon => "org.xmind.topicShape.hexagon", TopicShape.Auto => null, _ => "org.xmind.topicShape.roundedRect"
                }));
                result["style"] = new JsonObject { ["id"] = CreateId(), ["properties"] = properties };
                if (node.Children.Count > 0)
                {
                    var groups = new JsonObject();
                    if (attached.Length > 0) groups["attached"] = new JsonArray(attached.Select(Topic).ToArray<JsonNode>());
                    if (detached.Length > 0) groups["detached"] = new JsonArray(detached.Select(Topic).ToArray<JsonNode>());
                    result["children"] = groups;
                }
                return result;
            }
            var sheet = new JsonObject
            {
                ["id"] = CreateId(), ["class"] = "sheet", ["title"] = GetTitle(root), ["rootTopic"] = Topic(root), ["arrangeableLayerOrder"] = layers
            };
            if (root.Layout.Style.Visual?.Canvas is { } canvas)
                sheet["style"] = new JsonObject { ["id"] = CreateId(), ["properties"] = new JsonObject { ["svg:fill"] = canvas } };
            WriteArchiveEntry(zip, "content.json", new JsonArray(sheet).ToJsonString(PackageOptions));
            WriteArchiveEntry(zip, "metadata.json", """{"dataStructureVersion":3,"creator":{"name":"OpenMind"}}""");
            WriteArchiveEntry(zip, "manifest.json", new JsonObject { ["file-entries"] = files }.ToJsonString());
        }
        return output.ToArray();
    }
}
