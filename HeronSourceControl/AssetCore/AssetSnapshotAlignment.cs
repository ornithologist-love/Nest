namespace HeronUAssetDiff.Core;

internal static class AssetSnapshotAlignment
{
    private static readonly StringComparer Identity = StringComparer.OrdinalIgnoreCase;
    private static readonly string[] PrimaryDataFields = ["EditorOnlyData", "SourceData", "AssetImportData"];

    internal static AssetSnapshot AlignLeft(AssetSnapshot left, AssetSnapshot right,
        out IReadOnlyDictionary<string, string> originalLeftIds, CancellationToken token = default)
    {
        var aliases = left.IsReadable && right.IsReadable
            ? MatchObjects(left, right, token) : new Dictionary<string, string>(Identity);
        token.ThrowIfCancellationRequested();
        originalLeftIds = aliases.ToDictionary(pair => pair.Value, pair => pair.Key, Identity);
        if (aliases.Count == 0) return left;

        // Comparison IDs follow the right side. Serialized values and source names still describe the left file.
        return left with
        {
            Objects = left.Objects.Select(item => item with
            {
                Id = AlignedId(item.Id),
                ParentId = AlignedOptionalId(item.ParentId),
            }).ToArray(),
            Actors = left.Actors.Select(actor => actor with { Id = AlignedId(actor.Id) }).ToArray(),
            Attachments = left.Attachments is { } attachments
                ? new(attachments.Nodes.Select(node => node with
                {
                    Id = AlignedId(node.Id),
                    OwnerId = AlignedOptionalId(node.OwnerId),
                    Parent = AlignedTarget(node.Parent),
                    RootComponent = node.RootComponent is { } root ? AlignedTarget(root) : null,
                }).ToArray()) : null,
            ExternalReferences = left.ExternalReferences.Select(edge => edge with
            {
                SourceObjectId = AlignedOptionalId(edge.SourceObjectId),
            }).ToArray(),
        };

        string AlignedId(string id) => aliases.GetValueOrDefault(id, id);
        string? AlignedOptionalId(string? id) => id == null ? null : AlignedId(id);
        AttachmentTarget AlignedTarget(AttachmentTarget target) =>
            target with { NodeId = AlignedOptionalId(target.NodeId) };
    }

    internal static IReadOnlyDictionary<string, string> PrimaryRoleOwners(AssetSnapshot snapshot)
    {
        var owners = new Dictionary<string, string>(Identity);
        var objects = snapshot.Objects.ToDictionary(item => item.Id, Identity);
        if (Primary(snapshot, objects) is not { } primary) return owners;

        foreach (var key in PrimaryDataFields)
            AddOwner(LocalRoleTarget(snapshot, primary, key));

        var roles = snapshot.Objects.Where(item => item.ParentId == null || Identity.Equals(item.ParentId, primary.Id))
            .ToLookup(item => DataRole(primary, item), Identity);
        foreach (var role in roles)
            if (role.Key != null) AddOwner(Only(role));

        return owners;

        void AddOwner(SnapshotObject? item)
        {
            if (item is { ParentId: null } && !Identity.Equals(item.Id, primary.Id))
                owners.TryAdd(item.Id, primary.Id);
        }
    }

    private static Dictionary<string, string> MatchObjects(AssetSnapshot left, AssetSnapshot right, CancellationToken token)
    {
        var before = left.Objects.ToDictionary(item => item.Id, Identity);
        var after = right.Objects.ToDictionary(item => item.Id, Identity);
        var oldTree = new ObjectTree(left, before);
        var newTree = new ObjectTree(right, after);
        var pairs = new Dictionary<string, string>(Identity);
        var usedRight = new HashSet<string>(Identity);
        var pending = new Queue<(SnapshotObject Before, SnapshotObject After)>();

        foreach (var item in left.Objects)
        {
            token.ThrowIfCancellationRequested();
            if (after.TryGetValue(item.Id, out var stable)) Pair(item, stable);
        }

        var oldPrimary = Primary(left, before);
        var newPrimary = Primary(right, after);
        if (oldPrimary != null && newPrimary != null && SameClass(oldPrimary, newPrimary))
        {
            Pair(oldPrimary, newPrimary);
            if (pairs.TryGetValue(oldPrimary.Id, out var id) && Identity.Equals(id, newPrimary.Id))
                PairPrimaryData(oldPrimary, newPrimary);
        }

        MatchChildren();

        var rightActors = right.Actors.Select(actor => actor.Id).ToHashSet(Identity);
        foreach (var actor in left.Actors)
        {
            token.ThrowIfCancellationRequested();
            if (!pairs.TryGetValue(actor.Id, out var target) || !rightActors.Contains(target) ||
                !SameClass(before[actor.Id], after[target])) continue;
            // A component name can survive reparenting. Match only roles unique inside both paired Actors.
            PairByRole(oldTree.ActorComponents[actor.Id], newTree.ActorComponents[target], NameRole, NameRole);
            if (!Identity.Equals(actor.Id, target) && oldTree.Roots.TryGetValue(actor.Id, out var oldRoot)
                && newTree.Roots.TryGetValue(target, out var newRoot))
                PairIfSameClass(oldRoot, newRoot);
        }
        MatchChildren();

        return pairs.Where(pair => !Identity.Equals(pair.Key, pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value, Identity);

        void Pair(SnapshotObject previous, SnapshotObject current)
        {
            if (pairs.ContainsKey(previous.Id) || !usedRight.Add(current.Id)) return;
            pairs.Add(previous.Id, current.Id);
            pending.Enqueue((previous, current));
        }

        void PairIfSameClass(SnapshotObject? previous, SnapshotObject? current)
        {
            if (previous != null && current != null && SameClass(previous, current)) Pair(previous, current);
        }

        void MatchChildren()
        {
            while (pending.TryDequeue(out var pair))
            {
                token.ThrowIfCancellationRequested();
                if (!SameClass(pair.Before, pair.After)) continue;
                PairByRole(oldTree.Owned[pair.Before.Id], newTree.Owned[pair.After.Id], NameRole, NameRole);
                PairByRole(oldTree.Attached[pair.Before.Id], newTree.Attached[pair.After.Id], NameRole, NameRole);
            }
        }

        void PairByRole(IEnumerable<SnapshotObject> oldItems, IEnumerable<SnapshotObject> newItems,
            Func<SnapshotObject, string?> oldRole, Func<SnapshotObject, string?> newRole)
        {
            var oldRoles = oldItems.ToLookup(oldRole, Identity);
            var newRoles = newItems.ToLookup(newRole, Identity);
            foreach (var role in oldRoles)
                if (role.Key != null) PairIfSameClass(Only(role), Only(newRoles[role.Key]));
        }

        void PairPrimaryData(SnapshotObject previous, SnapshotObject current)
        {
            foreach (var key in PrimaryDataFields)
            {
                var oldData = LocalRoleTarget(left, previous, key);
                var newData = LocalRoleTarget(right, current, key);
                PairIfSameClass(oldData, newData);
            }
            PairByRole(oldTree.Owned[previous.Id].Concat(oldTree.Owned[null]),
                newTree.Owned[current.Id].Concat(newTree.Owned[null]),
                item => DataRole(previous, item), item => DataRole(current, item));
        }
    }

    private static SnapshotObject? Primary(AssetSnapshot snapshot, IReadOnlyDictionary<string, SnapshotObject> objects)
    {
        if (snapshot.MainClassPath is { Length: > 0 } mainClass && objects.TryGetValue($"asset:{mainClass}", out var declared))
            return declared;
        var actor = snapshot.IsExternalActor ? snapshot.Actors.FirstOrDefault() :
            snapshot.Actors is [var soleActor] ? soleActor : null;
        if (actor != null && objects.TryGetValue(actor.Id, out var actorObject) &&
            (string.IsNullOrEmpty(snapshot.MainClassPath) || Identity.Equals(actorObject.ClassPath, snapshot.MainClassPath)))
            return actorObject;
        return Only(snapshot.Objects.Where(item => item.ParentId == null &&
            !item.Id.StartsWith("package", StringComparison.OrdinalIgnoreCase) &&
            item.ClassPath is not ("Package" or "/Script/CoreUObject.MetaData") &&
            (string.IsNullOrEmpty(snapshot.MainClassPath) || Identity.Equals(item.ClassPath, snapshot.MainClassPath))));
    }

    private static SnapshotObject? LocalRoleTarget(AssetSnapshot snapshot, SnapshotObject primary, string key)
    {
        var target = primary.Fields.FirstOrDefault(field => field.Key == key)?.ReferenceTarget;
        if (target == null || (target.PackagePath.Length != 0 && !Identity.Equals(target.PackagePath, snapshot.PackagePath)))
            return null;
        return Only(snapshot.Objects.Where(item =>
        {
            var path = item.Fields.FirstOrDefault(field => field.Key == "Object.Path")?.Value;
            return path != null && (Identity.Equals(path, target.ObjectPath) ||
                (!path.StartsWith('/') && snapshot.PackagePath != null && Identity.Equals($"{snapshot.PackagePath}.{path}", target.ObjectPath)));
        }));
    }

    private static string? DataRole(SnapshotObject primary, SnapshotObject item)
    {
        var type = item.ClassPath[(item.ClassPath.LastIndexOf('.') + 1)..];
        if (!(type.EndsWith("EditorOnlyData", StringComparison.OrdinalIgnoreCase) ||
              type.EndsWith("SourceData", StringComparison.OrdinalIgnoreCase) ||
              type.EndsWith("ImportData", StringComparison.OrdinalIgnoreCase))) return null;
        var suffix = item.Name;
        if (primary.Name.Length != 0 && item.Name.StartsWith(primary.Name, StringComparison.OrdinalIgnoreCase))
            suffix = item.Name[primary.Name.Length..].TrimStart('_');
        if (!Identity.Equals(suffix, type) && !Identity.Equals(suffix, "EditorOnlyData") &&
            !Identity.Equals(suffix, "SourceData") && !Identity.Equals(suffix, "AssetImportData")) return null;
        return item.ClassPath;
    }

    private static bool SameClass(SnapshotObject left, SnapshotObject right) =>
        left.ClassPath.Length != 0 && Identity.Equals(left.ClassPath, right.ClassPath);

    private static string NameRole(SnapshotObject item) =>
        item.Id.StartsWith("node:", StringComparison.Ordinal) || item.Id.StartsWith("graph:", StringComparison.Ordinal)
            ? item.Id : item.ClassPath + "\0" + item.Name;

    private static SnapshotObject? Only(IEnumerable<SnapshotObject> candidates)
    {
        using var items = candidates.GetEnumerator();
        if (!items.MoveNext()) return null;
        var match = items.Current;
        return items.MoveNext() ? null : match;
    }

    private sealed class ObjectTree
    {
        public ObjectTree(AssetSnapshot snapshot, IReadOnlyDictionary<string, SnapshotObject> objects)
        {
            Owned = snapshot.Objects.ToLookup(item => item.ParentId, Identity);
            var nodes = snapshot.Attachments?.Nodes ?? [];
            var components = nodes.Where(node => node.Kind == AttachmentNodeKind.Component && objects.ContainsKey(node.Id)).ToArray();
            Attached = components.ToLookup(node => node.Parent.NodeId, node => objects[node.Id], Identity);
            ActorComponents = components.ToLookup(node => node.OwnerId, node => objects[node.Id], Identity);
            Roots = nodes.Where(node => node.Kind == AttachmentNodeKind.Actor && node.RootComponentId is { } id && objects.ContainsKey(id))
                .ToDictionary(node => node.Id, node => objects[node.RootComponentId!], Identity);
        }

        public ILookup<string?, SnapshotObject> Owned { get; }
        public ILookup<string?, SnapshotObject> Attached { get; }
        public ILookup<string?, SnapshotObject> ActorComponents { get; }
        public IReadOnlyDictionary<string, SnapshotObject> Roots { get; }
    }
}
