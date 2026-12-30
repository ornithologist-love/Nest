using System.Text.Json.Serialization;

namespace HeronUAssetDiff.Core;

public enum ComparisonKind { Unchanged, Added, Removed, Modified, Unavailable }
public enum DiffImportance { Business, Diagnostic }
public enum DiffSection { Property, Attachment, ExternalReferences }

public sealed record FieldComparison(string Key, string? Left, string? Right, ComparisonKind Kind)
{
    public DiffImportance Importance { get; init; }
    public string Group { get; init; } = "属性";
    public string? DisplayLeft { get; init; }
    public string? DisplayRight { get; init; }
    public string? Delta { get; init; }
    public bool OpaqueChanged { get; init; }
    public string? LeftOpaqueHash { get; init; }
    public string? RightOpaqueHash { get; init; }
    public AssetReferenceKind? LeftReferenceKind { get; init; }
    public AssetReferenceKind? RightReferenceKind { get; init; }
    [JsonIgnore] public bool? LeftBoolean { get; init; }
    [JsonIgnore] public bool? RightBoolean { get; init; }
}

public sealed record ObjectComparison(
    string Id, string? ParentId, string Name, string ClassPath, ComparisonKind Kind, IReadOnlyList<FieldComparison> Fields)
{
    public DiffImportance Importance { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LeftSourceId { get; init; }
}

public sealed record DiffSummaryItem(string ObjectId, string FieldKey, string Text)
{
    public bool IsWarning { get; init; }
    public DiffSection Section { get; init; }
    public string? RiskLabel { get; init; }
}
public sealed record DiffSummary(IReadOnlyList<DiffSummaryItem> Items, int DiagnosticChanges);
public sealed record AssetDiffResult(IReadOnlyList<ObjectComparison> Objects, DiffSummary Summary,
    AttachmentComparison Attachments, IReadOnlyList<AssetReferenceChange> ExternalReferences);

public static class AssetSnapshotComparer
{
    public const string ExternalReferencesViewId = "view:external-references";
    private static readonly StringComparer ObjectIdentity = StringComparer.OrdinalIgnoreCase;

    public static AssetDiffResult Analyze(AssetSnapshot left, AssetSnapshot right, bool exact = false,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        left = AssetSnapshotAlignment.AlignLeft(left, right, out var originalLeftIds, token);
        var objects = CompareAligned(left, right, exact, originalLeftIds, token);
        var bothReadable = left.IsReadable && right.IsReadable;
        token.ThrowIfCancellationRequested();
        var attachments = AttachmentHierarchy.Compare(left.Attachments, right.Attachments);
        var references = bothReadable
            ? ExternalAssetReferences.Compare(left, right, token).Select(change =>
            {
                var edge = change.Left;
                return edge?.SourceObjectId is { } id && originalLeftIds.TryGetValue(id, out var originalId)
                    ? change with { Left = edge with { SourceObjectId = originalId } } : change;
            }).ToArray()
            : [];
        var referenceChanges = references.Where(reference => IsChange(reference.Kind)).ToArray();
        var summary = Summarize(objects, structured: true, token);
        var items = new List<DiffSummaryItem>();
        foreach (var reference in referenceChanges.Where(reference => reference.Risk != AssetReferenceRisk.None))
            items.Add(ReferenceSummary(reference));
        foreach (var change in attachments.Changes)
            items.Add(new(change.NodeId, change.Id, change.Text) { Section = DiffSection.Attachment });
        foreach (var reference in referenceChanges.Where(reference => reference.Risk == AssetReferenceRisk.None))
            items.Add(ReferenceSummary(reference));
        items.AddRange(summary.Items);
        token.ThrowIfCancellationRequested();
        return new(objects, new(items, summary.DiagnosticChanges), attachments, references);
    }

    private static DiffSummaryItem ReferenceSummary(AssetReferenceChange reference) =>
        new(ExternalReferencesViewId, reference.Id, reference.SummaryText)
        {
            Section = DiffSection.ExternalReferences,
            IsWarning = reference.Risk != AssetReferenceRisk.None,
            RiskLabel = reference.RiskLabel,
        };

    public static IReadOnlyList<ObjectComparison> Compare(AssetSnapshot left, AssetSnapshot right, bool exact = false)
    {
        left = AssetSnapshotAlignment.AlignLeft(left, right, out var originalLeftIds);
        return CompareAligned(left, right, exact, originalLeftIds, CancellationToken.None);
    }

    private static IReadOnlyList<ObjectComparison> CompareAligned(AssetSnapshot left, AssetSnapshot right, bool exact,
        IReadOnlyDictionary<string, string> originalLeftIds, CancellationToken token)
    {
        var leftObjects = left.Objects.ToDictionary(item => item.Id, ObjectIdentity);
        var rightObjects = right.Objects.ToDictionary(item => item.Id, ObjectIdentity);
        var leftOwners = AssetSnapshotAlignment.PrimaryRoleOwners(left);
        var rightOwners = AssetSnapshotAlignment.PrimaryRoleOwners(right);
        var leftPaths = LocalPaths(left);
        var rightPaths = LocalPaths(right);
        var results = new List<ObjectComparison>();

        foreach (var id in leftObjects.Keys.Union(rightObjects.Keys, ObjectIdentity).Order(ObjectIdentity))
        {
            token.ThrowIfCancellationRequested();
            leftObjects.TryGetValue(id, out var before);
            rightObjects.TryGetValue(id, out var after);

            var display = after ?? before!;
            var group = DiagnosticObjectGroup(display);
            originalLeftIds.TryGetValue(id, out var originalId);
            var compareByRole = originalId != null || ObjectIdentity.Equals(id, "asset:" + display.ClassPath);
            var fields = CompareFields(before, after, left, right, group, exact, compareByRole, leftPaths, rightPaths, token);
            var kind = ObjectKind(before, after, left.IsReadable, right.IsReadable, fields);
            var parentId = display.ParentId ?? (after != null ? rightOwners : leftOwners).GetValueOrDefault(id);
            results.Add(new(display.Id, parentId, display.Name, display.ClassPath, kind, fields)
            {
                Importance = group == null ? DiffImportance.Business : DiffImportance.Diagnostic,
                LeftSourceId = originalId,
            });
        }

        return results;
    }

    public static DiffSummary Summarize(IReadOnlyList<ObjectComparison> objects) => Summarize(objects, structured: false);

    private static DiffSummary Summarize(IReadOnlyList<ObjectComparison> objects, bool structured, CancellationToken token = default)
    {
        var changes = new List<DiffSummaryItem>();
        var warnings = new List<DiffSummaryItem>();
        var diagnosticChanges = 0;
        foreach (var item in objects)
        {
            token.ThrowIfCancellationRequested();
            var label = item.Fields.FirstOrDefault(field => field.Key == "Actor.Label");
            var displayName = label?.Right ?? label?.Left;
            if (string.IsNullOrWhiteSpace(displayName)) displayName = item.Name;
            var opaque = item.Fields.Where(field => field.OpaqueChanged).ToArray();
            if (opaque.Length > 0)
                warnings.Add(new(item.Id, opaque[0].Key, AssetText.Tr("assetcore.opaqueByteChanges", "{0} · {1} 处未解码字节变化", displayName, opaque.Length)) { IsWarning = true });

            diagnosticChanges += item.Fields.Count(field => field.Importance == DiffImportance.Diagnostic && IsChange(field.Kind));
            if (item.Importance == DiffImportance.Diagnostic) continue;
            if (item.Kind is ComparisonKind.Added or ComparisonKind.Removed)
            {
                changes.Add(new(item.Id, "", (item.Kind == ComparisonKind.Added ? AssetText.Tr("assetcore.addedPrefix", "新增 ") : AssetText.Tr("assetcore.deletedPrefix", "删除 ")) + displayName));
                continue;
            }

            var business = item.Fields.Where(field => field.Importance == DiffImportance.Business && IsChange(field.Kind)
                && (!structured || field.Group is not ("外部资产引用" or "组件挂接"))).ToArray();
            var other = new List<FieldComparison>();
            foreach (var field in business.OrderBy(field => SummaryOrder(field.Key)))
            {
                token.ThrowIfCancellationRequested();
                var text = SummaryText(field);
                if (text != null) changes.Add(new(item.Id, field.Key, text));
                else other.Add(field);
            }
            if (other.Count > 0)
                changes.Add(new(item.Id, other[0].Key, AssetText.Tr("assetcore.propertyChanges", "{0} · {1} 项属性变化", displayName, other.Count)));
        }

        changes.AddRange(warnings);
        return new(changes, diagnosticChanges);
    }

    private static ComparisonKind ObjectKind(SnapshotObject? before, SnapshotObject? after, bool leftReadable,
        bool rightReadable, IReadOnlyList<FieldComparison> fields)
    {
        if (before is null) return leftReadable ? ComparisonKind.Added : ComparisonKind.Unavailable;
        if (after is null) return rightReadable ? ComparisonKind.Removed : ComparisonKind.Unavailable;
        if (fields.Any(field => IsChange(field.Kind))) return ComparisonKind.Modified;
        return fields.Any(field => field.Kind == ComparisonKind.Unavailable) ? ComparisonKind.Unavailable : ComparisonKind.Unchanged;
    }

    private static List<FieldComparison> CompareFields(
        SnapshotObject? before, SnapshotObject? after, AssetSnapshot leftAsset, AssetSnapshot rightAsset,
        string? objectGroup, bool exact, bool compareByRole,
        IReadOnlyDictionary<string, SnapshotObject> leftPaths, IReadOnlyDictionary<string, SnapshotObject> rightPaths,
        CancellationToken token)
    {
        var leftFields = OrderedFields(before?.Fields ?? [], token);
        var rightFields = ReferenceEquals(before?.Fields, after?.Fields)
            ? leftFields : OrderedFields(after?.Fields ?? [], token);
        var fields = new List<FieldComparison>(Math.Max(leftFields.Count, rightFields.Count) + 4);
        var leftReadable = leftAsset.IsReadable;
        var rightReadable = rightAsset.IsReadable;

        void CompareIntrinsic(string key, string? left, string? right, SnapshotValueKind kind, string? diagnostic = null)
        {
            if (left is null && right is null) return;
            fields.Add(CompareField(key, left is null ? null : new(key, left, kind),
                right is null ? null : new(key, right, kind), leftReadable, rightReadable, diagnostic ?? objectGroup, exact));
        }

        CompareIntrinsic("Object.Name", before?.Name, after?.Name, SnapshotValueKind.Text,
            compareByRole ? "对象标识" : null);
        CompareIntrinsic("Object.Class", before?.ClassPath, after?.ClassPath, SnapshotValueKind.ObjectPath);
        CompareIntrinsic("Object.Owner", before?.ParentId, after?.ParentId, SnapshotValueKind.ObjectPath);

        var objectPresenceChanged = (before is null && leftReadable) || (after is null && rightReadable);
        var leftIndex = 0;
        var rightIndex = 0;
        while (leftIndex < leftFields.Count || rightIndex < rightFields.Count)
        {
            token.ThrowIfCancellationRequested();
            var left = leftIndex < leftFields.Count ? leftFields[leftIndex] : null;
            var right = rightIndex < rightFields.Count ? rightFields[rightIndex] : null;
            var order = left == null ? 1 : right == null ? -1 : StringComparer.Ordinal.Compare(left.Key, right.Key);
            if (order <= 0) leftIndex++;
            else left = null;
            if (order >= 0) rightIndex++;
            else right = null;

            var key = left?.Key ?? right!.Key;
            var leftLocal = ResolveLocal(left, leftPaths);
            var rightLocal = ResolveLocal(right, rightPaths);
            var referenceScope = ResolveReferenceScope(left, right, leftAsset.PackagePath, rightAsset.PackagePath);
            bool pin = key.StartsWith("Pins.", StringComparison.Ordinal);
            fields.Add(CompareField(key, left, right,
                (before?.PropertiesReadable ?? leftReadable) && (!pin || before?.Blueprint?.PinsReadable != false),
                (after?.PropertiesReadable ?? rightReadable) && (!pin || after?.Blueprint?.PinsReadable != false), objectGroup, exact, objectPresenceChanged,
                referenceScope, leftLocal, rightLocal));
        }

        if (before?.PropertiesReadable == false || after?.PropertiesReadable == false)
        {
            var sameRaw = fields.Any(field => field.Key == "Export.RawData" && field.LeftOpaqueHash != null
                && field.RightOpaqueHash != null && field.Kind == ComparisonKind.Unchanged);
            var leftCoverage = Coverage(before);
            var rightCoverage = Coverage(after);
            fields.Add(new("Object.Properties", leftCoverage, rightCoverage,
                sameRaw ? ComparisonKind.Unchanged : ComparisonKind.Unavailable)
            {
                Importance = DiffImportance.Diagnostic,
                Group = "解析覆盖",
                DisplayLeft = leftCoverage,
                DisplayRight = rightCoverage,
            });
        }

        return fields;
    }

    private static IReadOnlyList<SnapshotField> OrderedFields(IReadOnlyList<SnapshotField> fields, CancellationToken token)
    {
        // Reader snapshots already have unique ordinal keys. Public snapshot callers can supply unsorted lists.
        for (var index = 1; index < fields.Count; index++)
        {
            if ((index & 1023) == 0) token.ThrowIfCancellationRequested();
            if (StringComparer.Ordinal.Compare(fields[index - 1].Key, fields[index].Key) >= 0)
                return fields.ToDictionary(field => field.Key, StringComparer.Ordinal).Values
                    .OrderBy(field => field.Key, StringComparer.Ordinal).ToArray();
        }
        return fields;
    }

    private static string? Coverage(SnapshotObject? item) => item is null ? null : item.PropertiesReadable ? AssetText.Tr("assetcore.readable", "可读") : AssetText.Tr("assetcore.unresolved", "未解析");

    private static FieldComparison CompareField(string key, SnapshotField? left, SnapshotField? right,
        bool leftReadable, bool rightReadable, string? objectGroup, bool exact, bool objectPresenceChanged = false,
        AssetReferenceScope referenceScope = AssetReferenceScope.Unknown,
        SnapshotObject? leftLocal = null, SnapshotObject? rightLocal = null)
    {
        var leftHash = left?.OpaqueHash;
        var rightHash = right?.OpaqueHash;
        var opaque = leftHash != null || rightHash != null;
        var equalOpaque = leftHash != null && rightHash != null && ObjectIdentity.Equals(leftHash, rightHash);
        var opaqueChanged = leftHash != null && rightHash != null && !equalOpaque;
        ComparisonKind kind;
        if (opaque && objectPresenceChanged)
            kind = left is null ? ComparisonKind.Added : ComparisonKind.Removed;
        else if (opaque)
            kind = equalOpaque ? ComparisonKind.Unchanged : ComparisonKind.Unavailable;
        else if (left?.Kind == SnapshotValueKind.Unavailable || right?.Kind == SnapshotValueKind.Unavailable
            || (left is null && !leftReadable) || (right is null && !rightReadable))
            kind = ComparisonKind.Unavailable;
        else if (left is null)
            kind = ComparisonKind.Added;
        else if (right is null)
            kind = ComparisonKind.Removed;
        else
            kind = ValuesEqual(left, right, exact, leftLocal, rightLocal) ? ComparisonKind.Unchanged : ComparisonKind.Modified;

        var diagnosticGroup = DiagnosticFieldGroup(key) ?? objectGroup
            ?? (referenceScope == AssetReferenceScope.Script ? "包级引用" : null);
        var group = diagnosticGroup ?? (opaque ? "解析覆盖" : BusinessFieldGroup(key, referenceScope));
        return new(key, left?.Value, right?.Value, kind)
        {
            Importance = diagnosticGroup != null || opaque ? DiffImportance.Diagnostic : DiffImportance.Business,
            Group = group,
            DisplayLeft = leftLocal?.Name ?? DiffNumeric.Display(left, exact),
            DisplayRight = rightLocal?.Name ?? DiffNumeric.Display(right, exact),
            Delta = kind == ComparisonKind.Modified ? DiffNumeric.Delta(left, right, exact) : null,
            OpaqueChanged = opaqueChanged,
            LeftOpaqueHash = leftHash,
            RightOpaqueHash = rightHash,
            LeftReferenceKind = left?.ReferenceKind,
            RightReferenceKind = right?.ReferenceKind,
            LeftBoolean = left?.BooleanValue,
            RightBoolean = right?.BooleanValue,
        };
    }

    private static AssetReferenceScope ResolveReferenceScope(SnapshotField? left, SnapshotField? right,
        string? leftPackage, string? rightPackage)
    {
        var first = ExternalAssetReferences.Classify(left?.ReferenceTarget, leftPackage);
        var second = ExternalAssetReferences.Classify(right?.ReferenceTarget, rightPackage);
        if (first == AssetReferenceScope.External || second == AssetReferenceScope.External) return AssetReferenceScope.External;
        if (first is AssetReferenceScope.LocalObject or AssetReferenceScope.WorldObject ||
            second is AssetReferenceScope.LocalObject or AssetReferenceScope.WorldObject) return AssetReferenceScope.LocalObject;
        return first == AssetReferenceScope.Script || second == AssetReferenceScope.Script
            ? AssetReferenceScope.Script : AssetReferenceScope.Unknown;
    }

    public static IReadOnlyDictionary<string, SnapshotObject> LocalPaths(AssetSnapshot asset)
    {
        var entries = new Dictionary<string, SnapshotObject>(ObjectIdentity);
        var ambiguous = new HashSet<string>(ObjectIdentity);
        foreach (var item in asset.Objects)
        {
            if (item.Fields.FirstOrDefault(field => field.Key == "Object.Path")?.Value is not { Length: > 0 } value) continue;
            var path = AssetInspector.Canonical(value);
            Add(path, item);
            if (!path.StartsWith('/') && asset.PackagePath is { } package) Add($"{package}.{path}", item);
        }
        return entries;

        void Add(string path, SnapshotObject item)
        {
            if (ambiguous.Contains(path) || entries.TryAdd(path, item)) return;
            if (ObjectIdentity.Equals(entries[path].Id, item.Id)) return;
            entries.Remove(path);
            ambiguous.Add(path);
        }
    }

    private static SnapshotObject? ResolveLocal(SnapshotField? field, IReadOnlyDictionary<string, SnapshotObject> paths) =>
        field?.ReferenceTarget is { ObjectPath: { } path } && paths.TryGetValue(AssetInspector.Canonical(path), out var target)
            ? target : null;

    private static bool ValuesEqual(SnapshotField left, SnapshotField right, bool exact,
        SnapshotObject? leftLocal, SnapshotObject? rightLocal)
    {
        if (left.Kind != right.Kind) return false;
        if (left.LinkIdentity != null || right.LinkIdentity != null)
            return StringComparer.Ordinal.Equals(left.LinkIdentity, right.LinkIdentity);
        if (left.Kind == SnapshotValueKind.ObjectPath)
            return (left.ReferenceKind is null || right.ReferenceKind is null || left.ReferenceKind == right.ReferenceKind)
                && (leftLocal != null && rightLocal != null
                    ? ObjectIdentity.Equals(leftLocal.Id, rightLocal.Id)
                    : ObjectIdentity.Equals(AssetInspector.Canonical(left.Value), AssetInspector.Canonical(right.Value)));
        return left.Numbers is { } a && right.Numbers is { } b
            ? DiffNumeric.Equal(left.Kind, a, b, exact)
            : StringComparer.Ordinal.Equals(left.Value, right.Value);
    }

    private static string? DiagnosticObjectGroup(SnapshotObject item)
    {
        if (ObjectIdentity.Equals(item.Id, "package")) return "包信息";
        if (ObjectIdentity.Equals(item.Id, "package:registry")) return "Asset Registry";
        if (item.Id.StartsWith("package:", StringComparison.OrdinalIgnoreCase)) return "包级引用";
        if (item.ClassPath is "/Script/Engine.MaterialEditorOnlyData" or "/Script/Engine.MaterialInterfaceEditorOnlyData"
            or "/Script/Engine.MaterialInstanceEditorOnlyData" or "/Script/Engine.MaterialFunctionEditorOnlyData"
            or "/Script/Engine.MaterialFunctionInterfaceEditorOnlyData" or "/Script/Engine.ThumbnailInfo")
            return "Export 元数据";
        return item.ClassPath.Split('.').LastOrDefault() switch
        {
            "MetaData" or "AssetImportData" or "FbxStaticMeshImportData" or "FbxSkeletalMeshImportData"
                or "SceneThumbnailInfo" or "SceneThumbnailInfoWithPrimitive" => "Export 元数据",
            _ => null,
        };
    }

    private static string? DiagnosticFieldGroup(string key)
    {
        if (key is "Object.Path" or "Actor.GUID") return "对象标识";
        if (In(key, "NodeGuid") || In(key, "GraphGuid")) return "对象标识";
        if (key is "NodePosX" or "NodePosY" or "NodeWidth" or "NodeHeight") return "蓝图布局";
        if (In(key, "Registry") || In(key, "AssetRegistry")) return "Asset Registry";
        if (In(key, "Import") || In(key, "SoftPackage") || In(key, "SoftObject") || In(key, "ExtraPackage")) return "包级引用";
        if (In(key, "Package") || In(key, "CustomVersion")) return "包信息";
        if (In(key, "Export") || In(key, "Metadata") || In(key, "ImportData") || In(key, "Dependencies")
            || In(key, "Struct.Bytecode")
            || key is "ObjectFlags" or "StaticMeshImportVersion" or "ParameterStateId" or "LightingGuid"
                or "TextureStreamingDataVersion"
            || In(key, "CookedParameterHash") || In(key, "UsageFlags") || In(key, "BasePropertyOverrides.UsageFlags")
            || In(key, "EditorOnlyData") || In(key, "ThumbnailInfo") || In(key, "StructType")
            || key.EndsWith(".StructType", StringComparison.Ordinal)
            || key.EndsWith("DerivedDataKey", StringComparison.Ordinal) || key.EndsWith(".ExpressionGUID", StringComparison.Ordinal)
            || In(key, "ReferencedTextureGuids") || In(key, "TextureStreamingData")
            || In(key, "CachedReferencedTextures") || In(key, "CachedExpressionData")
            || In(key, "CachedQualityLevelsUsed")) return "Export 元数据";
        if (key == "Object.Properties") return "解析覆盖";
        if (In(key, "Actor.Serialized")) return "DataLayer";
        if (In(key, "Attachment.AttachChildren")) return "组件挂接（序列化）";
        return null;
    }

    internal static bool IsDiagnosticField(SnapshotObject item, string key) =>
        DiagnosticFieldGroup(key) != null || DiagnosticObjectGroup(item) != null;

    private static string BusinessFieldGroup(string key, AssetReferenceScope referenceScope)
    {
        if (In(key, "Pins")) return key.EndsWith(".Links", StringComparison.Ordinal) ? "蓝图连线" : "蓝图引脚";
        if (In(key, "World")) return "世界 Transform";
        if (In(key, "Relative")) return "相对 Transform";
        if (key == "Actor.DataLayers") return "DataLayer";
        if (In(key, "Attachment")) return "组件挂接";
        if (In(key, "Actor") || In(key, "Object")) return "对象信息";
        if (In(key, "Mesh.Geometry")) return "网格几何";
        if (In(key, "Mesh.LOD")) return "LOD";
        if (In(key, "Mesh.Nanite")) return "Nanite";
        if (In(key, "Mesh.Materials") || (In(key, "StaticMaterials") && referenceScope != AssetReferenceScope.External)) return "材质槽";
        if (In(key, "Mesh.Collision")) return "碰撞";
        if (In(key, "Mesh.Streaming")) return "流送";
        return referenceScope switch
        {
            AssetReferenceScope.External => "外部资产引用",
            AssetReferenceScope.LocalObject => "对象关系",
            _ => "属性",
        };
    }

    private static bool In(string key, string prefix) => key.Equals(prefix, StringComparison.Ordinal)
        || key.StartsWith(prefix + ".", StringComparison.Ordinal) || key.StartsWith(prefix + "[", StringComparison.Ordinal);

    private static bool IsChange(ComparisonKind kind) => kind is ComparisonKind.Added or ComparisonKind.Removed or ComparisonKind.Modified;

    private static int SummaryOrder(string key) => key switch
    {
        "World.Translation (cm)" => 0,
        "World.Rotation (X, Y, Z, W)" => 1,
        "World.Scale" => 2,
        "Actor.DataLayers" => 3,
        _ => 4,
    };

    private static string? SummaryText(FieldComparison field)
    {
        if (field.Delta != null)
        {
            var name = field.Key switch
            {
                "World.Translation (cm)" => AssetText.Tr("assetcore.location", "位置"),
                "World.Rotation (X, Y, Z, W)" => AssetText.Tr("assetcore.rotation", "旋转"),
                "World.Scale" => AssetText.Tr("assetcore.scale", "缩放"),
                "Relative.Location (cm)" => AssetText.Tr("assetcore.relativeLocation", "相对位置"),
                "Relative.Rotation (Pitch, Yaw, Roll °)" => AssetText.Tr("assetcore.relativeRotation", "相对旋转"),
                "Relative.Scale" => AssetText.Tr("assetcore.relativeScale", "相对缩放"),
                _ => null,
            };
            if (name != null) return $"{name} Δ {field.Delta}";
        }
        if (field.Key == "Actor.DataLayers")
        {
            var left = Layers(field.Left);
            var right = Layers(field.Right);
            var added = right.Except(left, ObjectIdentity).Count();
            var removed = left.Except(right, ObjectIdentity).Count();
            if (added != 0 || removed != 0)
                return "DataLayer" + (added > 0 ? $" +{added}" : "") + (removed > 0 ? $" −{removed}" : "");
        }
        if (field.Group is "外部资产引用" or "组件挂接")
        {
            var key = field.Key.StartsWith("Attachment.", StringComparison.Ordinal) ? field.Key["Attachment.".Length..] : field.Key;
            var change = field.Kind switch
            {
                ComparisonKind.Added => AssetText.Tr("assetcore.added", "新增"),
                ComparisonKind.Removed => AssetText.Tr("assetcore.deleted", "删除"),
                _ => AssetText.Tr("assetcore.changed", "变更"),
            };
            return $"{key} {change}";
        }
        return null;
    }

    private static IEnumerable<string> Layers(string? value) => (value ?? "")
        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(path => path != "∅").Select(AssetInspector.Canonical);
}
