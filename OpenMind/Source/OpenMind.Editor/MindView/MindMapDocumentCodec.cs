using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using System.Globalization;

namespace OpenMind.MindView;

public static partial class MindMapDocumentCodec
{
    private const int RootMarkdownHeadingLevel = 1;

    private const string NoteStart = "<!--openmind-note-->";
    private const string NoteEnd = "<!--/openmind-note-->";
    private const string NoteEscape = "<!--openmind-note-literal-->";
    private const string LayoutMarker = "<!--openmind-map ";
    private static readonly JsonSerializerOptions LayoutOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault,
        IgnoreReadOnlyProperties = true
    };

    private static readonly JsonSerializerOptions PackageOptions = new(LayoutOptions)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All),
        MaxDepth = 512
    };

    private static bool TryReadLayout(string? json, out TopicLayout layout)
    {
        layout = default;
        if (string.IsNullOrWhiteSpace(json) || json.Length > 2 * TopicStyle.MaxPictureLength) return false;
        try
        {
            var value = JsonSerializer.Deserialize<TopicLayout>(json, LayoutOptions);
            if (!value.IsValid) return false;
            layout = value;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static string ToMarkdown(MindMapNode root, bool includeLayout = true)
    {
        var lines = new List<string>();
        WriteMarkdownHeadingNode(root, RootMarkdownHeadingLevel, lines, includeLayout);
        return string.Join(Environment.NewLine, lines);
    }

    public static MindMapNode FromMarkdown(string markdown) => FromMarkdown(markdown, readLayout: true);

    internal static MindMapNode[]? TryReadMarkdownBranches(string text)
    {
        var firstLine = SplitLines(text).FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
        if (firstLine is null || !((TryParseHeading(firstLine, out _, out var title)
                || TryParseMarkdownListItem(firstLine, out _, out title)) && title.Length != 0)) return null;

        // Paste the first heading or list item on the clipboard as a branch too, instead of treating it as the document root.
        var root = FromMarkdown("#\n" + text, readLayout: false);
        var pending = new Stack<(MindMapNode Node, int Depth)>();
        pending.Push((root, 0));
        while (pending.TryPop(out var item))
        {
            if (item.Depth > 250) throw new InvalidDataException(Tr("error.pasteTooDeep"));
            foreach (var child in item.Node.Children) pending.Push((child, item.Depth + 1));
        }
        return root.Children.ToArray();
    }

    private static MindMapNode FromMarkdown(string markdown, bool readLayout)
    {
        MindMapNode? root = null;
        MindMapNode? lastNode = null;
        var rootLevel = 1;
        var stack = new Dictionary<int, MindMapNode>();
        var listStack = new Dictionary<int, MindMapNode>();
        MindMapNode? listBaseNode = null;
        var leadingNotes = new List<string>();
        List<string>? body = null;

        foreach (var rawLine in SplitLines(markdown))
        {
            var line = rawLine.TrimEnd();
            if (body != null)
            {
                if (line == NoteEnd)
                {
                    lastNode!.Note = AppendNote(lastNode.Note, ReadMarkdownNote(body));
                    body = null;
                }
                else body.Add(rawLine.StartsWith(NoteEscape, StringComparison.Ordinal) ? rawLine[NoteEscape.Length..] : rawLine);
                continue;
            }
            if (lastNode != null && line == NoteStart)
            {
                body = [];
                continue;
            }
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (TryParseHeading(line, out var level, out var title))
            {
                if (root is null)
                {
                    root = new MindMapNode(title);
                    rootLevel = level;
                    stack[level] = root;
                    lastNode = root;
                    listBaseNode = root;
                    listStack.Clear();
                    continue;
                }

                var node = new MindMapNode(title);
                FindMarkdownParent(level, rootLevel, root, stack).Children.Add(node);
                stack[level] = node;
                lastNode = node;
                listBaseNode = node;
                listStack.Clear();

                foreach (var staleLevel in stack.Keys.Where(key => key > level).ToList())
                {
                    stack.Remove(staleLevel);
                }

                continue;
            }

            if (TryParseMarkdownListItem(line, out var indent, out title))
            {
                if (root is null)
                {
                    root = new MindMapNode(title);
                    rootLevel = 0;
                    stack[rootLevel] = root;
                    listStack[indent] = root;
                    listBaseNode = root;
                    lastNode = root;
                    continue;
                }

                var node = new MindMapNode(title);
                var parent = FindMarkdownListParent(indent, listBaseNode ?? lastNode ?? root, listStack);
                parent.Children.Add(node);
                lastNode = node;

                foreach (var staleIndent in listStack.Keys.Where(key => key >= indent).ToList())
                {
                    listStack.Remove(staleIndent);
                }

                listStack[indent] = node;
                continue;
            }

            if (lastNode is not null && lastNode.Note.Length == 0
                && line.StartsWith(LayoutMarker, StringComparison.Ordinal)
                && line.EndsWith("-->", StringComparison.Ordinal))
            {
                if (!readLayout) continue;
                if (TryReadLayout(line[LayoutMarker.Length..^3], out var layout))
                {
                    lastNode.Layout = layout;
                    continue;
                }
            }

            if (lastNode is not null)
            {
                lastNode.Note = AppendNote(lastNode.Note, line.Trim());
            }
            else
            {
                leadingNotes.Add(line.Trim());
            }
        }

        if (body != null) lastNode!.Note = AppendNote(lastNode.Note, ReadMarkdownNote(body));
        root ??= new MindMapNode(string.Empty);
        if (leadingNotes.Count > 0)
        {
            root.Note = AppendNote(root.Note, string.Join(Environment.NewLine, leadingNotes));
        }

        return root;
    }

    public static string ToOpml(MindMapNode root)
    {
        var document = new XDocument(
            new XElement(
                "opml",
                new XAttribute("version", "2.0"),
                new XElement("head", new XElement("title", GetTitle(root))),
                new XElement("body", ToOpmlOutline(root))));

        return document.ToString();
    }

    public static MindMapNode FromOpml(string opml)
    {
        var document = XDocument.Parse(opml);
        var body = document.Root?.Elements().FirstOrDefault(IsBodyElement);
        var outlines = body?.Elements().Where(IsOutlineElement).ToList() ?? [];

        if (outlines.Count == 1)
        {
            return FromOpmlOutline(outlines[0]);
        }

        var title = document.Root?
            .Elements().FirstOrDefault(IsHeadElement)?
            .Elements().FirstOrDefault(element => element.Name.LocalName == "title")?
            .Value;
        var root = new MindMapNode(string.IsNullOrWhiteSpace(title) ? string.Empty : title.Trim());

        foreach (var outline in outlines)
        {
            root.Children.Add(FromOpmlOutline(outline));
        }

        return root;
    }

    private static MindMapNode CreateMetadataNode(MindMapFileFormat format, string? filePath, string? detail = null)
    {
        var title = GetFileTitle(filePath, GetFormatName(format));
        var node = new MindMapNode(title)
        {
            Note = CreateMetadataNote(format, filePath, detail)
        };
        return node;
    }

    private static string CreateMetadataNote(MindMapFileFormat format, string? filePath, string? detail)
    {
        var lines = new List<string>
        {
            string.Format(System.Globalization.CultureInfo.CurrentCulture, Tr("import.formatNote"), GetFormatName(format))
        };

        if (!string.IsNullOrWhiteSpace(filePath))
        {
            lines.Add(string.Format(System.Globalization.CultureInfo.CurrentCulture, Tr("import.pathNote"), filePath));
        }

        if (!string.IsNullOrWhiteSpace(detail))
        {
            lines.Add(detail);
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static string GetFormatName(MindMapFileFormat format)
    {
        return MindMapFileFormatRegistry.GetDisplayName(format);
    }

    private static string GetFileTitle(string? filePath, string fallback)
    {
        return string.IsNullOrWhiteSpace(filePath)
            ? fallback
            : Path.GetFileNameWithoutExtension(filePath);
    }

    private static bool LooksLikeZip(byte[] bytes)
    {
        return bytes.Length >= 4 && bytes[0] == 'P' && bytes[1] == 'K';
    }

    private static string DecodeUtf8(byte[]? bytes)
    {
        return bytes is null || bytes.Length == 0 ? string.Empty : Encoding.UTF8.GetString(bytes);
    }

    private static string StripHtml(string value)
    {
        return CleanText(value);
    }

    private static string CleanText(string? value, string fallback = "")
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var decoded = WebUtility.HtmlDecode(value);
        var withoutTags = Regex.Replace(decoded, "<.*?>", " ");
        var normalized = Regex.Replace(withoutTags, @"\s+", " ").Trim();
        return string.IsNullOrWhiteSpace(normalized) ? fallback : normalized;
    }

    private static void WriteMarkdownHeadingNode(MindMapNode node, int level, List<string> lines, bool includeLayout)
    {
        var headingLevel = Math.Max(RootMarkdownHeadingLevel, level);
        lines.Add($"{new string('#', headingLevel)} {GetTitle(node)}");
        if (includeLayout && node.Layout != default)
            lines.Add($"{LayoutMarker}{JsonSerializer.Serialize(node.Layout, LayoutOptions)}-->");
        WriteMarkdownNote(node.Note, lines);

        foreach (var child in node.Children)
        {
            WriteMarkdownHeadingNode(child, headingLevel + 1, lines, includeLayout);
        }
    }

    private static string ReadMarkdownNote(List<string> lines)
    {
        var start = lines.Count > 0 && lines[0].Length == 0 ? 1 : 0;
        var end = lines.Count > start && lines[^1].Length == 0 ? lines.Count - 1 : lines.Count;
        return string.Join(Environment.NewLine, lines.GetRange(start, end - start));
    }

    private static void WriteMarkdownNote(string note, List<string> lines)
    {
        if (string.IsNullOrWhiteSpace(note)) return;
        // Hidden boundary comments preserve list items, headings and blank lines as note text on round-trip.
        lines.Add("");
        lines.Add(NoteStart);
        lines.Add("");
        foreach (var line in SplitLines(note))
            lines.Add(line.TrimEnd() == NoteEnd || line.StartsWith(NoteEscape, StringComparison.Ordinal) ? NoteEscape + line : line);
        lines.Add("");
        lines.Add(NoteEnd);
        lines.Add("");
    }

    private static MindMapNode FindMarkdownParent(
        int level,
        int rootLevel,
        MindMapNode root,
        IReadOnlyDictionary<int, MindMapNode> stack)
    {
        if (level <= rootLevel)
        {
            return root;
        }

        var parentLevel = level - 1;
        while (parentLevel > rootLevel && !stack.ContainsKey(parentLevel))
        {
            parentLevel--;
        }

        return stack.TryGetValue(parentLevel, out var parent) ? parent : root;
    }

    private static MindMapNode FindMarkdownListParent(
        int indent,
        MindMapNode fallback,
        IReadOnlyDictionary<int, MindMapNode> listStack)
    {
        MindMapNode? parent = null;
        var parentIndent = int.MinValue;
        foreach (var (candidateIndent, candidateNode) in listStack)
        {
            if (candidateIndent < indent && candidateIndent > parentIndent)
            {
                parentIndent = candidateIndent;
                parent = candidateNode;
            }
        }

        return parent ?? fallback;
    }

    private static bool TryParseMarkdownListItem(string line, out int indent, out string title)
    {
        indent = 0;
        title = string.Empty;

        var index = 0;
        while (index < line.Length && char.IsWhiteSpace(line[index]) && line[index] != '\r' && line[index] != '\n')
        {
            indent += line[index] == '\t' ? 4 : 1;
            index++;
        }

        if (index >= line.Length)
        {
            return false;
        }

        var match = Regex.Match(line[index..], @"^(?:[-*+]|\d+[.)])(?:\s+(.*))?$");
        if (!match.Success)
        {
            return false;
        }

        title = Regex.Replace(match.Groups[1].Value.Trim(), @"^\[[ xX]\]\s+", string.Empty);
        return true;
    }

    private static bool TryParseHeading(string line, out int level, out string title)
    {
        level = 0;
        title = string.Empty;

        var trimmed = line.TrimStart();
        while (level < trimmed.Length && trimmed[level] == '#')
        {
            level++;
        }

        if (level == 0)
        {
            return false;
        }

        if (level == trimmed.Length)
        {
            title = string.Empty;
            return true;
        }

        if (!char.IsWhiteSpace(trimmed[level]))
        {
            level = 0;
            return false;
        }

        title = trimmed[level..].Trim();
        return true;
    }

    private static XElement ToOpmlOutline(MindMapNode node)
    {
        var outline = new XElement("outline", new XAttribute("text", GetTitle(node)));
        if (node.Layout != default)
            outline.SetAttributeValue("openMindLayout", JsonSerializer.Serialize(node.Layout, LayoutOptions));
        if (!string.IsNullOrWhiteSpace(node.Note))
        {
            outline.SetAttributeValue("_note", node.Note);
        }

        foreach (var child in node.Children)
        {
            outline.Add(ToOpmlOutline(child));
        }

        return outline;
    }

    private static MindMapNode FromOpmlOutline(XElement outline)
    {
        var title = outline.Attribute("text")?.Value ?? outline.Attribute("title")?.Value;
        var node = new MindMapNode(string.IsNullOrWhiteSpace(title) ? string.Empty : title.Trim())
        {
            Note = outline.Attribute("_note")?.Value ?? outline.Attribute("note")?.Value ?? string.Empty
        };

        if (TryReadLayout(outline.Attribute("openMindLayout")?.Value, out var layout)) node.Layout = layout;
        foreach (var child in outline.Elements().Where(IsOutlineElement))
        {
            node.Children.Add(FromOpmlOutline(child));
        }

        return node;
    }

    private static void WriteArchiveEntry(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Fastest);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(content);
    }

    private static string? GetJsonString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static string GetTitle(MindMapNode node)
    {
        return node.Title.Trim();
    }

    private static string CreateId()
    {
        return Guid.NewGuid().ToString("N");
    }

    private static bool IsHeadElement(XElement element)
    {
        return element.Name.LocalName == "head";
    }

    private static bool IsBodyElement(XElement element)
    {
        return element.Name.LocalName == "body";
    }

    private static bool IsOutlineElement(XElement element)
    {
        return element.Name.LocalName == "outline";
    }

    private static IEnumerable<string> SplitLines(string value)
    {
        return value
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');
    }

    private static string AppendNote(string existing, string addition)
    {
        if (string.IsNullOrWhiteSpace(existing))
        {
            return addition;
        }

        return $"{existing}{Environment.NewLine}{addition}";
    }
}
