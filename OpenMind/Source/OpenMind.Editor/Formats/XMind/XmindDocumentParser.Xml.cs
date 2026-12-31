using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

namespace OpenMind.Formats.XMind;

public static partial class XmindDocumentParser
{
    // Convert legacy XML to the same sheet structure first so style inheritance and attachment parsing share the same code path.
    private static JsonObject XmlSheet(ZipArchive archive)
    {
        static XDocument Load(ZipArchiveEntry entry)
        {
            using var stream = new MemoryStream(Read(entry, 32 << 20));
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            return XDocument.Load(reader);
        }
        static XElement? Child(XElement e, string name) => e.Elements().FirstOrDefault(c => c.Name.LocalName == name);
        var content = Load(archive.GetEntry("content.xml") ?? throw new InvalidDataException(Tr("xmind.missingBody")));
        var styles = new Dictionary<string, JsonObject>();
        var theme = new JsonObject();
        if (archive.GetEntry("styles.xml") is { } entry)
        {
            var doc = Load(entry);
            foreach (var style in doc.Descendants().Where(e => e.Name.LocalName == "style"))
            {
                if (style.Attribute("id") is not { } id) continue;
                var props = new JsonObject();
                foreach (var a in style.Elements().Attributes().Where(a => !a.IsNamespaceDeclaration))
                {
                    var prefix = a.Name.Namespace == XNamespace.None ? null : style.GetPrefixOfNamespace(a.Name.Namespace);
                    props[prefix is "fo" or "svg" ? prefix + ":" + a.Name.LocalName : a.Name.LocalName] = a.Value;
                }
                styles[id.Value] = new JsonObject { ["properties"] = props };
            }
            foreach (var item in doc.Descendants().Where(e => e.Name.LocalName == "default-style"))
                if (item.Attribute("style-id") is { } key && styles.TryGetValue(key.Value, out var style)
                    && item.Attribute("style-family") is { } family)
                    theme[family.Value] = style.DeepClone();
        }
        JsonNode? Style(XElement e) => styles.GetValueOrDefault((string?)e.Attribute("style-id") ?? "")?.DeepClone();
        JsonObject Topic(XElement e, int depth)
        {
            if (depth > 150) throw new InvalidDataException(Tr("xmind.tooDeep"));
            var result = new JsonObject
            {
                ["title"] = Child(e, "title")?.Value ?? "",
                ["structureClass"] = (string?)e.Attribute("structure-class"),
                ["branch"] = (string?)e.Attribute("branch"), ["style"] = Style(e)
            };
            if (Child(e, "notes") is { } notes)
                result["notes"] = new JsonObject { ["plain"] = new JsonObject { ["content"] = Child(notes, "plain")?.Value } };
            foreach (var name in new[] { "img", "position" })
                if (Child(e, name) is { } part)
                {
                    var attrs = new JsonObject();
                    foreach (var a in part.Attributes()) attrs[a.Name.LocalName] = a.Value;
                    result[name == "img" ? "image" : name] = attrs;
                }
            if (Child(e, "children") is { } children)
            {
                var groups = new JsonObject();
                foreach (var group in children.Elements().Where(c => c.Name.LocalName == "topics"))
                    groups[(string?)group.Attribute("type") ?? "attached"] = new JsonArray(
                        group.Elements().Where(c => c.Name.LocalName == "topic").Select(c => Topic(c, depth + 1)).ToArray<JsonNode>());
                result["children"] = groups;
            }
            return result;
        }
        var sheet = content.Descendants().FirstOrDefault(c => c.Name.LocalName == "sheet")
            ?? throw new InvalidDataException(Tr("xmind.missingSheet"));
        return new JsonObject { ["theme"] = theme, ["style"] = Style(sheet),
            ["rootTopic"] = Topic(Child(sheet, "topic") ?? throw new InvalidDataException(Tr("xmind.missingRoot")), 0) };
    }
}
