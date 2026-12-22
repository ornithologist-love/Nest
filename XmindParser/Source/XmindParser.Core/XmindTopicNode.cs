using System.Text;

namespace XmindParser.Core;

public sealed class XmindTopicNode
{
    public string Title { get; init; } = string.Empty;
    public List<XmindTopicNode> Children { get; } = [];
    public bool HasChildren => Children.Count > 0;
    public int ChildCount => Children.Count;

    public int CountNodes() => 1 + Children.Sum(c => c.CountNodes());

    public int GetMaxDepth() => Children.Count == 0 ? 1 : 1 + Children.Max(c => c.GetMaxDepth());
}

public sealed record XmindDocumentResult(
    string FilePath,
    string FileName,
    long FileSizeBytes,
    int DataStructureVersion,
    string FormatLabel,
    XmindTopicNode RootTopic,
    string CleanJson,
    string MarkdownOutline,
    int TopicCount,
    int MaxDepth)
{
    public static string BuildMarkdownOutline(XmindTopicNode root)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {root.Title}");
        AppendChildren(sb, root.Children, depth: 1);
        return sb.ToString().TrimEnd();
    }

    private static void AppendChildren(StringBuilder sb, IReadOnlyList<XmindTopicNode> nodes, int depth)
    {
        foreach (var node in nodes)
        {
            if (depth == 1)
            {
                sb.AppendLine();
                sb.AppendLine($"## {node.Title}");
                AppendChildren(sb, node.Children, depth + 1);
            }
            else if (depth == 2)
            {
                sb.AppendLine($"### {node.Title}");
                AppendChildren(sb, node.Children, depth + 1);
            }
            else
            {
                var indent = new string(' ', (depth - 3) * 2);
                sb.AppendLine($"{indent}- {node.Title}");
                AppendChildren(sb, node.Children, depth + 1);
            }
        }
    }
}
