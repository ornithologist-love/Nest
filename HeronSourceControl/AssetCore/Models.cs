using System.Text.Json.Serialization;

namespace HeronUAssetDiff.Core;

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
