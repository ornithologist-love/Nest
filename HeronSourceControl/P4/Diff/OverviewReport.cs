using System.Globalization;
using System.IO;
using HeronUAssetDiff.Core;

namespace HeronUAssetDiff;

internal enum OverviewState { Pending, Loading, Changed, Identical, SavedOnly, OpaqueChanged, Incomplete }

internal sealed record OverviewTarget(string ObjectId, string? FieldKey, DiffSection Section = DiffSection.Property);

internal sealed class OverviewRow(string label, string text, string? tooltip, OverviewTarget target, ComparisonRow row)
{
    public string Label { get; } = label;
    public string Text { get; } = text;
    public string? Tooltip { get; } = tooltip;
    public OverviewTarget Target { get; } = target;
    // Fields with the same name may belong to different components. The overview uses a composite key to remember the selected row and the original object and field for navigation.
    public ComparisonRow Row { get; } = row with { Key = $"{target.Section}\u001f{target.ObjectId}\u001f{row.Key}", Target = target };
}

internal sealed record OverviewAssetContext(string? Revision, string? Map, string? MapTooltip);

internal sealed record OverviewReport(string Title, OverviewAssetContext Context, string Headline, OverviewState State,
    IReadOnlyList<OverviewRow> Rows, bool CanOpenDiagnostics)
{
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
    private static readonly string[] Axes = ["X", "Y", "Z"];

    public static OverviewReport Build(AssetSnapshot? left, AssetSnapshot? right, AssetDiffResult? analysis, bool loading = false)
    {
        var distinctAssets = left?.PackagePath is { } leftPackage && right?.PackagePath is { } rightPackage
            && !PathComparer.Equals(leftPackage, rightPackage);
        var title = PairText(AssetTitle(left), AssetTitle(right), distinctAssets ? " / " : " → ") ?? Tr("diff.pickTwoFiles");
        var context = AssetContext(left, right);
        if (loading)
            return new(title, context, Tr("diff.buildingOverview"), OverviewState.Loading, [], false);
        if (left == null || right == null || analysis == null)
            return new(title, context, Tr("diff.openOrDrop"), OverviewState.Pending, [], false);
        if (!left.IsReadable || !right.IsReadable)
            return new(title, context, Tr("diff.oneSideUnreadable"), OverviewState.Incomplete, [], true);

        var placement = new List<(int Priority, OverviewRow Row)>();
        var appearance = AppearanceRows(analysis.ExternalReferences);
        var hierarchy = new List<OverviewRow>();
        if (analysis.Attachments.Changes.Count > 0)
        {
            var names = analysis.Objects.ToDictionary(item => item.Id, item => item.Name, PathComparer);
            foreach (var change in analysis.Attachments.Changes)
                hierarchy.Add(AttachmentRow(change, names.GetValueOrDefault(change.NodeId, change.NodeId)));
        }
        var settings = new List<(int Priority, OverviewRow Row)>();
        var roots = Roots(left, right, analysis.Objects);
        var rootChanges = ChangedWorldRoots(roots, analysis.Objects);
        var relativeBasisChanges = RelativeBasisChanges(roots, analysis.Attachments.Changes);
        var leftPaths = Paths(left);
        var rightPaths = Paths(right);
        var attachmentPaths = analysis.Attachments.Changes.SelectMany(change => new[] { change.LeftObjectPath, change.RightObjectPath })
            .OfType<string>().Select(CanonicalPath).ToHashSet(PathComparer);

        foreach (var item in analysis.Objects.Where(item => item.Importance == DiffImportance.Business && !IsEditorOnlyObject(item)))
        {
            if (item.Kind is ComparisonKind.Added or ComparisonKind.Removed)
            {
                var path = item.Fields.FirstOrDefault(field => field.Key == "Object.Path");
                var objectPath = CanonicalPath(path?.Right ?? path?.Left ?? "");
                if (!attachmentPaths.Contains(objectPath))
                {
                    var label = IsEditorGraph(item.ClassPath) ? Tr("diff.blueprintNode") : Tr("diff.object");
                    var added = item.Kind == ComparisonKind.Added;
                    var row = DiffPresentation.OverviewChange("Object.Name", label, null, path?.Right ?? path?.Left,
                        added ? null : item.Name, added ? item.Name : null);
                    settings.Add((3, new(label, $"{(added ? Tr("diff.added") : Tr("diff.removed"))} {item.Name}",
                        PairTip(path?.Left, path?.Right), new(item.Id, null), row)));
                }
                continue;
            }

            foreach (var field in item.Fields.Where(field => field.Importance == DiffImportance.Business && Changed(field.Kind)))
            {
                if (field.Key == "Actor.DataLayers")
                {
                    AddLayerRows(hierarchy, item, field);
                    continue;
                }
                if (field.Key is "World.Translation (cm)" or "World.Rotation (X, Y, Z, W)" or "World.Scale" ||
                    field.Key is "Relative.Location (cm)" or "Relative.Rotation (Pitch, Yaw, Roll °)" or "Relative.Scale")
                {
                    var axis = field.Key.Contains("Rotation", StringComparison.Ordinal) ? "rotation"
                        : field.Key.Contains("Scale", StringComparison.Ordinal) ? "scale" : "location";
                    var relative = field.Key.StartsWith("Relative.", StringComparison.Ordinal);
                    if (relative && rootChanges.Contains((item.Id.ToUpperInvariant(), axis))) continue;
                    var row = PlacementRow(item, field, axis, relative, relativeBasisChanges.Contains(item.Id));
                    placement.Add((axis switch { "location" => 0, "rotation" => 1, _ => 2 }, row));
                    continue;
                }
                if (field.Group is "外部资产引用" or "组件挂接" || IsIdentityOrEditorNoise(item, field, leftPaths, rightPaths)) continue;
                settings.Add((SettingPriority(field.Key), SettingRow(item, field)));
            }
        }

        var orderedPlacement = placement.OrderBy(change => change.Priority).Select(change => change.Row).ToArray();
        var rows = settings.OrderBy(setting => setting.Priority).Select(setting => setting.Row)
            .Concat(orderedPlacement).Concat(hierarchy).Concat(appearance.Select(change => change.Row)).ToArray();
        var count = rows.Length;
        var opaqueChanged = analysis.Objects.Any(item => item.Fields.Any(field => field.OpaqueChanged));
        if (count > 0)
        {
            var facts = HeadlineFacts(orderedPlacement, appearance, hierarchy, settings.Count);
            var countLabel = distinctAssets ? Tr("diff.contentDiffs") : Tr("diff.substantiveChanges");
            return new(title, context, Tr("diff.overviewCount", count, countLabel, string.Join(" · ", facts.Take(3))),
                OverviewState.Changed, rows, false);
        }
        if (opaqueChanged)
            return new(title, context, Tr("diff.unparsedBytes"),
                OverviewState.OpaqueChanged, [], true);
        if (left.Issues.Count > 0 || right.Issues.Count > 0 || analysis.Objects.Any(item =>
            item.Fields.Any(field => field.Importance == DiffImportance.Business && field.Kind == ComparisonKind.Unavailable)))
            return new(title, context, Tr("diff.noConfirmedChanges"),
                OverviewState.Incomplete, [], true);

        var savedOnly = analysis.Summary.DiagnosticChanges > 0;
        return new(title, context, savedOnly && !distinctAssets ? Tr("diff.identicalResave") : Tr("diff.identicalContent"),
            savedOnly ? OverviewState.SavedOnly : OverviewState.Identical, [], true);
    }

    private static IEnumerable<string> HeadlineFacts(IReadOnlyList<OverviewRow> placement,
        IReadOnlyList<(OverviewRow Row, string Type, bool Replaced)> appearance, IReadOnlyList<OverviewRow> hierarchy, int settings)
    {
        if (placement.Count > 0)
        {
            var move = placement.FirstOrDefault(row => row.Text.StartsWith(Tr("diff.move"), StringComparison.Ordinal));
            var fact = (move ?? placement[0]).Text.Split(['（', '('])[0];
            yield return move != null ? Tr("diff.placementMove", fact)
                : fact.StartsWith(Tr("diff.rotatePrefix"), StringComparison.Ordinal) || fact.StartsWith(Tr("diff.scalePrefix"), StringComparison.Ordinal) ? fact : Tr("diff.placementAdjust");
        }
        if (appearance.Count > 0)
        {
            var replacements = appearance.Where(row => row.Replaced).GroupBy(row => row.Type)
                .OrderByDescending(group => group.Count()).FirstOrDefault();
            yield return replacements == null ? Tr("diff.refChanges", appearance.Count) : Tr("diff.replaceCount", replacements.Count(), replacements.Key);
        }
        if (hierarchy.Count > 0) yield return hierarchy.Any(row => row.Label == "DataLayer") ? Tr("diff.dataLayerChanged") : Tr("diff.hierarchyAdjust");
        if (settings > 0) yield return Tr("diff.settingChanges", settings);
    }

    private static OverviewAssetContext AssetContext(AssetSnapshot? left, AssetSnapshot? right)
    {
        var revision = DiffInteraction.RevisionPair(left?.FilePath, right?.FilePath);
        var oldMap = Actor(left)?.MapPath;
        var newMap = Actor(right)?.MapPath;
        return new(revision, PairText(ShortName(oldMap), ShortName(newMap)), PairTip(oldMap, newMap));
    }

    private static string? AssetTitle(AssetSnapshot? asset) => Actor(asset)?.Label
        ?? ShortName(asset?.PackagePath)
        ?? (asset == null ? null : Path.GetFileNameWithoutExtension(asset.FilePath));

    private static SnapshotActorContext? Actor(AssetSnapshot? asset) => asset?.IsExternalActor == true ? asset.Actors.FirstOrDefault() : null;

    private static List<(OverviewRow Row, string Type, bool Replaced)> AppearanceRows(IReadOnlyList<AssetReferenceChange> references)
    {
        var changes = references.Where(change => Changed(change.Kind)).ToArray();
        var propertyChanges = changes.Where(change => change.Left?.SourceObjectId != null || change.Right?.SourceObjectId != null).ToArray();
        var coveredLeft = ReferenceTargets(propertyChanges.Select(change => change.Left?.Target));
        var coveredRight = ReferenceTargets(propertyChanges.Select(change => change.Right?.Target));
        var displayed = new HashSet<(string?, string?)>();
        var rows = new List<(OverviewRow, string, bool)>();
        foreach (var change in changes.OrderByDescending(change => change.Right?.SourceObjectId != null || change.Left?.SourceObjectId != null))
        {
            var before = change.Left?.Target;
            var after = change.Right?.Target;
            var property = change.Right?.PropertyPath ?? change.Left?.PropertyPath;
            if (property == null)
            {
                if (Covered(before, coveredLeft)) before = null;
                if (Covered(after, coveredRight)) after = null;
                if (before == null && after == null || !displayed.Add((before?.ObjectPath.ToUpperInvariant(), after?.ObjectPath.ToUpperInvariant()))) continue;
            }
            var type = AppearanceType(property, (after ?? before)!.ShortName);
            var label = property == null ? type : PropertyName(property);
            var sameAsset = SameTarget(before, after);
            var text = sameAsset
                ? $"{after!.ShortName}  {change.Left!.KindLabel} → {change.Right!.KindLabel}"
                : DifferenceText(before?.ShortName, after?.ShortName);
            rows.Add((new(label, text, PairTip(before?.ObjectPath, after?.ObjectPath),
                new(AssetSnapshotComparer.ExternalReferencesViewId, change.Id, DiffSection.ExternalReferences),
                DiffPresentation.ReferenceRow(change)), type, !sameAsset && before != null && after != null));
        }
        return rows;
    }

    private static ILookup<string, AssetReferenceTarget> ReferenceTargets(IEnumerable<AssetReferenceTarget?> targets) =>
        targets.OfType<AssetReferenceTarget>().ToLookup(target => target.PackagePath, PathComparer);

    private static bool Covered(AssetReferenceTarget? target, ILookup<string, AssetReferenceTarget> others) =>
        target != null && others[target.PackagePath].Any(other => PathComparer.Equals(other.ObjectPath, target.ObjectPath)
            || PathComparer.Equals(target.ObjectPath, target.PackagePath) || PathComparer.Equals(other.ObjectPath, other.PackagePath));

    private static bool SameTarget(AssetReferenceTarget? left, AssetReferenceTarget? right) =>
        left != null && right != null && PathComparer.Equals(left.ObjectPath, right.ObjectPath);

    private static string AppearanceType(string? property, string name)
    {
        if (property?.Contains("Material", StringComparison.OrdinalIgnoreCase) == true || name.StartsWith("MI_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("M_", StringComparison.OrdinalIgnoreCase)) return Tr("common.material");
        if (property?.Contains("Mesh", StringComparison.OrdinalIgnoreCase) == true || name.StartsWith("SM_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("SK_", StringComparison.OrdinalIgnoreCase)) return Tr("common.model");
        if (property?.Contains("Texture", StringComparison.OrdinalIgnoreCase) == true || name.StartsWith("T_", StringComparison.OrdinalIgnoreCase)) return Tr("common.texture");
        return Tr("diff.assetReference");
    }

    private static OverviewRow AttachmentRow(AttachmentChange change, string name)
    {
        var category = change.Kind switch
        {
            AttachmentChangeKind.FolderChanged => Tr("diff.outlinerFolder"),
            AttachmentChangeKind.SocketChanged => Tr("diff.socket"),
            _ => Tr("diff.attachments"),
        };
        var text = change.Text.Replace(Tr("diff.outlinerFolderPrefix"), "", StringComparison.Ordinal)
            .Replace(Tr("diff.reattachPrefix"), Tr("diff.reparentPrefix"), StringComparison.Ordinal).Replace("Socket ", Tr("diff.socketPrefix"), StringComparison.Ordinal)
            .Replace(Tr("assetcore.unserialized"), Tr("diff.noRecord"), StringComparison.Ordinal);
        return new(category, text, PairTip(change.LeftObjectPath, change.RightObjectPath),
            new(change.NodeId, change.Id, DiffSection.Attachment),
            DiffPresentation.OverviewChange(change.Id, name, category, change.RightObjectPath ?? change.LeftObjectPath,
                change.Left, change.Right));
    }

    private static void AddLayerRows(ICollection<OverviewRow> rows, ObjectComparison item, FieldComparison field)
    {
        var left = Layers(field.Left);
        var right = Layers(field.Right);
        Add(right.Except(left, PathComparer), added: true);
        Add(left.Except(right, PathComparer), added: false);

        void Add(IEnumerable<string> paths, bool added)
        {
            foreach (var path in paths)
                rows.Add(new("DataLayer", $"{(added ? "+" : "−")} {ShortName(path)}", path, new(item.Id, field.Key),
                    DiffPresentation.OverviewChange($"{field.Key}:{path}", "DataLayer", item.Name, field.Key,
                        added ? null : path, added ? path : null)));
        }
    }

    private static string[] Layers(string? value) => (value ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Where(path => path is not ("∅" or "None")).Select(CanonicalPath).ToArray();

    private static OverviewRow PlacementRow(ObjectComparison item, FieldComparison field, string axis, bool relative, bool basisChanged)
    {
        var label = axis switch { "location" => Tr("diff.location"), "rotation" => Tr("diff.rotation"), _ => Tr("diff.scale") };
        var where = relative ? Tr("diff.relativeOf", item.Name, label) : label;
        var text = DifferenceText(ReadableValue(field.DisplayLeft ?? field.Left), ReadableValue(field.DisplayRight ?? field.Right));
        if (field.Kind == ComparisonKind.Modified && !basisChanged)
        {
            if (axis == "rotation" && field.Delta != null) text = Tr("diff.rotated", field.Delta);
            if (axis == "location" && Vector(field.Left) is { } before && Vector(field.Right) is { } after)
                text = Movement(before, after) ?? text;
            if (axis == "scale" && Vector(field.Left) is { } oldScale && Vector(field.Right) is { } newScale)
                text = Scale(oldScale, newScale) ?? text;
        }
        return new(where, text, PairTip(field.Left, field.Right), new(item.Id, field.Key),
            DiffPresentation.OverviewField(item, field, label));
    }

    private static double[]? Vector(string? raw)
    {
        var parts = raw?.Trim().Trim('(', ')').Split(',', StringSplitOptions.TrimEntries);
        if (parts?.Length != 3) return null;
        var values = new double[3];
        for (var index = 0; index < parts.Length; index++)
            if (!double.TryParse(parts[index], NumberStyles.Float, CultureInfo.InvariantCulture, out values[index]) || !double.IsFinite(values[index]))
                return null;
        return values;
    }

    private static string? Movement(double[] before, double[] after)
    {
        var offsets = before.Zip(after, (first, second) => second - first).ToArray();
        var max = offsets.Max(value => Math.Abs(value));
        if (max == 0 || !double.IsFinite(max)) return null;
        var distance = max * Math.Sqrt(offsets.Sum(offset => (offset / max) * (offset / max)));
        if (!double.IsFinite(distance)) return null;
        if (distance < 0.01) return Tr("diff.movedTiny");
        var magnitude = distance >= 100 ? $"{(distance / 100).ToString("0.00", CultureInfo.InvariantCulture)} m" : $"{Centimeters(distance)} cm";
        var axes = Axes.Zip(offsets).Where(pair => Math.Abs(pair.Second) >= 0.01)
            .Select(pair => $"{pair.First} {(pair.Second > 0 ? "+" : "−")}{Centimeters(Math.Abs(pair.Second))} cm");
        var directions = string.Join(Tr("common.comma"), axes);
        return directions.Length == 0 ? Tr("diff.moved", magnitude) : Tr("diff.movedDirs", magnitude, directions);
    }

    private static string Centimeters(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string? Scale(double[] before, double[] after)
    {
        var changed = Enumerable.Range(0, Axes.Length).Where(index => before[index] != after[index]).ToArray();
        if (changed.Length == 0) return null;
        if (changed.Length == 3 && before.All(value => Math.Abs(value) > 1e-8))
        {
            var ratios = before.Zip(after, (first, second) => second / first).ToArray();
            if (ratios.All(value => double.IsFinite(value) && Math.Abs(value - ratios[0]) < 1e-5))
                return Tr("diff.scaledTo", Number(ratios[0]));
        }
        return Tr("diff.scaledAxes", string.Join(Tr("common.comma"), changed.Select(index => $"{Axes[index]} {Number(before[index])} → {Number(after[index])}")));
    }

    private static string Number(double value) => value.ToString(Math.Abs(value) is > 0 and < 0.0001 ? "G4" : "0.####", CultureInfo.InvariantCulture);

    private static HashSet<(string, string)> ChangedWorldRoots(ILookup<string, string> roots, IReadOnlyList<ObjectComparison> changes)
    {
        var keys = new HashSet<(string, string)>();
        foreach (var actor in changes.Where(item => roots.Contains(item.Id)))
        {
            foreach (var field in actor.Fields.Where(field => Changed(field.Kind)))
            {
                var axis = field.Key switch { "World.Translation (cm)" => "location", "World.Rotation (X, Y, Z, W)" => "rotation", "World.Scale" => "scale", _ => null };
                if (axis == null) continue;
                foreach (var root in roots[actor.Id])
                    keys.Add((root.ToUpperInvariant(), axis));
            }
        }
        return keys;
    }

    private static HashSet<string> RelativeBasisChanges(ILookup<string, string> roots, IReadOnlyList<AttachmentChange> changes)
    {
        var ids = new HashSet<string>(PathComparer);
        foreach (var change in changes.Where(change => change.Kind != AttachmentChangeKind.FolderChanged))
        {
            ids.Add(change.NodeId);
            foreach (var root in roots[change.NodeId]) ids.Add(root);
        }
        return ids;
    }

    private static ILookup<string, string> Roots(AssetSnapshot left, AssetSnapshot right, IReadOnlyList<ObjectComparison> changes)
    {
        var leftIds = changes.Where(item => item.LeftSourceId != null)
            .ToDictionary(item => item.LeftSourceId!, item => item.Id, PathComparer);
        return ActorRoots(left).Select(node => (Actor: Align(node.Id), Root: Align(node.RootComponentId!)))
            .Concat(ActorRoots(right).Select(node => (Actor: node.Id, Root: node.RootComponentId!)))
            .ToLookup(node => node.Actor, node => node.Root, PathComparer);

        string Align(string id) => leftIds.GetValueOrDefault(id, id);
        static IEnumerable<AttachmentNode> ActorRoots(AssetSnapshot asset) =>
            (asset.Attachments?.Nodes ?? []).Where(node => node.Kind == AttachmentNodeKind.Actor && node.RootComponentId != null);
    }

    private static Dictionary<string, string> Paths(AssetSnapshot asset)
    {
        var paths = new Dictionary<string, string>(PathComparer);
        foreach (var item in asset.Objects)
        {
            if (item.Fields.FirstOrDefault(field => field.Key == "Object.Path")?.Value is not { Length: > 0 } path) continue;
            path = CanonicalPath(path);
            paths.TryAdd(path, item.Id);
            if (!path.StartsWith('/') && asset.PackagePath is { } package) paths.TryAdd($"{package}.{path}", item.Id);
        }
        return paths;
    }

    private static bool IsIdentityOrEditorNoise(ObjectComparison item, FieldComparison field,
        IReadOnlyDictionary<string, string> leftPaths, IReadOnlyDictionary<string, string> rightPaths)
    {
        if (field.Key is "Object.Path" or "Actor.GUID" or "BlueprintGuid" or "NodeGuid" or "NodePosX" or "NodePosY"
            or "ThumbnailInfo" or "EditorOnlyData" || field.Key.StartsWith("LastEditedDocuments", StringComparison.Ordinal)
            || field.Key.EndsWith(".$EnumType", StringComparison.Ordinal)) return true;
        if (field.Key == "Object.Name" && (item.Id[(item.Id.LastIndexOf('/') + 1)..].StartsWith("role:", StringComparison.Ordinal)
            || PathComparer.Equals(item.Id, "asset:" + item.ClassPath))) return true;
        if (field.Key is "Object.Class" or "Object.Owner" || field.Group == "对象关系")
            return field.Left != null && field.Right != null && leftPaths.TryGetValue(CanonicalPath(field.Left), out var leftId)
                && rightPaths.TryGetValue(CanonicalPath(field.Right), out var rightId) && PathComparer.Equals(leftId, rightId);
        return false;
    }

    private static bool IsEditorGraph(string classPath) => classPath.StartsWith("/Script/BlueprintGraph.", StringComparison.Ordinal)
        || classPath.StartsWith("/Script/Engine.EdGraph", StringComparison.Ordinal);

    private static bool IsEditorOnlyObject(ObjectComparison item) => item.ClassPath is
        "/Script/Engine.MaterialEditorOnlyData" or "/Script/Engine.MaterialInstanceEditorOnlyData" or "/Script/Engine.MaterialFunctionEditorOnlyData";

    private static int SettingPriority(string key) => key.Contains("Intensity", StringComparison.OrdinalIgnoreCase)
        || key.Contains("Visibility", StringComparison.OrdinalIgnoreCase) || key.Contains("Shadow", StringComparison.OrdinalIgnoreCase)
        || key.Contains("Collision", StringComparison.OrdinalIgnoreCase) || key is "bHidden" or "bHiddenInGame" or "bVisible" ? 0
        : key.StartsWith("Object.", StringComparison.Ordinal) ? 4 : 2;

    private static OverviewRow SettingRow(ObjectComparison item, FieldComparison field)
    {
        var left = SettingValue(field.DisplayLeft ?? field.Left, field.LeftBoolean);
        var right = SettingValue(field.DisplayRight ?? field.Right, field.RightBoolean);
        var name = PropertyName(field.Key);
        if (name == field.Key) name = DiffPresentation.FieldLabel(field.Key);
        var label = IsEditorGraph(item.ClassPath) ? Tr("diff.blueprintNodeNamed", name) : name;
        return new(label, $"{left} → {right}", $"{item.Name} · {field.Key}\n{PairTip(field.Left, field.Right)}", new(item.Id, field.Key),
            DiffPresentation.OverviewField(item, field, name));

        static string SettingValue(string? value, bool? flag) => flag switch
        {
            true => Tr("diff.checked"),
            false => Tr("diff.unchecked"),
            _ => value == null ? Tr("diff.notWritten") : ReadableValue(value) ?? Tr("diff.empty"),
        };
    }

    private static string PropertyName(string key)
    {
        if (DiffPresentation.MeshFieldLabel(key) is { } meshField)
            return key.StartsWith("Mesh.Nanite.", StringComparison.Ordinal) && key != "Mesh.Nanite.Enabled" ? $"Nanite {meshField}" : meshField;
        if (key.StartsWith("OverrideMaterials[", StringComparison.Ordinal)) return Tr("diff.materialSlot", key["OverrideMaterials".Length..]);
        if (key.StartsWith("TextureParameterValues[", StringComparison.Ordinal))
            return Tr("diff.textureSlot", key["TextureParameterValues".Length..].Split('.')[0]);
        if (key.EndsWith(".CollisionEnabled", StringComparison.Ordinal)) return Tr("diff.collisionEnabled");
        if (key.EndsWith(".CollisionProfileName", StringComparison.Ordinal)) return Tr("diff.collisionProfile");
        return key switch
        {
            "StaticMesh" => Tr("diff.staticMesh"), "SkeletalMesh" => Tr("diff.skeletalMesh"), "Parent" => Tr("diff.parentMaterial"),
            "Actor.Label" or "Object.Name" => Tr("diff.name"), "Object.Class" => Tr("diff.type"), "Object.Owner" => Tr("diff.owner"), "Actor.Map" => Tr("diff.map"),
            "Intensity" or "LightIntensity" => Tr("diff.lightIntensity"), "LightColor" => Tr("diff.lightColor"), "CastShadow" or "bCastShadow" => Tr("diff.castShadow"),
            "bVisible" or "Visibility" => Tr("diff.visibility"), "bHidden" or "bHiddenInGame" => Tr("diff.hidden"), "CollisionEnabled" => Tr("diff.collisionEnabled"),
            "CollisionProfileName" => Tr("diff.collisionProfile"), _ => key,
        };
    }

    private static string? ReadableValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value is "∅" or "None") return null;
        if (value.StartsWith("ECollisionEnabled::", StringComparison.Ordinal))
            return value["ECollisionEnabled::".Length..] switch
            {
                "NoCollision" => Tr("diff.off"), "QueryOnly" => Tr("diff.queryOnly"), "PhysicsOnly" => Tr("diff.physicsOnly"), "QueryAndPhysics" => Tr("diff.queryAndPhysics"),
                "ProbeOnly" => Tr("diff.probeOnly"), "QueryAndProbe" => Tr("diff.queryAndProbe"), _ => value,
            };
        var visible = value.StartsWith('/') ? ShortName(value) ?? value : value;
        return visible.Length > 90 ? visible[..90] + "…" : visible;
    }

    private static string? ShortName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var name = path[(path.LastIndexOf('/') + 1)..];
        return name.Split('.', ':')[^1];
    }

    private static string DifferenceText(string? before, string? after) => before == null ? Tr("diff.addedValue", after ?? Tr("diff.empty"))
        : after == null ? Tr("diff.removedValue", before) : $"{before} → {after}";

    private static string? PairText(string? before, string? after, string separator = " → ") =>
        before == null || after == null || PathComparer.Equals(before, after) ? after ?? before : before + separator + after;

    private static string? PairTip(string? before, string? after) => before == null && after == null ? null
        : Tr("diff.oldNewTip", before ?? "—", after ?? "—");

    private static string CanonicalPath(string path) => path.Replace(':', '.');

    private static bool Changed(ComparisonKind kind) => kind is ComparisonKind.Added or ComparisonKind.Removed or ComparisonKind.Modified;
}
