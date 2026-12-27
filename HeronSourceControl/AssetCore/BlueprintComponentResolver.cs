using System.Collections.Concurrent;

namespace HeronUAssetDiff.Core;

public enum ComponentTemplateIssue { MissingBlueprint, IncompleteBlueprint, AmbiguousTemplate, InheritanceCycle }

/// <summary>Templates run from the derived blueprint to its parents. Native defaults are not serialized.</summary>
public sealed record ComponentResolution(SnapshotObject Instance, IReadOnlyList<SnapshotObject> Templates,
    ComponentTemplateIssue? Issue = null, string? IssuePackage = null)
{
    /// <summary>Keep explicit overrides (including null references) and the original field metadata.</summary>
    public SnapshotField? FindField(string key)
    {
        if (Instance.FindField(key) is { } value) return value;
        foreach (var template in Templates)
            if (template.FindField(key) is { } inherited) return inherited;
        return null;
    }
}

/// <summary>
/// Resolve components against a single revision of the blueprint hierarchy. The loader receives
/// Unreal package paths without the object suffix. Reuse one resolver per scan or revision.
/// </summary>
public sealed class BlueprintComponentResolver(Func<string, AssetSnapshot?> readPackage)
{
    private sealed record Blueprint(string Parent, ILookup<string, SnapshotObject> Templates,
        (string Member, string Template)[] Bindings);

    private readonly ConcurrentDictionary<string, Lazy<Blueprint?>> cache = new(StringComparer.OrdinalIgnoreCase);

    public BlueprintComponentResolver(string content, CancellationToken token = default)
        : this(package => AssetInspector.GameAssetFile(content, package) is { } file && File.Exists(file)
            ? AssetSnapshotReader.Read(file, token) : null) { }

    public ComponentResolution Resolve(SnapshotObject actor, SnapshotObject component)
    {
        var templates = new List<SnapshotObject>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var instance = component.FindField("CreationMethod")?.Value == "EComponentCreationMethod::UserConstructionScript"
            ? component.FindField("Object.Path")?.Value : null;
        var bound = new HashSet<SnapshotObject>(ReferenceEqualityComparer.Instance);
        var cls = actor.ClassPath;
        while (ExternalAssetReferences.PathTarget(cls) is { PackagePath: var package } &&
               !package.StartsWith("/Script/", StringComparison.OrdinalIgnoreCase))
        {
            if (!visited.Add(package))
                return new(component, templates, ComponentTemplateIssue.InheritanceCycle, package);
            var bp = cache.GetOrAdd(package, p => new Lazy<Blueprint?>(() => ReadBlueprint(p))).Value;
            if (bp == null)
                return new(component, templates, ComponentTemplateIssue.MissingBlueprint, package);
            if (bp.Parent.Length == 0)
                return new(component, templates, ComponentTemplateIssue.IncompleteBlueprint, package);

            var candidates = bp.Templates[component.ClassPath];
            var matches = candidates.Where(t => t.Name == component.Name || t.Name == component.Name + "_GEN_VARIABLE").ToArray();
            if (matches.Length > 1 || matches.Any(t => !t.PropertiesReadable))
                return new(component, templates, ComponentTemplateIssue.AmbiguousTemplate, package);
            templates.AddRange(matches);
            if (templates.Count == 0 && !string.IsNullOrEmpty(instance))
            {
                foreach (var (member, template) in bp.Bindings)
                    if (actor.Fields.Any(f => f.Kind == SnapshotValueKind.ObjectPath &&
                        f.Key.Equals(member, StringComparison.OrdinalIgnoreCase) && f.Value == instance))
                        bound.UnionWith(candidates.Where(t => t.Name == template));
            }
            cls = bp.Parent;
        }
        if (templates.Count == 0 && bound.Count > 0)
        {
            if (bound.Count != 1 || bound.Single() is not { PropertiesReadable: true } template)
                return new(component, templates, ComponentTemplateIssue.AmbiguousTemplate,
                    ExternalAssetReferences.PathTarget(actor.ClassPath)?.PackagePath);
            templates.Add(template);
        }
        return new(component, templates);
    }

    private Blueprint? ReadBlueprint(string package)
    {
        var bp = readPackage(package);
        if (bp == null) return null;
        var parent = bp.IsReadable ? bp.Objects.Select(o => o.FindField("ParentClass")?.Value)
            .FirstOrDefault(value => value != null) : null;
        // Keep templates and bindings in the cache, not the graphs or their pin data.
        var templates = bp.Objects.Where(o => o.Blueprint == null &&
            (o.FindField("Export.ObjectFlags") is not { } flags || flags.Value.Contains("RF_ArchetypeObject", StringComparison.Ordinal)));
        return new(parent ?? "", templates.ToLookup(o => o.ClassPath, StringComparer.Ordinal),
            ComponentBindings(bp).Distinct().ToArray());
    }

    // A script may rename an AddComponent result. Its assignment to an Actor member survives the rename.
    private static IEnumerable<(string Member, string Template)> ComponentBindings(AssetSnapshot bp)
    {
        var setters = bp.Objects.Where(o => o.ClassPath == "/Script/BlueprintGraph.K2Node_VariableSet"
            && o.Blueprint?.PinsReadable == true && o.FindField("VariableReference.bSelfContext")?.Value == "True")
            .ToLookup(o => o.Id);
        foreach (var node in bp.Objects.Where(o => o.ClassPath == "/Script/BlueprintGraph.K2Node_AddComponent"))
        {
            if (node.Blueprint is not { PinsReadable: true } graph) continue;
            var name = graph.Pins.FirstOrDefault(p => !p.IsOutput && !p.Orphaned && p.Name == "TemplateName");
            if (name == null || name.Links.Count != 0 || name.Default.Length == 0) continue;
            foreach (var pin in graph.Pins.Where(p => p.IsOutput && !p.Orphaned && p.Name == "ReturnValue"))
            foreach (var link in pin.Links)
            foreach (var setter in setters[link.ObjectId])
            {
                var member = setter.FindField("VariableReference.MemberName")?.Value;
                if (member != null && setter.Blueprint!.Pins.Any(p => p.Id == link.PinId && !p.IsOutput &&
                    !p.Orphaned && p.Name == member && p.Links.Count == 1 && p.Links[0].PinId == pin.Id &&
                    p.Links[0].ObjectId == node.Id))
                    yield return (member, name.Default);
            }
        }
    }
}
