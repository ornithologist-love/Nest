using System.Globalization;
using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.PropertyTypes.Objects;
using UAssetAPI.PropertyTypes.Structs;
using UAssetAPI.UnrealTypes;

namespace HeronUAssetDiff.Core;

/// <summary>Reads one package from an arbitrary local path without consulting the workspace or opening dependencies.</summary>
public static class AssetSnapshotReader
{
    private static readonly HashSet<string> LayerProperties = new(StringComparer.Ordinal)
        { "DataLayers", "DataLayerAssets", "ExternalDataLayerAsset" };

    public static AssetSnapshot Read(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var file = Path.GetFullPath(path);
            var asset = ReadPackage(file, token);
            token.ThrowIfCancellationRequested();
            var packagePath = ReadPackagePath(asset);
            var registryRecords = asset.AssetRegistryRecords ?? [];
            var registry = registryRecords.Where(record => record.TagMap.ContainsKey("ActorMetaDataClass")
                    && AssetInspector.Canonical(record.Path).Contains(".PersistentLevel.", StringComparison.OrdinalIgnoreCase))
                .ToLookup(record => AssetInspector.Canonical(record.Path).Split('.')[^1], StringComparer.Ordinal);
            var isExternalActor = packagePath?.Contains("/__ExternalActors__/", StringComparison.OrdinalIgnoreCase) == true
                || registryRecords.Any(record => record.TagMap.ContainsKey("ActorMetaDataClass")
                    && AssetInspector.Canonical(record.Path).Contains(".PersistentLevel.", StringComparison.OrdinalIgnoreCase));
            var exports = asset.Exports.Select((export, index) =>
            {
                token.ThrowIfCancellationRequested();
                var name = export.ObjectName.ToString();
                var data = (export as NormalExport)?.Data;
                var classPath = AssetInspector.ObjectPath(asset, export.ClassIndex?.Index ?? 0);
                var className = classPath[(classPath.LastIndexOf('.') + 1)..];
                var guid = ReadGuid(data, "ActorGuid");
                var isActor = !name.StartsWith("Default__", StringComparison.Ordinal)
                    && !className.EndsWith("Blueprint", StringComparison.Ordinal)
                    && !className.EndsWith("GeneratedClass", StringComparison.Ordinal)
                    && (registry.Contains(name) || guid != Guid.Empty || Find(data, "ActorLabel") != null);
                return new ExportEntry(index + 1, export.OuterIndex?.Index ?? 0, name,
                    AssetInspector.ObjectPath(asset, index + 1), classPath, export, data, guid, isActor);
            }).ToArray();
            var uniqueActorGuids = exports.Where(entry => entry.IsActor && entry.Guid != Guid.Empty).GroupBy(entry => entry.Guid)
                .Where(group => group.Count() == 1).Select(group => group.Key).ToHashSet();
            var primary = SelectPrimaryExport(exports, packagePath, isExternalActor);
            var anchors = IdentityAnchors(exports, primary is { IsActor: false } ? primary : null);
            var graphs = exports.Where(IsGraph).Select(entry => entry.Index).ToHashSet();
            var graphNodes = exports.Where(entry => IsNode(entry, graphs)).Select(entry => entry.Index).ToHashSet();
            // Display names, generated object suffixes and export indices can all change on save.
            foreach (var group in exports.Where(entry => graphs.Contains(entry.Index) || graphNodes.Contains(entry.Index))
                         .GroupBy(entry => ReadGuid(entry.Data, graphs.Contains(entry.Index) ? "GraphGuid" : "NodeGuid")))
            {
                if (group.Key == Guid.Empty || group.Count() != 1) continue;
                int index = group.First().Index;
                anchors.TryAdd(index, (graphs.Contains(index) ? "graph:" : "node:") + group.Key.ToString("D"));
            }
            var candidates = exports.ToDictionary(entry => entry.Index,
                entry =>
                {
                    token.ThrowIfCancellationRequested();
                    return MakeId(entry, exports, uniqueActorGuids, anchors);
                });
            var duplicates = candidates.Values.GroupBy(id => id, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var ids = candidates.ToDictionary(item => item.Key, item => duplicates.Contains(item.Value)
                ? $"{item.Value} [export {item.Key}]" : item.Value);
            var issues = new List<string>();
            if (duplicates.Count > 0) issues.Add(AssetText.Tr("assetcore.duplicatePaths", "存在重复对象路径，重复对象使用 Export 索引区分。"));
            var objects = new List<SnapshotObject>();
            var actors = new List<SnapshotActorContext>();
            foreach (var entry in exports)
            {
                token.ThrowIfCancellationRequested();
                var fields = new SortedDictionary<string, SnapshotField>(StringComparer.Ordinal);
                void Add(SnapshotField field)
                {
                    token.ThrowIfCancellationRequested();
                    Put(fields, field);
                }
                Put(fields, new("Object.Path", entry.Path, SnapshotValueKind.ObjectPath));
                if (entry.IsActor)
                {
                    var actor = ReadActorContext(asset, entry, ids[entry.Index], packagePath);
                    actors.Add(actor);
                    if (actor.MapPath != null)
                        Put(fields, new("Actor.Map", actor.MapPath, SnapshotValueKind.ObjectPath));
                    if (entry.Data != null)
                        Put(fields, new("Actor.DataLayers", actor.DataLayers.Count == 0 ? "∅" : string.Join("\n", actor.DataLayers),
                            SnapshotValueKind.ObjectPath));
                    if (isExternalActor)
                        AddWorldTransform(registry[entry.Name].ToArray(), fields);
                }
                if (entry == primary && entry.ClassPath == AssetPropertyKeys.StaticMeshClass)
                    StaticMeshRegistryFields.Add(registryRecords, entry.Name, entry.Path, packagePath, Add);
                if (entry.Data != null)
                {
                    foreach (var property in entry.Data)
                    {
                        token.ThrowIfCancellationRequested();
                        var key = FieldKey(property.Name.ToString());
                        if (entry.IsActor && key == "FolderPath") key = "Attachment.FolderPath";
                        if (property.ArrayIndex > 0) key += $"[{property.ArrayIndex}]";
                        if (key == "Attachment.AttachChildren")
                            AddAttachmentChildren(asset, property, key, Add);
                        else
                            SnapshotPropertyReader.Add(asset, property, key, Add, entry.ClassPath);
                    }
                }
                var node = graphNodes.Contains(entry.Index)
                    ? BlueprintPins.Read(asset, entry.Index, ids, entry.Export.Extras, Add, token) : null;
                SnapshotExportReader.Add(asset, entry.Export, Add, node?.BytesRead ?? 0);
                objects.Add(new(ids[entry.Index], entry.Outer > 0 ? ids[entry.Outer] : null, entry.Name, entry.ClassPath,
                    SnapshotExportReader.HasReadableProperties(entry.Export), fields.Values.ToArray()) { Blueprint = node });
            }
            if (graphNodes.Count > 0) AddBlueprintLinks(objects, token);
            if (objects.Count == 0) issues.Add(AssetText.Tr("assetcore.noExports", "包中没有导出对象。"));
            objects.Add(new("package", null, "包信息", "Package", true, ReadPackageFields(asset, packagePath, token)));
            var registryFields = ReadRegistryFields(registryRecords, token);
            if (registryFields.Length > 0)
                objects.Add(new("package:registry", "package", AssetText.Tr("assetcore.registryTags", "Asset Registry 标签"), "AssetRegistry", true, registryFields));
            var imports = ReadPackageImports(asset, token);
            if (imports.Length > 0)
                objects.Add(new("package:references", "package", "包级引用", "Package", true, imports));
            token.ThrowIfCancellationRequested();
            var attachments = AttachmentHierarchy.Read(asset, ids, actors, packagePath);
            var references = ExternalAssetReferences.Collect(asset, packagePath, objects, token);
            token.ThrowIfCancellationRequested();
            return new(file, objects, issues)
            {
                PackagePath = packagePath,
                MainClassPath = primary?.ClassPath ?? registryRecords.FirstOrDefault()?.ClassName,
                IsExternalActor = isExternalActor,
                Actors = actors,
                Attachments = attachments,
                ExternalReferences = references,
                Thumbnail = ReadThumbnail(asset, primary?.Name),
            };
        }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        {
            token.ThrowIfCancellationRequested();
            return new(path, [], [error.GetBaseException().Message]) { IsReadable = false };
        }
    }

    private static UAsset ReadPackage(string path, CancellationToken token)
    {
        using var stream = new AssetReadStream(path, token);
        using var reader = new AssetBinaryReader(stream);
        return AssetInspector.Parse(reader);
    }

    /// <summary>Reads editor thumbnails without loading export bodies or appended bulk data.</summary>
    public static AssetThumbnail? ReadThumbnail(string path, CancellationToken token = default)
    {
        using var file = new AssetReadStream(path, token);
        return ReadThumbnail(file, token);
    }

    public static AssetThumbnail? ReadThumbnail(byte[] header, CancellationToken token = default)
    {
        using var stream = new MemoryStream(header, writable: false);
        return ReadThumbnail(stream, token);
    }

    private static AssetThumbnail? ReadThumbnail(Stream stream, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var reader = new AssetBinaryReader(stream, false);
        var asset = new UAsset(reader, EngineVersion.UNKNOWN, null, false,
            CustomSerializationFlags.SkipLoadingExports | CustomSerializationFlags.SkipPreloadDependencyLoading);
        token.ThrowIfCancellationRequested();
        return ReadThumbnail(asset, Path.GetFileName(ReadPackagePath(asset)));
    }

    private static AssetThumbnail? ReadThumbnail(UAsset asset, string? primary)
    {
        var thumbnails = asset.Thumbnails;
        if (thumbnails is not { Count: > 0 }) return null;

        AssetThumbnail? fallback = null;
        foreach (var (key, value) in thumbnails)
        {
            var candidate = ReadImage(value);
            if (candidate == null) continue;
            if (primary == null
                || key.EndsWith("." + primary, StringComparison.OrdinalIgnoreCase)
                || key.EndsWith(" " + primary, StringComparison.OrdinalIgnoreCase)
                || key.Equals(primary, StringComparison.OrdinalIgnoreCase))
                return candidate;
            fallback ??= candidate;
        }
        return fallback;

        static AssetThumbnail? ReadImage(FObjectThumbnail? thumbnail)
        {
            if (thumbnail == null || thumbnail.Width <= 0 || thumbnail.Height is 0 or int.MinValue) return null;

            // UE uses a negative serialized height to mark JPEG. UAssetAPI stores the disk payload in CompressedImageData.
            var height = Math.Abs(thumbnail.Height);
            var pixelCount = (long)thumbnail.Width * height;
            if (thumbnail.CompressedImageData is { Length: > 0 } payload)
            {
                if (thumbnail.Height > 0 && IsRawBgra(payload) && !HasCompressedSignature(payload))
                    return new(thumbnail.Width, height, null, payload);
                return new(thumbnail.Width, height, payload, null);
            }

            return thumbnail.ImageData is { Length: > 0 } raw && IsRawBgra(raw)
                ? new(thumbnail.Width, height, null, raw) : null;

            bool IsRawBgra(byte[] bytes) => bytes.Length % 4 == 0 && bytes.Length / 4 == pixelCount;
        }

        static bool HasCompressedSignature(ReadOnlySpan<byte> bytes) => bytes is
            [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, ..] or [0xff, 0xd8, 0xff, ..];
    }

    // UAssetAPI exposes the serialized package name as FolderName. Temporary filenames
    // supplied by P4V are independent of this name.
    private static string? ReadPackagePath(UAsset asset)
    {
        var path = asset.FolderName?.ToString();
        return path != null && path.StartsWith('/') && path.IndexOf('/', 1) > 1
            && !path.EndsWith('/') && !path.Contains('.') ? path : null;
    }

    private static PropertyData? Find(IEnumerable<PropertyData>? properties, string name) =>
        properties?.FirstOrDefault(property => property.Name.ToString() == name);

    private static Guid ReadGuid(IEnumerable<PropertyData>? properties, string name) =>
        Find(properties, name)?.RawValue switch
        {
            Guid guid => guid,
            IEnumerable<PropertyData> values => values.OfType<GuidPropertyData>().FirstOrDefault()?.Value ?? Guid.Empty,
            _ => Guid.Empty,
        };

    private static bool IsGraph(ExportEntry entry) =>
        entry.ClassPath.EndsWith(".EdGraph", StringComparison.Ordinal)
        || Find(entry.Data, "GraphGuid") != null
        || (entry.ClassPath.EndsWith("Graph", StringComparison.Ordinal)
            && (Find(entry.Data, "Nodes") != null || Find(entry.Data, "Schema") != null));

    private static bool IsNode(ExportEntry entry, HashSet<int> graphs)
    {
        var name = entry.ClassPath[(entry.ClassPath.LastIndexOf('.') + 1)..];
        return name.StartsWith("K2Node_", StringComparison.Ordinal)
            || name.StartsWith("AnimGraphNode_", StringComparison.Ordinal)
            || name.StartsWith("EdGraphNode", StringComparison.Ordinal)
            || (graphs.Contains(entry.Outer) && (name.Contains("Node", StringComparison.Ordinal)
                || Find(entry.Data, "NodeGuid") != null || Find(entry.Data, "NodePosX") != null));
    }

    private static void AddBlueprintLinks(List<SnapshotObject> objects, CancellationToken token)
    {
        // A link is serialized on both ends. Resolve the remote PinId to a semantic
        // key first, so regenerating PinIds alone doesn't appear as rewiring.
        var nodes = objects.Where(item => item.Blueprint != null).ToDictionary(item => item.Id);
        var pins = nodes.Values.SelectMany(item => item.Blueprint!.Pins.Select(pin =>
            (Address: (item.Id, pin.Id), Pin: pin))).ToDictionary(item => item.Address, item => item.Pin);
        for (int i = 0; i < objects.Count; ++i)
        {
            token.ThrowIfCancellationRequested();
            var item = objects[i];
            if (item.Blueprint is not { } node) continue;
            var links = node.Pins.Where(pin => pin.Links.Count > 0).Select(LinkField);
            objects[i] = item with { Fields = item.Fields.Concat(links).OrderBy(field => field.Key, StringComparer.Ordinal).ToArray() };
        }

        SnapshotField LinkField(BlueprintPin pin)
        {
            var targets = pin.Links.Select(link =>
                (link.ObjectId, Pin: pins.GetValueOrDefault((link.ObjectId, link.PinId)))).ToArray();
            var labels = targets.Select(t => $"{nodes.GetValueOrDefault(t.ObjectId)?.Name ?? "?"} · {t.Pin?.Label ?? AssetText.Tr("assetcore.unresolved", "未解析")}");
            var keys = targets.Select(t => $"{t.ObjectId}\0{t.Pin?.Key}").Order(StringComparer.Ordinal);
            var kind = targets.Any(t => t.Pin == null) ? SnapshotValueKind.Unavailable : SnapshotValueKind.Text;
            return new(pin.Key + ".Links", string.Join("\n", labels.Order(StringComparer.Ordinal)), kind)
            {
                LinkIdentity = string.Join("\n", keys),
            };
        }
    }

    private static ExportEntry? SelectPrimaryExport(ExportEntry[] exports, string? packagePath, bool isExternalActor)
    {
        if (isExternalActor && exports.FirstOrDefault(entry => entry.IsActor) is { } actor) return actor;
        var basename = packagePath?.Split('/')[^1];
        return exports.FirstOrDefault(entry => entry.Outer == 0 &&
                   entry.Name.Equals(basename, StringComparison.OrdinalIgnoreCase))
            ?? exports.FirstOrDefault(entry => entry.Outer <= 0 && entry.Export.bIsAsset)
            ?? exports.FirstOrDefault(entry => entry.Outer <= 0 && entry.ClassPath != "/Script/CoreUObject.MetaData");
    }

    private static Dictionary<int, string> IdentityAnchors(ExportEntry[] exports, ExportEntry? primary)
    {
        var anchors = new Dictionary<int, string>();
        if (primary == null) return anchors;

        var assetId = $"asset:{primary.ClassPath}";
        anchors.Add(primary.Index, assetId);
        if (!primary.ClassPath.EndsWith("Blueprint", StringComparison.Ordinal)) return anchors;

        AddGeneratedClass("GeneratedClass", "generated-class");
        AddGeneratedClass("SkeletonGeneratedClass", "skeleton-generated-class");
        return anchors;

        void AddGeneratedClass(string property, string role)
        {
            var generated = LinkedExport(Find(primary.Data, property)?.RawValue as FPackageIndex);
            if (generated?.Export is not ClassExport generatedClass) return;

            var classId = $"{assetId}/role:{role}";
            if (!anchors.TryAdd(generated.Index, classId)) return;

            // A generated class and its CDO are usually package-level exports with no Outer to the Blueprint.
            var defaultObject = LinkedExport(generatedClass.ClassDefaultObject);
            if (defaultObject != null && defaultObject.Export.ClassIndex?.Index == generated.Index)
                anchors.TryAdd(defaultObject.Index, $"{classId}/role:default-object");

            var ubergraph = LinkedExport(Find(generated.Data, "UberGraphFunction")?.RawValue as FPackageIndex);
            if (ubergraph?.Export is not FunctionExport || ubergraph.Outer != generated.Index)
                ubergraph = exports.FirstOrDefault(entry => entry.Outer == generated.Index && entry.Export is FunctionExport
                    && entry.Name.Equals($"ExecuteUbergraph_{primary.Name}", StringComparison.OrdinalIgnoreCase));
            if (ubergraph != null) anchors.TryAdd(ubergraph.Index, $"{classId}/role:ubergraph-function");
        }

        ExportEntry? LinkedExport(FPackageIndex? index) => index is { Index: > 0 } && index.Index <= exports.Length
            ? exports[index.Index - 1] : null;
    }

    private static string MakeId(ExportEntry entry, ExportEntry[] exports, HashSet<Guid> uniqueActorGuids,
        IReadOnlyDictionary<int, string> anchors)
    {
        var subobjects = new Stack<string>();
        var owner = entry;
        while (true)
        {
            if (owner.IsActor && uniqueActorGuids.Contains(owner.Guid))
                return $"actor:{owner.Guid:D}" + (subobjects.Count == 0 ? "" : "/" + string.Join('/', subobjects));
            if (anchors.TryGetValue(owner.Index, out var anchor))
                return anchor + (subobjects.Count == 0 ? "" : "/" + string.Join('/', subobjects));
            if (owner.Outer <= 0) return "object:" + entry.Path;
            subobjects.Push(owner.Name);
            owner = exports[owner.Outer - 1];
        }
    }

    private static SnapshotActorContext ReadActorContext(UAsset asset, ExportEntry entry, string id, string? packagePath)
    {
        var label = Find(entry.Data, "ActorLabel")?.RawValue?.ToString();
        var layers = (entry.Data ?? []).Where(property => LayerProperties.Contains(property.Name.ToString()))
            .SelectMany(property => LayerPaths(asset, property)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var map = ActorMap(entry.Path, packagePath);
        return new(id, entry.Name, string.IsNullOrWhiteSpace(label) ? entry.Name : label, map, layers);
    }

    private static string? ActorMap(string actorPath, string? packagePath)
    {
        var dot = actorPath.IndexOf('.');
        if (actorPath.StartsWith('/') && dot > 0 && actorPath.Contains(".PersistentLevel.", StringComparison.OrdinalIgnoreCase))
            return actorPath[..dot];

        const string externalActors = "/__ExternalActors__/";
        var offset = packagePath?.IndexOf(externalActors, StringComparison.OrdinalIgnoreCase) ?? -1;
        if (packagePath == null || offset < 0) return null;
        var tail = packagePath[(offset + externalActors.Length)..].Split('/');
        // External actor packages can have a reserved __variant__ segment before the map path.
        var first = tail[0].Length > 4 && tail[0].StartsWith("__", StringComparison.Ordinal)
            && tail[0].EndsWith("__", StringComparison.Ordinal) ? 1 : 0;
        return tail.Length >= first + 4
            ? packagePath[..offset] + "/" + string.Join('/', tail[first..^3])
            : null;
    }

    private static string FieldKey(string name) => name switch
    {
        "ActorGuid" => "Actor.GUID",
        "ActorLabel" => "Actor.Label",
        "DataLayerAssets" or "DataLayers" or "ExternalDataLayerAsset" => "Actor.Serialized." + name,
        "RootComponent" or "AttachParent" or "AttachChildren" or "AttachSocketName" => "Attachment." + name,
        "RelativeLocation" => "Relative.Location (cm)",
        "RelativeRotation" => "Relative.Rotation (Pitch, Yaw, Roll °)",
        "RelativeScale3D" => "Relative.Scale",
        "bAbsoluteLocation" or "bAbsoluteRotation" or "bAbsoluteScale" => "Relative." + name,
        _ => name,
    };

    private static void AddAttachmentChildren(UAsset asset, PropertyData property, string key, Action<SnapshotField> add)
    {
        var children = new List<SnapshotField>();
        SnapshotPropertyReader.Add(asset, property, key, children.Add);
        if (children.Count == 1 && children[0].Key == key)
        {
            add(children[0]);
            return;
        }

        var values = children.Select(child => child.Value).Order(StringComparer.OrdinalIgnoreCase);
        var kind = children.Any(child => child.Kind == SnapshotValueKind.Unavailable)
            ? SnapshotValueKind.Unavailable : SnapshotValueKind.ObjectPath;
        add(new(key, string.Join("\n", values), kind));
    }

    private static void AddWorldTransform(FAssetRegistryRecord[] records, SortedDictionary<string, SnapshotField> fields)
    {
        var transform = records.Length == 1 && records[0].TagMap.TryGetValue("ActorMetaData", out var metadata)
            ? ActorTransformReader.Read(metadata) : null;
        if (transform == null)
        {
            Put(fields, new("World.Translation (cm)", AssetText.Tr("assetcore.undecoded", "未解出"), SnapshotValueKind.Unavailable));
            Put(fields, new("World.Rotation (X, Y, Z, W)", AssetText.Tr("assetcore.undecoded", "未解出"), SnapshotValueKind.Unavailable));
            Put(fields, new("World.Scale", AssetText.Tr("assetcore.undecoded", "未解出"), SnapshotValueKind.Unavailable));
            return;
        }
        var (translation, rotation, scale) = transform;
        Put(fields, Numeric("World.Translation (cm)", SnapshotValueKind.Vector, translation.X, translation.Y, translation.Z));
        Put(fields, Numeric("World.Rotation (X, Y, Z, W)", SnapshotValueKind.Quaternion, rotation.X, rotation.Y, rotation.Z, rotation.W));
        Put(fields, Numeric("World.Scale", SnapshotValueKind.Vector, scale.X, scale.Y, scale.Z));
    }

    private static IEnumerable<string> LayerPaths(UAsset asset, PropertyData property)
    {
        if (property.RawValue is IEnumerable<PropertyData> children)
        {
            foreach (var path in children.SelectMany(child => LayerPaths(asset, child))) yield return path;
        }
        else
        {
            var path = property.RawValue switch
            {
                FPackageIndex reference when reference.Index != 0 => AssetInspector.ObjectPath(asset, reference.Index),
                FSoftObjectPath reference => AssetInspector.SoftObjectPath(reference),
                FName or FString or string => AssetInspector.Canonical(property.RawValue.ToString() ?? ""),
                _ => ""
            };
            if (path.Length > 0 && path != "None") yield return path;
        }
    }

    private static SnapshotField[] ReadPackageImports(UAsset asset, CancellationToken token)
    {
        var fields = new SortedDictionary<string, SnapshotField>(StringComparer.Ordinal);
        for (var index = 0; index < asset.Imports.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var import = asset.Imports[index];
            var path = AssetInspector.ObjectPath(asset, -index - 1);
            var classPath = $"{import.ClassPackage}.{import.ClassName}";
            var key = $"Import[{path}] ({classPath})";
            var package = import.PackageName?.ToString();
            var detail = package is { Length: > 0 } and not "None" ? $"{path}  [{package}]" : path;
            if (import.bImportOptional) detail += "  (Optional)";
            if (!fields.ContainsKey(key)) Put(fields, new(key, detail));
        }
        AddPaths("SoftPackage", (asset.SoftPackageReferenceList ?? []).Select(name => name.ToString()));
        AddPaths("SoftObject", (asset.SoftObjectPathList ?? []).Select(AssetInspector.SoftObjectPath));
        foreach (var dependency in asset.ExtraPackageDependencies ?? [])
        {
            token.ThrowIfCancellationRequested();
            Put(fields, new($"ExtraPackage[{dependency.Key}]", dependency.Value.ToString(CultureInfo.InvariantCulture)));
        }
        return fields.Values.ToArray();

        void AddPaths(string kind, IEnumerable<string> paths)
        {
            foreach (var path in paths.Where(path => path.Length > 0 && path != "None").Distinct(StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                Put(fields, new($"{kind}[{path}]", path, SnapshotValueKind.ObjectPath));
            }
        }
    }

    private static SnapshotField[] ReadRegistryFields(IEnumerable<FAssetRegistryRecord> records, CancellationToken token)
    {
        var fields = new SortedDictionary<string, SnapshotField>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            token.ThrowIfCancellationRequested();
            var key = $"Registry[{record.Path}]";
            Put(fields, new(key + ".Class", record.ClassName, SnapshotValueKind.ObjectPath));
            foreach (var tag in record.TagMap)
                Put(fields, new($"{key}.{tag.Key}", tag.Value));
        }
        return fields.Values.ToArray();
    }

    private static SnapshotField[] ReadPackageFields(UAsset asset, string? packagePath, CancellationToken token)
    {
        var fields = new SortedDictionary<string, SnapshotField>(StringComparer.Ordinal);
        void Add(SnapshotField field)
        {
            token.ThrowIfCancellationRequested();
            Put(fields, field);
        }
        void Value(string key, object? value) => SnapshotPropertyReader.AddValue(asset, value, key, Add);

        if (packagePath != null) Add(new("Package.Path", packagePath, SnapshotValueKind.ObjectPath));
        Value("Package.Flags", asset.PackageFlags);
        Value("Package.Guid", asset.PackageGuid);
        Value("Package.PersistentGuid", asset.PersistentGuid);
        Value("Package.Source", asset.PackageSource);
        Value("Package.IsUnversioned", asset.IsUnversioned);
        Value("Package.Version.UE4", asset.ObjectVersion);
        Value("Package.Version.UE5", asset.ObjectVersionUE5);
        Value("Package.Version.Licensee", asset.FileVersionLicenseeUE);
        Value("Package.LocalizationId", asset.LocalizationId);
        AddEngineVersion("Package.Engine", asset.RecordedEngineVersion);
        AddEngineVersion("Package.CompatibleEngine", asset.RecordedCompatibleWithEngineVersion);
        foreach (var version in asset.CustomVersionContainer ?? [])
            Value($"Package.CustomVersion[{version.Key:D}]", version.Version);
        foreach (var chunk in (asset.ChunkIDs ?? []).Distinct())
            Value($"Package.Chunk[{chunk}]", chunk);
        if (asset.SearchableNames is { Count: > 0 }) Value("Package.SearchableNames", asset.SearchableNames);
        if (asset.ImportTypeHierarchies is { Count: > 0 }) Value("Package.ImportTypeHierarchies", asset.ImportTypeHierarchies);
        if (asset.GatherableTextData is { Count: > 0 }) Value("Package.GatherableText", asset.GatherableTextData);
        if (asset.MetaData != null) Value("Package.MetaData", asset.MetaData);
        if (asset.WorldTileInfo != null) Value("Package.WorldTileInfo", asset.WorldTileInfo);
        AddOpaqueSection("Package.BulkData", asset.BulkData);
        AddOpaqueSection("Package.AdditionalFiles", asset.AdditionalFiles);
        AddOpaqueSection("Package.Trailer", asset.Trailer);
        var resources = asset.DataResources ?? [];
        for (var index = 0; index < resources.Count; index++)
        {
            var resource = resources[index];
            Value($"Package.Resource[{index}].Owner", resource.OuterIndex);
            Value($"Package.Resource[{index}].Flags", resource.Flags);
            Value($"Package.Resource[{index}].CookedIndex", resource.CookedIndex);
            Value($"Package.Resource[{index}].RawSize", resource.RawSize);
            Value($"Package.Resource[{index}].LegacyBulkDataFlags", resource.LegacyBulkDataFlags);
        }
        return fields.Values.ToArray();

        void AddEngineVersion(string key, FEngineVersion engine)
        {
            Value(key + ".Version", $"{engine.Major}.{engine.Minor}.{engine.Patch}");
            Value(key + ".Changelist", engine.Changelist);
            Value(key + ".Branch", engine.Branch);
        }

        void AddOpaqueSection(string key, byte[]? bytes)
        {
            if (bytes is { Length: > 0 }) Add(SnapshotField.Opaque(key, bytes));
        }
    }

    private static SnapshotField Numeric(string key, SnapshotValueKind kind, params double[] values) => values.All(double.IsFinite)
        ? new(key, "(" + string.Join(", ", values.Select(value => value.ToString("G", CultureInfo.InvariantCulture))) + ")", kind, values)
        : new(key, AssetText.Tr("assetcore.nonFinite", "非有限数值"), SnapshotValueKind.Unavailable);

    private static void Put(SortedDictionary<string, SnapshotField> fields, SnapshotField field)
    {
        if (!fields.TryAdd(field.Key, field))
            fields[field.Key] = new(field.Key, AssetText.Tr("assetcore.duplicatePropertyPath", "重复属性路径"), SnapshotValueKind.Unavailable);
    }

    private sealed record ExportEntry(int Index, int Outer, string Name, string Path, string ClassPath,
        Export Export, List<PropertyData>? Data, Guid Guid, bool IsActor);
}
