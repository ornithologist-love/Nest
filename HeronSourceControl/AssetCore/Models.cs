using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace HeronUAssetDiff.Core;

/// <summary>Product identity. One name and version for the desktop app, the headless CLI and every report.</summary>
public static class ToolInfo
{
    public const string Name = "HeronUAssetDiff";
    public const string Version = "0.1.0";
    public const string Description = "Unreal 资产差异与元数据读取工具";
}

public static class Formats
{
    public static readonly ReaderJsonContext Indented = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
    });
    public static readonly ReaderJsonContext Compact = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    });
    public const string DefaultMap = "Maps/OpenWorld/OrkneyIslands/OrkneyIslands";
    public const string DefaultLayer = "LA";

    public static void Write<T>(string path, T value, JsonTypeInfo<T> typeInfo) =>
        File.WriteAllText(path, JsonSerializer.Serialize(value, typeInfo));

    public static T Read<T>(string path, JsonTypeInfo<T> typeInfo) =>
        JsonSerializer.Deserialize(File.ReadAllText(path), typeInfo) ?? throw new IOException("无效 JSON: " + path);
}

public sealed record IncompleteScanReport(string Status, string Error);
public sealed record InspectCliOutput(int Files, int Actors, int Issues, string Output);
public sealed record CatalogCliOutput(CatalogSummary Summary, int Maps, int Classes, string Output);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(ScanRequest))]
[JsonSerializable(typeof(LayerSelection))]
[JsonSerializable(typeof(ActorRow))]
[JsonSerializable(typeof(ScanIssue))]
[JsonSerializable(typeof(WorkerRequest))]
[JsonSerializable(typeof(WorkerStats))]
[JsonSerializable(typeof(WorkerProgress))]
[JsonSerializable(typeof(ScanSummary))]
[JsonSerializable(typeof(IncompleteScanReport))]
[JsonSerializable(typeof(InspectRequest))]
[JsonSerializable(typeof(InspectFileResult))]
[JsonSerializable(typeof(SortedDictionary<string, InspectFileResult>))]
[JsonSerializable(typeof(InspectCliOutput))]
[JsonSerializable(typeof(Catalog))]
[JsonSerializable(typeof(CatalogSummary))]
[JsonSerializable(typeof(CatalogCliOutput))]
[JsonSerializable(typeof(string[]))]
public sealed partial class ReaderJsonContext : JsonSerializerContext;

public sealed record ScanRequest(string Project, string Map, string Layer, bool IncludeChildren, int Workers, string Output,
    string IncludeClass = "", string IncludeClassScope = "all", string IncludeClassLayer = "");
public sealed record ScanScope(string Project, string Content, string Map, string Layer, string[] ActorRoots, string[] HierarchyRoots);
public sealed record LayerNode(string Path, string Asset, string Parent, string DisplayName);
public sealed class AmbiguousLayerException(string name, string[] candidates)
    : IOException($"DataLayer 名称不唯一：“{name}”匹配了 {candidates.Length} 个层，停止扫描。\n" + string.Join('\n', candidates));
public sealed record LayerSelection(string Root, bool IncludeChildren, string[] Assets, string[] Instances, int ConfigFiles);
public sealed record TransformVector(double X, double Y, double Z);
public sealed record TransformQuaternion(double X, double Y, double Z, double W);
public sealed record ActorTransform(TransformVector Translation, TransformQuaternion Rotation, TransformVector Scale);
public sealed record ActorRow(string File, int ExportIndex, string Name, string Label, string Class, string[] Layers, string[] MatchedLayers)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ActorTransform? Transform { get; init; }
}
public sealed record ScanIssue(string File, string Actor, string Status, string Message);
public sealed record FileRead(ActorRow[] Actors, ScanIssue[] Issues);
public sealed record WorkerRequest(string[] Files, string Content, string[] Layers, string Directory,
    string IncludeClass = "", string IncludeClassScope = "all", string IncludeClassLayer = "");
public sealed record WorkerStats(int Files, int Actors, int Matched, int Unknown, int FailedFiles);
public sealed record WorkerProgress(int Files, int Total, int Matched);
public sealed record ScanSummary(string ToolVersion, string Runtime, string Project, string Map, string RootLayer,
    bool IncludeChildren, int LayerCount, int Files, int Actors, int MatchedActors, int MatchedFiles,
    int UnknownActors, int FailedFiles, double Seconds, bool Complete, string Output,
    int MatchedLayerActors = 0, int IncludedClassActors = 0);
public sealed record ScanResult(ScanSummary Summary, ActorRow[] Preview);

public static class ScopeResolver
{
    public static ScanScope Resolve(ScanRequest request)
    {
        var project = Path.GetFullPath(request.Project.Trim().Trim('"'));
        if (File.Exists(project) && Path.GetExtension(project).Equals(".uproject", StringComparison.OrdinalIgnoreCase))
            project = Path.GetDirectoryName(project)!;
        var content = Path.Combine(project, "Content");
        if (!Directory.Exists(content)) throw new IOException("找不到项目 Content 目录: " + content);
        var map = request.Map.Trim().Replace('\\', '/');
        if (map.StartsWith("/Game/", StringComparison.OrdinalIgnoreCase)) map = map[6..];
        if (map.EndsWith(".umap", StringComparison.OrdinalIgnoreCase)) map = map[..^5];
        if (map.Length == 0 || map.Split('/').Any(p => p is "" or "." or "..") || map.Contains(':'))
            throw new ArgumentException("地图应是 Content 下的包路径，例如 " + Formats.DefaultMap);
        var layer = request.Layer.Trim().Trim('"');
        if (layer.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase))
        {
            var full = Path.GetFullPath(layer);
            var relative = Path.GetRelativePath(content, full).Replace('\\', '/');
            if (relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative))
                throw new ArgumentException("DataLayer 资产必须位于此项目 Content 中。");
            layer = "/Game/" + relative[..^7];
        }
        if (layer.Length == 0) throw new ArgumentException("请输入 DataLayer 名称，例如 LA。");
        if (layer.StartsWith("/Game/", StringComparison.OrdinalIgnoreCase))
        {
            if (!layer[(layer.LastIndexOf('/') + 1)..].Contains('.')) layer += "." + layer[(layer.LastIndexOf('/') + 1)..];
            layer = AssetInspector.Canonical(layer);
        }
        else if (layer.IndexOfAny(['/', '\\', ':', '\'']) >= 0)
            throw new ArgumentException("请输入层名称（例如 LA），或选择项目内的 DataLayer .uasset。");
        string[] Roots(string kind) => new[] { "", "__HD__/", "__Mobile__/" }
            .Select(prefix => Path.Combine(content, kind, (prefix + map).Replace('/', Path.DirectorySeparatorChar))).ToArray();
        var actors = Roots("__ExternalActors__");
        if (!Directory.Exists(actors[0])) throw new IOException("找不到共享编辑器 Actor 目录: " + actors[0]);
        return new(project, content, map, layer, actors, Roots("__ExternalObjects__"));
    }

    public static string[] AssetFiles(IEnumerable<string> roots) => roots.Where(Directory.Exists)
        .SelectMany(root => Directory.EnumerateFiles(root, "*.uasset", SearchOption.AllDirectories))
        .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
}
