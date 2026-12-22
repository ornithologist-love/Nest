using System.IO.Compression;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;

namespace XmindParser.Core;

public static class XmindDocumentParser
{
    private static readonly JsonSerializerOptions CleanJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task<XmindDocumentResult> ParseFileAsync(string xmindFilePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(xmindFilePath))
            throw new ArgumentException("文件路径不能为空。", nameof(xmindFilePath));

        var fileInfo = new FileInfo(xmindFilePath);
        if (!fileInfo.Exists)
            throw new FileNotFoundException($"找不到 XMind 文件: {fileInfo.FullName}", fileInfo.FullName);

        return await Task.Run(() => ParseArchive(fileInfo, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    public static async Task<(XmindDocumentResult Result, string OutputFilePath)> ParseToDirectoryAsync(
        string xmindFilePath,
        string? outputDirectory = null,
        CancellationToken cancellationToken = default)
    {
        var result = await ParseFileAsync(xmindFilePath, cancellationToken).ConfigureAwait(false);
        var outputPath = string.IsNullOrWhiteSpace(outputDirectory)
            ? Directory.GetCurrentDirectory()
            : outputDirectory;
        Directory.CreateDirectory(outputPath);

        var outputFileName = Path.GetFileNameWithoutExtension(result.FileName) + ".json";
        var outputFilePath = Path.Combine(outputPath, outputFileName);
        await File.WriteAllTextAsync(outputFilePath, result.CleanJson, cancellationToken).ConfigureAwait(false);
        return (result, outputFilePath);
    }

    private static XmindDocumentResult ParseArchive(FileInfo fileInfo, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var archive = ZipFile.OpenRead(fileInfo.FullName);
        var version = ReadXmindVersion(archive);

        JsonNode jsonRoot;
        XmindTopicNode rootTopic;
        string formatLabel;

        if (version >= 2)
        {
            var jsonText = ReadEntryText(archive, "content.json")
                ?? throw new InvalidDataException("无法从 XMind 文件中提取 content.json。");
            (jsonRoot, rootTopic) = ParseJsonContent(jsonText);
            formatLabel = $"v{version} (content.json)";
        }
        else
        {
            var xmlText = ReadEntryText(archive, "content.xml")
                ?? throw new InvalidDataException("无法从 XMind 文件中提取 content.xml。");
            (jsonRoot, rootTopic) = ParseXmlContent(xmlText);
            formatLabel = "v1 (content.xml)";
        }

        var cleanJson = jsonRoot.ToJsonString(CleanJsonOptions);
        var markdown = XmindDocumentResult.BuildMarkdownOutline(rootTopic);

        return new XmindDocumentResult(
            FilePath: fileInfo.FullName,
            FileName: fileInfo.Name,
            FileSizeBytes: fileInfo.Length,
            DataStructureVersion: version,
            FormatLabel: formatLabel,
            RootTopic: rootTopic,
            CleanJson: cleanJson,
            MarkdownOutline: markdown,
            TopicCount: rootTopic.CountNodes(),
            MaxDepth: rootTopic.GetMaxDepth());
    }

    private static string? ReadEntryText(ZipArchive archive, string fileName)
    {
        var entry = archive.Entries.FirstOrDefault(e =>
            string.Equals(Path.GetFileName(e.FullName), fileName, StringComparison.OrdinalIgnoreCase));
        if (entry == null)
            return null;

        using var stream = entry.Open();
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static int ReadXmindVersion(ZipArchive archive)
    {
        var metadataContent = ReadEntryText(archive, "metadata.json");
        if (string.IsNullOrWhiteSpace(metadataContent))
            return 1;

        var metadataNode = JsonNode.Parse(metadataContent);
        if (metadataNode is JsonObject metadataObj &&
            metadataObj.TryGetPropertyValue("dataStructureVersion", out var versionNode) &&
            versionNode != null &&
            int.TryParse(versionNode.ToString(), out var version))
        {
            return version;
        }

        return 1;
    }

    private static (JsonNode JsonRoot, XmindTopicNode TopicRoot) ParseJsonContent(string jsonContent)
    {
        var jsonArray = JsonNode.Parse(jsonContent) as JsonArray;
        var sheet = jsonArray is { Count: > 0 } ? jsonArray[0] as JsonObject : null;
        if (sheet == null)
            return (new JsonObject(), new XmindTopicNode { Title = "(空画布)" });

        var root = new JsonObject();
        var topicRoot = new XmindTopicNode { Title = "(未命名主题)" };

        if (sheet.TryGetPropertyValue("rootTopic", out var rootTopicNode) && rootTopicNode != null)
        {
            var (processedJson, parsedTopic) = ProcessJsonNode(rootTopicNode);
            root["rootTopic"] = processedJson;
            if (parsedTopic != null)
                topicRoot = parsedTopic;
        }

        return (root, topicRoot);
    }

    private static (JsonNode? Json, XmindTopicNode? Topic) ProcessJsonNode(JsonNode? node)
    {
        if (node == null)
            return (null, null);

        if (node is not JsonObject obj)
            return (node.DeepClone(), null);

        var newObj = new JsonObject();
        var titleText = "(未命名)";

        if (obj.TryGetPropertyValue("title", out var titleNode) && titleNode != null)
        {
            newObj["title"] = titleNode.DeepClone();
            titleText = titleNode.ToString();
        }

        var topic = new XmindTopicNode { Title = titleText };

        if (obj.TryGetPropertyValue("children", out var childrenNode) &&
            childrenNode is JsonObject childrenObj &&
            childrenObj.TryGetPropertyValue("attached", out var attachedNode) &&
            attachedNode is JsonArray attachedArray)
        {
            var newAttachedArray = new JsonArray();
            foreach (var item in attachedArray)
            {
                var (childJson, childTopic) = ProcessJsonNode(item);
                newAttachedArray.Add(childJson);
                if (childTopic != null)
                    topic.Children.Add(childTopic);
            }

            newObj["children"] = new JsonObject
            {
                ["attached"] = newAttachedArray
            };
        }

        return (newObj, topic);
    }

    private static (JsonNode JsonRoot, XmindTopicNode TopicRoot) ParseXmlContent(string xmlContent)
    {
        var doc = new XmlDocument();
        doc.LoadXml(xmlContent);

        var nsmgr = new XmlNamespaceManager(doc.NameTable);
        nsmgr.AddNamespace("xmap", "urn:xmind:xmap:xmlns:content:2.0");

        var root = new JsonObject();
        var topicRoot = new XmindTopicNode { Title = "(未命名主题)" };

        var sheetNode = doc.SelectSingleNode("//xmap:sheet/xmap:topic", nsmgr);
        if (sheetNode != null)
        {
            var sheetObj = new JsonObject();
            topicRoot = ProcessXmlNode(sheetNode, sheetObj, nsmgr);
            root["rootTopic"] = sheetObj;
        }

        return (root, topicRoot);
    }

    private static XmindTopicNode ProcessXmlNode(XmlNode xmlNode, JsonObject jsonNode, XmlNamespaceManager nsmgr)
    {
        var titleNode = xmlNode.SelectSingleNode("xmap:title", nsmgr);
        var title = titleNode?.InnerText ?? "(未命名)";
        if (titleNode != null)
            jsonNode["title"] = title;

        var topic = new XmindTopicNode { Title = title };

        var childrenNode = xmlNode.SelectSingleNode("xmap:children/xmap:topics[@type='attached']", nsmgr);
        var childTopics = childrenNode?.SelectNodes("xmap:topic", nsmgr);
        if (childTopics is { Count: > 0 })
        {
            var childrenArray = new JsonArray();
            foreach (XmlNode childTopic in childTopics)
            {
                var childObj = new JsonObject();
                topic.Children.Add(ProcessXmlNode(childTopic, childObj, nsmgr));
                childrenArray.Add(childObj);
            }

            jsonNode["children"] = new JsonObject
            {
                ["attached"] = childrenArray
            };
        }

        return topic;
    }
}
