using System.Text;

namespace OpenMind.Formats.XMind;

public sealed record BoundaryVisual(string? Fill, string? Line, double? Width, string? Pattern);
public sealed record TopicRange(int Start, int End, BoundaryVisual Style);

public sealed record TopicVisual(
    string? Fill = null, string? Text = null, string? Border = null, double? BorderWidth = null,
    string? FontFamily = null, double? FontSize = null, string? FontWeight = null, string? FontStyle = null,
    string? Alignment = null, string? Shape = null, string? LineColor = null, double? LineWidth = null,
    string? LineClass = null, string? LinePattern = null, string? Canvas = null,
    double? ImageWidth = null, double? ImageHeight = null,
    string? BorderPattern = null, string? Role = null, string? Markers = null,
    bool AlignLevels = false, BoundaryVisual? Boundary = null);

public sealed class XmindTopicNode
{
    public string Title { get; init; } = string.Empty;
    public List<TopicRange> Boundaries { get; } = [];
    public string Note { get; init; } = "";
    public TopicVisual? Visual { get; init; }
    public string? Structure { get; init; }
    public bool Collapsed { get; init; }
    public string? LayoutJson { get; init; }
    public double? X { get; init; }
    public double? Y { get; init; }
    public bool Floating { get; init; }
    public BoundaryVisual? MasterBoundary { get; internal set; }
    public string? ImageSource { get; init; }
    public byte[]? Image { get; init; }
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
