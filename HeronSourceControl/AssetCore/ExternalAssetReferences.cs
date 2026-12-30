using UAssetAPI;

namespace HeronUAssetDiff.Core;

public enum AssetReferenceKind { Hard, Soft }
public enum AssetReferenceEvidence { Property, Import, SoftObject, SoftPackage }
public enum AssetReferenceScope { Unknown, LocalObject, Script, External, WorldObject }
public enum AssetReferenceRisk { None, HardAdded, SoftToHard }

public sealed record AssetReferenceTarget(string ObjectPath, string PackagePath)
{
    public string ShortName => IsPackageOnly ? AssetInspector.AssetName(PackagePath) : TopLevelObjectPath.Split('.')[^1];

    internal bool IsPackageOnly => string.Equals(ObjectPath, PackagePath, StringComparison.OrdinalIgnoreCase);

    internal string TopLevelObjectPath
    {
        get
        {
            if (PackagePath.Length == 0 || ObjectPath.Length <= PackagePath.Length) return ObjectPath;
            var subobjectSeparator = ObjectPath.IndexOf('.', PackagePath.Length + 1);
            return subobjectSeparator < 0 ? ObjectPath : ObjectPath[..subobjectSeparator];
        }
    }
}

public sealed record AssetReferenceEdge(string? SourceObjectId, string? PropertyPath, AssetReferenceKind Kind,
    AssetReferenceTarget Target, AssetReferenceEvidence Evidence = AssetReferenceEvidence.Property)
{
    public string? SourceName { get; init; }

    public string SourceLabel => Evidence switch
    {
        AssetReferenceEvidence.Import => AssetText.Tr("assetcore.importTable", "包级 Import 表"),
        AssetReferenceEvidence.SoftObject => AssetText.Tr("assetcore.softObjectTable", "包级软对象表"),
        AssetReferenceEvidence.SoftPackage => AssetText.Tr("assetcore.softPackageTable", "包级软包表"),
        _ => $"{SourceName ?? SourceObjectId}.{PropertyPath}",
    };

    public string KindLabel => Kind == AssetReferenceKind.Hard ? AssetText.Tr("assetcore.hardReference", "硬引用") : AssetText.Tr("assetcore.softReference", "软引用");
}

public sealed record AssetReferenceChange(string Id, ComparisonKind Kind, AssetReferenceEdge? Left, AssetReferenceEdge? Right)
{
    public AssetReferenceRisk Risk { get; init; }
    public string SourceLabel => (Right ?? Left)?.SourceLabel ?? "";
    public string? RiskLabel => Risk switch
    {
        AssetReferenceRisk.HardAdded => AssetText.Tr("assetcore.hardAdded", "新增硬引用"),
        AssetReferenceRisk.SoftToHard => AssetText.Tr("assetcore.softToHard", "软引用 → 硬引用"),
        _ => null,
    };

    public string SummaryText
    {
        get
        {
            var edge = (Right ?? Left)!;
            var source = edge.PropertyPath ?? edge.SourceLabel;
            var text = Kind switch
            {
                ComparisonKind.Added => AssetText.Tr("assetcore.refAdded", "新增 · {0} [{1}]", edge.Target.ShortName, edge.KindLabel),
                ComparisonKind.Removed => AssetText.Tr("assetcore.refRemoved", "移除 · {0} [{1}]", edge.Target.ShortName, edge.KindLabel),
                ComparisonKind.Modified => $"{Left!.Target.ShortName} [{Left!.KindLabel}] → {Right!.Target.ShortName} [{Right!.KindLabel}]",
                _ => $"{edge.Target.ShortName} [{edge.KindLabel}]",
            };
            return $"{source} · {text}";
        }
    }
}

public static class ExternalAssetReferences
{
    private static readonly StringComparer PathIdentity = StringComparer.OrdinalIgnoreCase;

    public static AssetReferenceScope Classify(AssetReferenceTarget? target, string? packagePath)
    {
        if (target == null) return AssetReferenceScope.Unknown;
        if (target.PackagePath.Length == 0 || PathIdentity.Equals(target.PackagePath, packagePath))
            return AssetReferenceScope.LocalObject;
        if (target.PackagePath.StartsWith("/Script/", StringComparison.OrdinalIgnoreCase))
            return AssetReferenceScope.Script;
        return IsWorldObject(target) ? AssetReferenceScope.WorldObject : AssetReferenceScope.External;
    }

    private static bool IsWorldObject(AssetReferenceTarget target)
    {
        if (target.PackagePath.Contains("/__ExternalActors__/", StringComparison.OrdinalIgnoreCase)) return true;
        var topLevelLength = target.TopLevelObjectPath.Length;
        if (topLevelLength >= target.ObjectPath.Length) return false;
        var subobject = target.ObjectPath.AsSpan(topLevelLength + 1);
        return subobject.Equals("PersistentLevel", StringComparison.OrdinalIgnoreCase) ||
            subobject.StartsWith("PersistentLevel.", StringComparison.OrdinalIgnoreCase);
    }

    internal static AssetReferenceTarget? HardTarget(UAsset asset, int index, string path)
    {
        if (index == 0 || path.Length == 0) return null;
        if (index > 0) return new(path, "");
        if (PathTarget(path) is { } target) return target;
        var package = PathTarget(asset.Imports[-index - 1].PackageName?.ToString() ?? "");
        return package == null ? null : new(package.PackagePath + "." + path, package.PackagePath);
    }

    internal static AssetReferenceTarget? PathTarget(string path)
    {
        var quote = path.IndexOf('\'');
        if (quote >= 0 && path.EndsWith('\'')) path = path[(quote + 1)..^1];
        path = AssetInspector.Canonical(path);
        if (!path.StartsWith('/') || path.IndexOf('/', 1) <= 1 || path.EndsWith('/')) return null;
        var objectSeparator = path.IndexOf('.');
        return new(path, objectSeparator < 0 ? path : path[..objectSeparator]);
    }

    internal static AssetReferenceEdge[] Collect(UAsset asset, string? packagePath, IEnumerable<SnapshotObject> objects,
        CancellationToken token)
    {
        var references = new List<AssetReferenceEdge>();
        var maps = new HashSet<string>(PathIdentity);
        foreach (var source in objects)
        {
            var label = source.Fields.FirstOrDefault(field => field.Key == "Actor.Label")?.Value;
            foreach (var field in source.Fields)
            {
                token.ThrowIfCancellationRequested();
                if (field.Key == "Actor.Map") maps.Add(field.Value);
                if (field.ReferenceKind is not { } kind || field.ReferenceTarget is not { } target ||
                    Classify(target, packagePath) != AssetReferenceScope.External ||
                    field.Key.StartsWith("Attachment.", StringComparison.Ordinal) ||
                    AssetSnapshotComparer.IsDiagnosticField(source, field.Key)) continue;
                references.Add(new(source.Id, field.Key, kind, target)
                {
                    SourceName = string.IsNullOrWhiteSpace(label) ? source.Name : label,
                });
            }
        }

        var known = references.Select(edge => ReferenceKey(edge.Target.TopLevelObjectPath, edge.Kind)).ToHashSet();
        var fallbacks = new Dictionary<(string, AssetReferenceKind), AssetReferenceEdge>();
        for (var index = 0; index < asset.Imports.Count; index++)
        {
            var packageIndex = -index - 1;
            AddFallback(HardTarget(asset, packageIndex, AssetInspector.ObjectPath(asset, packageIndex)),
                AssetReferenceKind.Hard, AssetReferenceEvidence.Import);
        }
        foreach (var path in asset.SoftObjectPathList ?? [])
            AddFallback(PathTarget(AssetInspector.SoftObjectPath(path)), AssetReferenceKind.Soft, AssetReferenceEvidence.SoftObject);
        foreach (var package in asset.SoftPackageReferenceList ?? [])
            AddFallback(PathTarget(package.ToString()), AssetReferenceKind.Soft, AssetReferenceEvidence.SoftPackage);
        var coveredPackages = references.Concat(fallbacks.Values.Where(edge => !edge.Target.IsPackageOnly))
            .Select(edge => ReferenceKey(edge.Target.PackagePath, edge.Kind)).ToHashSet();
        references.AddRange(fallbacks.Values.Where(edge => !edge.Target.IsPackageOnly ||
            !coveredPackages.Contains(ReferenceKey(edge.Target.PackagePath, edge.Kind))));
        return references.OrderBy(edge => edge.Target.PackagePath, PathIdentity).ThenBy(edge => edge.SourceObjectId, PathIdentity)
            .ThenBy(edge => edge.PropertyPath, StringComparer.Ordinal).ThenBy(edge => edge.Kind).ToArray();

        void AddFallback(AssetReferenceTarget? target, AssetReferenceKind kind, AssetReferenceEvidence evidence)
        {
            token.ThrowIfCancellationRequested();
            if (target == null || Classify(target, packagePath) != AssetReferenceScope.External || maps.Contains(target.PackagePath)) return;
            var key = ReferenceKey(target.TopLevelObjectPath, kind);
            if (known.Contains(key)) return;
            if (!fallbacks.TryGetValue(key, out var prior) || Prefer(target, prior.Target))
                fallbacks[key] = new(null, null, kind, target, evidence);
        }
    }

    public static IReadOnlyList<AssetReferenceChange> Compare(AssetSnapshot left, AssetSnapshot right,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var changes = new List<AssetReferenceChange>();
        var leftProperties = left.ExternalReferences.Where(edge => edge.SourceObjectId != null).ToDictionary(PropertyKey);
        var rightProperties = right.ExternalReferences.Where(edge => edge.SourceObjectId != null).ToDictionary(PropertyKey);
        var leftObjects = left.Objects.ToDictionary(item => item.Id, PathIdentity);
        var rightObjects = right.Objects.ToDictionary(item => item.Id, PathIdentity);
        foreach (var id in leftProperties.Keys.Union(rightProperties.Keys))
        {
            token.ThrowIfCancellationRequested();
            leftProperties.TryGetValue(id, out var before);
            rightProperties.TryGetValue(id, out var after);
            var canReadLeft = left.IsReadable && (before != null || CanReadProperty(leftObjects, after!));
            var canReadRight = right.IsReadable && (after != null || CanReadProperty(rightObjects, before!));
            changes.Add(CompareEdge(id, before, after, canReadLeft, canReadRight));
        }

        var leftCoverage = leftProperties.Values.ToLookup(edge => ReferenceKey(edge.Target.PackagePath, edge.Kind));
        var rightCoverage = rightProperties.Values.ToLookup(edge => ReferenceKey(edge.Target.PackagePath, edge.Kind));
        var leftPackages = left.ExternalReferences.Where(edge => edge.SourceObjectId == null && !CoveredBy(edge, rightCoverage))
            .ToLookup(edge => edge.Target.PackagePath, PathIdentity);
        var rightPackages = right.ExternalReferences.Where(edge => edge.SourceObjectId == null && !CoveredBy(edge, leftCoverage))
            .ToLookup(edge => edge.Target.PackagePath, PathIdentity);
        foreach (var package in leftPackages.Select(group => group.Key).Union(rightPackages.Select(group => group.Key), PathIdentity))
        {
            token.ThrowIfCancellationRequested();
            var knownObjects = leftPackages[package].Concat(rightPackages[package]).Where(edge => !edge.Target.IsPackageOnly)
                .Select(edge => edge.Target.TopLevelObjectPath).Distinct(PathIdentity).Take(2).ToArray();
            string Slot(AssetReferenceEdge edge) => edge.Target.IsPackageOnly && knownObjects.Length == 1
                ? knownObjects[0] : edge.Target.TopLevelObjectPath;
            var oldTargets = leftPackages[package].ToLookup(Slot, PathIdentity);
            var currentTargets = rightPackages[package].ToLookup(Slot, PathIdentity);
            foreach (var target in oldTargets.Select(group => group.Key).Union(currentTargets.Select(group => group.Key), PathIdentity))
                ComparePackageTarget(target, oldTargets[target], currentTargets[target]);
        }

        RemoveRepeatedSoftObjectChanges(changes, left, right);

        var oldHard = Packages(left.ExternalReferences, AssetReferenceKind.Hard);
        var oldSoft = SoftTargets(left.ExternalReferences);
        var newSoft = SoftTargets(right.ExternalReferences);
        var risks = changes.Select(change => (Change: change, Risk: GetRisk(change)))
            .Where(item => item.Risk != AssetReferenceRisk.None)
            .GroupBy(item => item.Change.Right!.Target.PackagePath, PathIdentity)
            .Select(group => group.OrderByDescending(item => item.Risk)
                .ThenBy(item => item.Change.Right!.SourceObjectId == null).ThenBy(item => item.Change.Id, StringComparer.Ordinal).First())
            .ToDictionary(item => item.Change.Id, item => item.Risk, StringComparer.Ordinal);
        return changes.Select(change => change with { Risk = risks.GetValueOrDefault(change.Id) })
            .OrderBy(change => change.SourceLabel, PathIdentity).ThenBy(change => change.Id, StringComparer.Ordinal).ToArray();

        void ComparePackageTarget(string target, IEnumerable<AssetReferenceEdge> old, IEnumerable<AssetReferenceEdge> current)
        {
            var oldKinds = old.ToDictionary(edge => edge.Kind);
            var currentKinds = current.ToDictionary(edge => edge.Kind);
            var id = "package:" + target.ToUpperInvariant();
            foreach (var kind in oldKinds.Keys.Intersect(currentKinds.Keys).ToArray())
            {
                Add(id + ":" + kind, oldKinds[kind], currentKinds[kind]);
                oldKinds.Remove(kind);
                currentKinds.Remove(kind);
            }
            if (oldKinds.Count == 1 && currentKinds.Count == 1)
                Add(id + ":transition", oldKinds.Values.Single(), currentKinds.Values.Single());
            else
            {
                foreach (var edge in oldKinds.Values) Add(id + ":" + edge.Kind, edge, null);
                foreach (var edge in currentKinds.Values) Add(id + ":" + edge.Kind, null, edge);
            }

            void Add(string key, AssetReferenceEdge? before, AssetReferenceEdge? after) =>
                changes.Add(CompareEdge(key, before, after, left.IsReadable, right.IsReadable));
        }

        AssetReferenceRisk GetRisk(AssetReferenceChange change)
        {
            token.ThrowIfCancellationRequested();
            if (change.Kind is not (ComparisonKind.Added or ComparisonKind.Modified) ||
                change.Right is not { Kind: AssetReferenceKind.Hard } after) return AssetReferenceRisk.None;
            if (change.Left is { Kind: AssetReferenceKind.Soft }) return AssetReferenceRisk.SoftToHard;
            var package = after.Target.PackagePath;
            if (oldHard.Contains(package)) return AssetReferenceRisk.None;
            return oldSoft[package].Any(target => MatchesExternalAsset(target, after.Target)) &&
                !newSoft[package].Any(target => MatchesExternalAsset(target, after.Target))
                ? AssetReferenceRisk.SoftToHard : AssetReferenceRisk.HardAdded;
        }
    }

    private static void RemoveRepeatedSoftObjectChanges(List<AssetReferenceChange> changes, AssetSnapshot left, AssetSnapshot right)
    {
        var removed = changes.Where(change => change.Kind == ComparisonKind.Removed && IsSoftObjectFallback(change.Left))
            .ToLookup(change => change.Left!.Target.ObjectPath, PathIdentity);
        var added = changes.Where(change => change.Kind == ComparisonKind.Added && IsSoftObjectFallback(change.Right))
            .ToLookup(change => change.Right!.Target.ObjectPath, PathIdentity);
        if (removed.Count == 0 || added.Count == 0) return;

        var leftEvidence = left.ExternalReferences.ToLookup(edge => edge.Target.PackagePath, PathIdentity);
        var rightEvidence = right.ExternalReferences.ToLookup(edge => edge.Target.PackagePath, PathIdentity);
        var redundant = new HashSet<string>(StringComparer.Ordinal);
        foreach (var change in changes)
        {
            if (change.Kind != ComparisonKind.Modified ||
                change.Left is not { SourceObjectId: not null, Evidence: AssetReferenceEvidence.Property, Kind: AssetReferenceKind.Hard } before ||
                change.Right is not { SourceObjectId: not null, Evidence: AssetReferenceEvidence.Property, Kind: AssetReferenceKind.Hard } after) continue;

            // A reflected hard-property swap can be echoed in the package's soft object table.
            // Remove only an exact pair with no other reference evidence for either asset.
            var oldRows = removed[before.Target.ObjectPath];
            var newRows = added[after.Target.ObjectPath];
            if (oldRows.Count() != 1 || newRows.Count() != 1 ||
                CountEvidence(leftEvidence, before.Target) != 2 || CountEvidence(rightEvidence, after.Target) != 2 ||
                CountEvidence(rightEvidence, before.Target) != 0 || CountEvidence(leftEvidence, after.Target) != 0) continue;

            redundant.Add(oldRows.Single().Id);
            redundant.Add(newRows.Single().Id);
        }
        changes.RemoveAll(change => redundant.Contains(change.Id));

        static bool IsSoftObjectFallback(AssetReferenceEdge? edge) => edge is
            { SourceObjectId: null, Kind: AssetReferenceKind.Soft, Evidence: AssetReferenceEvidence.SoftObject, Target.IsPackageOnly: false };

        static int CountEvidence(ILookup<string, AssetReferenceEdge> evidence, AssetReferenceTarget target) =>
            evidence[target.PackagePath].Count(edge => MatchesExternalAsset(edge.Target, target));
    }

    private static AssetReferenceChange CompareEdge(string id, AssetReferenceEdge? before, AssetReferenceEdge? after,
        bool canReadLeft, bool canReadRight)
    {
        if (!canReadLeft || !canReadRight) return new(id, ComparisonKind.Unavailable, before, after);
        if (before == null) return new(id, ComparisonKind.Added, null, after);
        if (after == null) return new(id, ComparisonKind.Removed, before, null);
        var equal = before.Kind == after.Kind && (PathIdentity.Equals(before.Target.ObjectPath, after.Target.ObjectPath) ||
            before.SourceObjectId == null && after.SourceObjectId == null &&
            (before.Target.IsPackageOnly || after.Target.IsPackageOnly ||
             PathIdentity.Equals(before.Target.TopLevelObjectPath, after.Target.TopLevelObjectPath)));
        return new(id, equal ? ComparisonKind.Unchanged : ComparisonKind.Modified, before, after);
    }

    private static bool CanReadProperty(Dictionary<string, SnapshotObject> objects, AssetReferenceEdge edge)
    {
        if (!objects.TryGetValue(edge.SourceObjectId!, out var source)) return true;
        var path = edge.PropertyPath!;
        return source.PropertiesReadable && !source.Fields.Any(field => field.Kind == SnapshotValueKind.Unavailable &&
            (field.Key == path || path.StartsWith(field.Key + ".", StringComparison.Ordinal) ||
             path.StartsWith(field.Key + "[", StringComparison.Ordinal)));
    }

    private static bool CoveredBy(AssetReferenceEdge edge, ILookup<(string, AssetReferenceKind), AssetReferenceEdge> properties) =>
        properties[ReferenceKey(edge.Target.PackagePath, edge.Kind)].Any(property =>
            MatchesExternalAsset(edge.Target, property.Target));

    private static bool MatchesExternalAsset(AssetReferenceTarget first, AssetReferenceTarget second) =>
        first.IsPackageOnly || second.IsPackageOnly || PathIdentity.Equals(first.TopLevelObjectPath, second.TopLevelObjectPath);

    private static (string, AssetReferenceKind) ReferenceKey(string path, AssetReferenceKind kind) =>
        (path.ToUpperInvariant(), kind);

    private static string PropertyKey(AssetReferenceEdge edge)
    {
        var source = edge.SourceObjectId!;
        return $"property:{source.Length}:{source.ToUpperInvariant()}:{edge.PropertyPath}";
    }

    private static HashSet<string> Packages(IEnumerable<AssetReferenceEdge> edges, AssetReferenceKind kind) =>
        edges.Where(edge => edge.Kind == kind).Select(edge => edge.Target.PackagePath).ToHashSet(PathIdentity);

    private static ILookup<string, AssetReferenceTarget> SoftTargets(IEnumerable<AssetReferenceEdge> edges) =>
        edges.Where(edge => edge.Kind == AssetReferenceKind.Soft)
            .ToLookup(edge => edge.Target.PackagePath, edge => edge.Target, PathIdentity);

    private static bool Prefer(AssetReferenceTarget next, AssetReferenceTarget prior)
    {
        var nextIsPackage = PathIdentity.Equals(next.ObjectPath, next.PackagePath);
        var priorIsPackage = PathIdentity.Equals(prior.ObjectPath, prior.PackagePath);
        if (nextIsPackage != priorIsPackage) return !nextIsPackage;
        if (next.ObjectPath.Length != prior.ObjectPath.Length) return next.ObjectPath.Length < prior.ObjectPath.Length;
        return PathIdentity.Compare(next.ObjectPath, prior.ObjectPath) < 0;
    }
}
