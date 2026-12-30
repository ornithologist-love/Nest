using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.PropertyTypes.Objects;
using UAssetAPI.PropertyTypes.Structs;
using UAssetAPI.UnrealTypes;

namespace HeronUAssetDiff.Core;

internal sealed class AttachmentSnapshotReader(UAsset asset, IReadOnlyDictionary<int, string> ids,
    IReadOnlyList<SnapshotActorContext> actors, string? packagePath)
{
    private static readonly StringComparer Identity = StringComparer.OrdinalIgnoreCase;
    private static readonly AttachmentTarget Unknown = new(AttachmentTargetKind.Unknown);
    private static readonly AttachmentTarget None = new(AttachmentTargetKind.None);
    private static readonly AttachmentTarget NotApplicable = new(AttachmentTargetKind.NotApplicable);
    private readonly Dictionary<int, string> pathCache = [];
    private readonly Dictionary<int, string> classCache = [];

    public AttachmentSnapshot Read()
    {
        var nodes = new List<AttachmentNode>();
        if (actors.Count != 0) AddActors(nodes);
        AddBlueprints(nodes);
        return new(nodes);
    }

    private void AddActors(List<AttachmentNode> nodes)
    {
        var actorById = actors.ToDictionary(actor => actor.Id, Identity);
        var actorsByIndex = ids.Where(item => actorById.ContainsKey(item.Value) && IsActorInstance(item.Key))
            .ToDictionary(item => item.Key, item => actorById[item.Value]);
        if (actorsByIndex.Count == 0) return;
        var roots = actorsByIndex.ToDictionary(item => item.Key, item => ReferenceIndex(Property(item.Key, "RootComponent")));
        var actorParts = ids.Keys.Where(index => !actorsByIndex.ContainsKey(index))
            .Select(index => (Index: index, Actor: ActorOwner(index, actorsByIndex)))
            .Where(item => item.Actor > 0).ToArray();
        var explicitComponents = actorParts.Select(item => ReferenceIndex(Property(item.Index, "AttachParent")))
            .Concat(roots.Values).OfType<int>().Where(index => index > 0).ToHashSet();
        var componentOwners = actorParts.Where(item => explicitComponents.Contains(item.Index) || IsComponent(item.Index))
            .ToDictionary(item => item.Index, item => item.Actor);
        var allTargets = actorsByIndex.Keys.Concat(componentOwners.Keys).ToHashSet();
        var folders = ReadFolders();

        foreach (var (index, actor) in actorsByIndex)
        {
            var root = roots[index];
            var parentIndex = root is > 0 ? ReferenceIndex(Property(root.Value, "AttachParent")) : null;
            var rootParent = parentIndex == index || parentIndex is > 0 && componentOwners.GetValueOrDefault(parentIndex.Value) == index
                ? Unknown : Target(parentIndex, allTargets);
            var folderGuid = GuidValue(Property(index, "FolderGuid"));
            var (folderPath, folderObjectPath) = ActorFolder(index, folderGuid, folders);
            nodes.Add(new(actor.Id, actor.Label, Class(index), AttachmentNodeKind.Actor, PathName(index), null, rootParent,
                root is > 0 ? OptionalName(Property(root.Value, "AttachSocketName")) : null, folderPath)
            {
                FolderRoot = actor.MapPath ?? packagePath,
                FolderObjectPath = folderObjectPath,
                FolderGuid = folderGuid,
                RootComponent = Target(root, allTargets),
            });
        }

        foreach (var (index, owner) in componentOwners)
        {
            var isRoot = roots[owner] == index;
            var parent = isRoot ? new(AttachmentTargetKind.Root, ids[owner], PathName(owner))
                : Target(ReferenceIndex(Property(index, "AttachParent")), allTargets);
            nodes.Add(new(ids[index], Name(index), Class(index), AttachmentNodeKind.Component, PathName(index), ids[owner],
                parent, isRoot ? null : OptionalName(Property(index, "AttachSocketName")), null));
        }
    }

    private void AddBlueprints(List<AttachmentNode> nodes)
    {
        var scripts = ids.Keys.Where(index => ClassLeaf(Class(index)) == "SimpleConstructionScript").ToArray();
        if (scripts.Length == 0) return;
        var blueprintExports = ids.Keys.Where(index => ClassLeaf(Class(index)).EndsWith("Blueprint", StringComparison.Ordinal))
            .ToArray();
        var describedBlueprints = new HashSet<string>(Identity);
        foreach (var script in scripts)
        {
            var generated = Outer(script);
            var blueprint = blueprintExports.FirstOrDefault(index => generated > 0 &&
                    (index == generated || ReferenceIndex(Property(index, "GeneratedClass")) == generated)
                    || ReferenceIndex(Property(index, "SimpleConstructionScript")) == script);
            if (blueprint == 0) blueprint = generated > 0 && ids.ContainsKey(generated) ? generated : script;
            var linkedScript = (generated > 0 ? ReferenceIndex(Property(generated, "SimpleConstructionScript")) : null)
                ?? ReferenceIndex(Property(blueprint, "SimpleConstructionScript"));
            if (linkedScript > 0 && linkedScript != script) continue;
            var roots = References(Property(script, "RootNodes")).Where(ids.ContainsKey).ToHashSet();
            var active = roots.Concat(References(Property(script, "AllNodes"))).Where(ids.ContainsKey).ToHashSet();
            if (active.Count == 0) continue;

            var parents = new Dictionary<int, int>();
            var pending = new Queue<int>(active);
            while (pending.TryDequeue(out var parent))
            {
                foreach (var child in References(Property(parent, "ChildNodes")).Where(ids.ContainsKey))
                {
                    if (!roots.Contains(child)) parents.TryAdd(child, parent);
                    if (active.Add(child)) pending.Enqueue(child);
                }
            }

            var scope = ids[blueprint];
            if (!describedBlueprints.Add(scope)) continue;
            nodes.Add(new(scope, Name(blueprint), Class(blueprint), AttachmentNodeKind.Blueprint, PathName(blueprint),
                null, NotApplicable, null, null));

            var names = active.ToDictionary(index => index, index => OptionalName(Property(index, "InternalVariableName"))
                is { Length: > 0 } variable ? variable : Name(index));
            var duplicateNames = names.Values.GroupBy(name => name, Identity).Where(group => group.Count() > 1)
                .Select(group => group.Key).ToHashSet(Identity);
            var scsIds = names.ToDictionary(item => item.Key, item => $"{scope}/scs:{item.Value}" +
                (duplicateNames.Contains(item.Value) ? "/" + (GuidValue(Property(item.Key, "VariableGuid"))?.ToString("D") ?? ids[item.Key]) : ""));

            foreach (var index in active.Order())
            {
                var template = ReferenceIndex(Property(index, "ComponentTemplate"));
                var type = template is > 0 ? Class(template.Value) : ReferencePath(ReferenceIndex(Property(index, "ComponentClass"))) ?? Class(index);
                var parent = parents.TryGetValue(index, out var parentIndex)
                    ? new(AttachmentTargetKind.Local, scsIds[parentIndex], ScsPath(parentIndex))
                    : ScsRootParent(index, generated, roots.Contains(index), scope, PathName(blueprint));
                nodes.Add(new(scsIds[index], names[index], type, AttachmentNodeKind.Component,
                    ScsPath(index), scope, parent, OptionalName(Property(index, "AttachToName")), null));
            }

            string ScsPath(int index) => ReferencePath(ReferenceIndex(Property(index, "ComponentTemplate"))) ?? PathName(index);
        }
    }

    private AttachmentTarget ScsRootParent(int node, int generated, bool isRoot, string scope, string scopePath)
    {
        var inheritedName = OptionalName(Property(node, "ParentComponentOrVariableName"));
        if (string.IsNullOrEmpty(inheritedName))
            return isRoot ? new(AttachmentTargetKind.Root, scope, scopePath) : Unknown;
        var ownerClass = OptionalName(Property(node, "ParentComponentOwnerClassName"));
        var superClass = generated > 0 ? ReferencePath(asset.Exports[generated - 1].SuperIndex?.Index) : null;
        var ownerPath = !string.IsNullOrEmpty(superClass) && (string.IsNullOrEmpty(ownerClass) || Identity.Equals(ownerClass, ClassLeaf(superClass)))
            ? superClass : ownerClass;
        return new(AttachmentTargetKind.External, ObjectPath: string.IsNullOrEmpty(ownerPath) ? inheritedName : $"{ownerPath}.{inheritedName}");
    }

    private Dictionary<Guid, (string Label, Guid? Parent, string ObjectPath)> ReadFolders()
    {
        var folders = new Dictionary<Guid, (string Label, Guid? Parent, string ObjectPath)>();
        foreach (var index in ids.Keys.Where(index => ClassLeaf(Class(index)) == "ActorFolder"))
        {
            if (GuidValue(Property(index, "FolderGuid")) is not { } guid || guid == Guid.Empty) continue;
            var label = OptionalName(Property(index, "FolderLabel"));
            if (string.IsNullOrEmpty(label)) continue;
            folders.TryAdd(guid, (label, GuidValue(Property(index, "ParentFolderGuid")), PathName(index)));
        }
        return folders;
    }

    private (string? Path, string? ObjectPath) ActorFolder(int index, Guid? folderGuid,
        IReadOnlyDictionary<Guid, (string Label, Guid? Parent, string ObjectPath)> folders)
    {
        var folder = Property(index, "FolderPath");
        var path = OptionalName(folder)?.Trim('/');
        if (folderGuid is not { } guid || guid == Guid.Empty) return (path, null);
        if (!folders.TryGetValue(guid, out var initial))
            return (!string.IsNullOrEmpty(path) ? path : AssetText.Tr("assetcore.folderGuid", "文件夹 {0:D}", guid), $"FolderGuid:{guid:D}");

        var labels = new Stack<string>();
        var seen = new HashSet<Guid>();
        var entry = initial;
        while (seen.Add(guid))
        {
            labels.Push(entry.Label);
            if (entry.Parent is not { } parent || parent == Guid.Empty) break;
            guid = parent;
            if (folders.TryGetValue(parent, out entry)) continue;
            labels.Push(AssetText.Tr("assetcore.folderGuid", "文件夹 {0:D}", parent));
            break;
        }
        return (string.Join('/', labels), initial.ObjectPath);
    }

    private AttachmentTarget Target(int? index, IReadOnlySet<int> local)
    {
        if (index is null) return Unknown;
        if (index == 0) return None;
        var path = ReferencePath(index);
        if (index > 0 && local.Contains(index.Value)) return new(AttachmentTargetKind.Local, ids[index.Value], path);
        return path != null ? new(index < 0 ? AttachmentTargetKind.External : AttachmentTargetKind.Unresolved, ObjectPath: path) : Unknown;
    }

    private int ActorOwner(int index, IReadOnlyDictionary<int, SnapshotActorContext> actorIndices)
    {
        for (var outer = Outer(index); outer > 0; outer = Outer(outer))
            if (actorIndices.ContainsKey(outer)) return outer;
        return 0;
    }

    private bool IsComponent(int index) => ClassLeaf(Class(index)).EndsWith("Component", StringComparison.OrdinalIgnoreCase)
        || Property(index, "AttachParent") != null || Property(index, "CreationMethod") != null
        || Property(index, "RelativeLocation") != null || Property(index, "RelativeRotation") != null;

    private bool IsActorInstance(int index)
    {
        var type = ClassLeaf(Class(index));
        return !type.EndsWith("Blueprint", StringComparison.Ordinal) &&
            !type.EndsWith("GeneratedClass", StringComparison.Ordinal) &&
            !Name(index).StartsWith("Default__", StringComparison.Ordinal);
    }

    private static string ClassLeaf(string path) => path[(path.LastIndexOf('.') + 1)..];

    private PropertyData? Property(int index, string name) => (asset.Exports[index - 1] as NormalExport)?.Data?
        .FirstOrDefault(property => property.Name.ToString() == name);

    private int Outer(int index) => asset.Exports[index - 1].OuterIndex?.Index ?? 0;

    private string Name(int index) => asset.Exports[index - 1].ObjectName.ToString();

    private string Class(int index)
    {
        if (!classCache.TryGetValue(index, out var value))
            classCache[index] = value = AssetInspector.ObjectPath(asset, asset.Exports[index - 1].ClassIndex?.Index ?? 0);
        return value;
    }

    private string PathName(int index)
    {
        if (pathCache.TryGetValue(index, out var value)) return value;
        value = AssetInspector.ObjectPath(asset, index);
        if (index > 0 && packagePath != null && !value.StartsWith('/')) value = $"{packagePath}.{value}";
        return pathCache[index] = value;
    }

    private string? ReferencePath(int? index) => index is { } value && value != 0 &&
        value <= asset.Exports.Count && value >= -asset.Imports.Count ? PathName(value) : null;

    private static int? ReferenceIndex(PropertyData? property) => property?.RawValue is FPackageIndex reference ? reference.Index : null;

    private static IEnumerable<int> References(PropertyData? property) => property?.RawValue is IEnumerable<PropertyData> items
        ? items.Select(ReferenceIndex).OfType<int>().Where(index => index > 0)
        : [];

    private static string? OptionalName(PropertyData? property)
    {
        if (property == null) return null;
        var value = property.RawValue switch
        {
            FSoftObjectPath path => AssetInspector.SoftObjectPath(path),
            FTopLevelAssetPath path => AssetInspector.SoftObjectPath(new() { AssetPath = path }),
            FName or FString or string => property.RawValue.ToString(),
            _ => null,
        };
        return value is "None" or "∅" ? "" : value;
    }

    private static Guid? GuidValue(PropertyData? property) => property?.RawValue switch
    {
        Guid guid => guid,
        IEnumerable<PropertyData> members => members.OfType<GuidPropertyData>().FirstOrDefault()?.Value,
        _ => null,
    };
}
