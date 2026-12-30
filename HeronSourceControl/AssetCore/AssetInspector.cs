using System.Collections;
using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.PropertyTypes.Objects;
using UAssetAPI.UnrealTypes;

namespace HeronUAssetDiff.Core;

public static class AssetInspector
{
    private static readonly HashSet<string> LayerFields = new(StringComparer.Ordinal) { "DataLayerAssets", "DataLayers", "ExternalDataLayerAsset" };
    public static UAsset Load(string file)
    {
        // Open with ReadWrite|Delete sharing so catalog scans still read assets held open by UnrealEditor.
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new MemoryStream(stream.Length > 0 && stream.Length <= int.MaxValue ? (int)stream.Length : 0);
        stream.CopyTo(buffer);
        buffer.Position = 0;
        using var reader = new AssetBinaryReader(buffer);
        return Parse(reader);
    }

    internal static UAsset Parse(AssetBinaryReader reader) =>
        new(reader, EngineVersion.UNKNOWN, null, false, CustomSerializationFlags.None);

    // FName.ToString preserves the serialized numeric suffix. Soft subobject ':' and hard Outer '.' denote the same identity here.
    public static string Canonical(string path) => path.Replace(':', '.');

    public static string? GameAssetFile(string content, string? reference)
    {
        if (reference == null || !reference.StartsWith("/Game/", StringComparison.Ordinal) ||
            reference.Contains("..", StringComparison.Ordinal)) return null;
        var package = reference.Split('.', 2)[0][6..];
        if (package.Length == 0 || package.Contains(':') || Path.IsPathRooted(package)) return null;
        return Path.Combine(content, package + ".uasset");
    }

    public static string ObjectPath(UAsset asset, int index)
    {
        var segments = new List<string>();
        var seen = new HashSet<int>();
        while (index != 0)
        {
            if (!seen.Add(index)) throw new IOException(AssetText.Tr("assetcore.outerCycle", "对象 Outer 引用循环。"));
            if (index < 0)
            {
                var item = asset.Imports[-index - 1];
                segments.Add(item.ObjectName.ToString()); index = item.OuterIndex?.Index ?? 0;
            }
            else
            {
                var item = asset.Exports[index - 1];
                segments.Add(item.ObjectName.ToString()); index = item.OuterIndex?.Index ?? 0;
            }
        }
        segments.Reverse();
        return Canonical(string.Join('.', segments));
    }

    internal static string SoftObjectPath(FSoftObjectPath reference)
    {
        var package = reference.AssetPath.PackageName?.ToString() ?? "";
        var name = reference.AssetPath.AssetName?.ToString() ?? "";
        var sub = reference.SubPathString?.ToString() ?? "";
        var path = package.Length > 0 && package != "None"
            ? package + (name.Length > 0 && name != "None" ? "." + name : "")
            : name;
        return path.Length == 0 || path == "None"
            ? ""
            : Canonical(path + (sub.Length > 0 ? ":" + sub : ""));
    }

    private static void AddPaths(object? value, UAsset asset, HashSet<string> paths)
    {
        switch (value)
        {
            case null: return;
            case PropertyData property: AddPaths(property.RawValue, asset, paths); return;
            case FSoftObjectPath soft:
                var path = SoftObjectPath(soft);
                if (path.Length > 0) paths.Add(path);
                return;
            case FPackageIndex reference:
                if (reference.Index != 0) paths.Add(ObjectPath(asset, reference.Index));
                return;
            case FName or FString or string:
                var text = value.ToString() ?? "";
                if (text.Length > 0 && text != "None") paths.Add(Canonical(text));
                return;
            case IEnumerable items:
                foreach (var item in items) AddPaths(item, asset, paths);
                return;
            default: throw new IOException("无法解释的 DataLayer 字段类型: " + value.GetType().FullName);
        }
    }

    public static string[] AssetFiles(IEnumerable<string> roots) => roots.Where(Directory.Exists)
        .SelectMany(root => Directory.EnumerateFiles(root, "*.uasset", SearchOption.AllDirectories))
        .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

    public static LayerSelection SelectLayers(ScanScope scope, bool includeChildren, Action<string> log, CancellationToken token)
    {
        if (!includeChildren && scope.Layer.StartsWith("/Game/", StringComparison.OrdinalIgnoreCase)) return new(scope.Layer, false, [scope.Layer], [], 0);
        var files = AssetFiles(scope.HierarchyRoots);
        if (files.Length == 0) throw new IOException("没有找到此地图的 ExternalObjects 层级配置，无法可靠包含子层。");
        var nodes = new Dictionary<string, LayerNode>(StringComparer.OrdinalIgnoreCase);
        log($"读取 DataLayer 层级配置，共 {files.Length:N0} 个文件。");
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var asset = Load(file);
                for (var i = 0; i < asset.Exports.Count; i++)
                {
                    var export = asset.Exports[i];
                    if (!ObjectPath(asset, export.ClassIndex?.Index ?? 0).Contains("DataLayerInstance", StringComparison.Ordinal)) continue;
                    if (export is not NormalExport normal) throw new IOException("DataLayerInstance 未被解释为属性对象。");
                    string Field(string name)
                    {
                        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var prop in normal.Data.Where(p => p.Name.ToString() == name)) AddPaths(prop, asset, paths);
                        if (paths.Count > 1) throw new IOException("层级字段出现多个引用: " + name);
                        return paths.SingleOrDefault() ?? "";
                    }
                    var displayName = normal.Data.FirstOrDefault(p => p.Name.ToString() == "ShortName")?.RawValue?.ToString() ?? "";
                    var node = new LayerNode(ObjectPath(asset, i + 1), Field("DataLayerAsset"), Field("Parent"), displayName);
                    if (!nodes.TryAdd(node.Path, node)) throw new IOException("层级实例身份重复: " + node.Path);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { throw new IOException($"读取层级配置失败，停止以避免漏算子层: {file}\n{ex.Message}", ex); }
        }
        var target = scope.Layer;
        if (!target.StartsWith("/Game/", StringComparison.OrdinalIgnoreCase))
        {
            var candidates = nodes.Values.Where(n => n.Asset.Length > 0 &&
                (AssetName(n.Asset).Equals(scope.Layer, StringComparison.OrdinalIgnoreCase) || n.DisplayName.Equals(scope.Layer, StringComparison.OrdinalIgnoreCase)))
                .Select(n => n.Asset).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            if (candidates.Length == 0) throw new IOException($"此地图没有找到名为“{scope.Layer}”的 DataLayer，请检查层名称和编辑器地图。");
            if (candidates.Length > 1)
            {
                throw new AmbiguousLayerException(scope.Layer, candidates);
            }
            target = candidates[0];
            log($"已找到 DataLayer“{scope.Layer}”: {target}");
        }
        var selected = nodes.Values.Where(n => n.Asset.Equals(target, StringComparison.OrdinalIgnoreCase)).Select(n => n.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (selected.Count == 0) throw new IOException("此地图层级中没有找到目标 DataLayer: " + target);
        if (!includeChildren) return new(target, false, [target], selected.Order(StringComparer.OrdinalIgnoreCase).ToArray(), files.Length);
        bool changed;
        do
        {
            changed = false;
            foreach (var node in nodes.Values) if (selected.Contains(node.Parent)) changed |= selected.Add(node.Path);
        } while (changed);
        var selectedNodes = nodes.Values.Where(n => selected.Contains(n.Path)).ToArray();
        if (selectedNodes.Any(n => n.Asset.Length == 0)) throw new IOException("目标树中有未解析的 DataLayerAsset 引用，无法完整筛选。");
        var layers = selectedNodes.Select(n => n.Asset).Append(target).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        return new(target, true, layers, selected.Order(StringComparer.OrdinalIgnoreCase).ToArray(), files.Length);
    }

    // Layer instances (external objects, or the legacy ones embedded in the map's WorldDataLayers) with their asset,
    // parent and editor display name. Actors reference either the asset path or, for legacy layers, the instance path.
    public static LayerNode[] ReadLayerNodes(string file)
    {
        var asset = Load(file);
        var nodes = new List<LayerNode>();
        for (var i = 0; i < asset.Exports.Count; i++)
        {
            var export = asset.Exports[i];
            var cls = ObjectPath(asset, export.ClassIndex?.Index ?? 0);
            if (!cls.Contains("DataLayerInstance", StringComparison.Ordinal) && !cls.EndsWith(".DataLayer", StringComparison.Ordinal)) continue;
            if (export is not NormalExport normal) continue;
            string Field(string name)
            {
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in normal.Data.Where(p => p.Name.ToString() == name)) AddPaths(prop, asset, paths);
                return paths.Count == 1 ? paths.Single() : "";
            }
            var display = new[] { "ShortName", "DataLayerShortName", "DataLayerLabel" }
                .Select(n => normal.Data.FirstOrDefault(p => p.Name.ToString() == n)?.RawValue?.ToString() ?? "")
                .FirstOrDefault(v => v.Length > 0 && v != "None") ?? "";
            nodes.Add(new(ObjectPath(asset, i + 1), Field("DataLayerAsset"), Field("Parent"), display));
        }
        return nodes.ToArray();
    }

    public static string AssetName(string path)
    {
        var tail = path[(path.LastIndexOf('/') + 1)..];
        var dot = tail.IndexOf('.');
        return dot < 0 ? tail : tail[..dot];
    }

    public static FileRead ReadActors(string file, string content, HashSet<string> allowed, bool includeTransform = false)
    {
        var relative = Path.GetRelativePath(content, file).Replace('\\', '/');
        var asset = Load(file);
        var registry = (asset.AssetRegistryRecords ?? []).Where(r => r.TagMap.ContainsKey("ActorMetaDataClass"));
        var actorNames = registry.Select(r => r.Path.Replace(':', '.').Split('.')[^1]).ToHashSet(StringComparer.Ordinal);
        var actorMetadata = includeTransform
            ? registry.ToLookup(r => r.Path.Replace(':', '.').Split('.')[^1], StringComparer.Ordinal)
            : null;
        var rows = new List<ActorRow>();
        var issues = new List<ScanIssue>();
        for (var index = 0; index < asset.Exports.Count; index++)
        {
            var export = asset.Exports[index];
            var name = export.ObjectName.ToString();
            var data = (export as NormalExport)?.Data;
            var fields = data?.Where(p => LayerFields.Contains(p.Name.ToString())).ToArray() ?? [];
            var candidate = actorNames.Contains(name) || fields.Length > 0 || data?.Any(p => p.Name.ToString() is "ActorGuid" or "ActorLabel") == true;
            if (!candidate) continue;
            var label = data?.FirstOrDefault(p => p.Name.ToString() == "ActorLabel")?.RawValue?.ToString() ?? "";
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var field in fields) AddPaths(field, asset, paths);
                // Parsed properties without any layer field mean the default (no DataLayer); callers that need proof of
                // absence keep it undetermined, while an unparsed export can never be judged.
                if (data == null) issues.Add(new(relative, name, "unparsed", "Actor 属性未能解析，无法判断归属。"));
                else if (fields.Length == 0) issues.Add(new(relative, name, "no_layer_fields", "未保存显式归属字段（默认不属于任何 DataLayer），不作为已证明不属于目标层。"));
            }
            catch (Exception ex) { issues.Add(new(relative, name, "unreadable", ex.Message)); paths.Clear(); }
            ActorTransform? transform = null;
            if (actorMetadata != null)
            {
                var records = actorMetadata[name];
                if (records.Count() == 1 && records.First().TagMap.TryGetValue("ActorMetaData", out var metadata))
                    transform = ActorTransformReader.Read(metadata);
            }
            rows.Add(new(relative, index + 1, name, label, ObjectPath(asset, export.ClassIndex?.Index ?? 0),
                paths.Order(StringComparer.OrdinalIgnoreCase).ToArray(), paths.Where(allowed.Contains).Order(StringComparer.OrdinalIgnoreCase).ToArray())
            {
                Transform = transform,
            });
        }
        if (rows.Count == 0) issues.Add(new(relative, "", "no_identified_actor", "未识别到 Actor，保留为未确定文件。"));
        return new(rows.ToArray(), issues.ToArray());
    }
}
