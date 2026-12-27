using System.Globalization;
using UAssetAPI;

namespace HeronUAssetDiff.Core;

internal static class StaticMeshRegistryFields
{
    // Unreal writes these render and collision facts to the registry even when the export is opaque.
    private static readonly (string Tag, string Key, bool IsNumber)[] Tags =
    [
        ("ApproxSize", "Mesh.Geometry.ApproxSize (cm)", false),
        ("Triangles", "Mesh.Geometry.Triangles", true),
        ("Vertices", "Mesh.Geometry.Vertices", true),
        ("UVChannels", "Mesh.Geometry.UVChannels", true),
        ("HasHiResMesh", "Mesh.Geometry.HasHiResMesh", false),
        ("LODs", "Mesh.LOD.Count", true),
        ("LODGroup", "Mesh.LOD.Group", false),
        ("MinLOD", "Mesh.LOD.Min", false),
        ("MaxLOD", "Mesh.LOD.Max", false),
        ("QualityLevelMinLOD", "Mesh.LOD.QualityLevelMin", false),
        ("NaniteEnabled", "Mesh.Nanite.Enabled", false),
        ("NaniteTriangles", "Mesh.Nanite.Triangles", true),
        ("NaniteVertices", "Mesh.Nanite.Vertices", true),
        ("NaniteFallbackPercent", "Mesh.Nanite.FallbackPercent", true),
        ("Materials", "Mesh.Materials.SlotCount", true),
        ("DefaultCollision", "Mesh.Collision.Profile", false),
        ("CollisionComplexity", "Mesh.Collision.Complexity", false),
        ("CollisionPrims", "Mesh.Collision.PrimitiveCount", true),
        ("SectionsWithCollision", "Mesh.Collision.SectionCount", true),
        ("NeverStream", "Mesh.Streaming.NeverStream", false),
    ];

    internal static void Add(IEnumerable<FAssetRegistryRecord> records, string name, string path,
        string? packagePath, Action<SnapshotField> add)
    {
        var identity = StringComparer.OrdinalIgnoreCase;
        var fullPath = packagePath == null ? path : packagePath + "." + name;
        var matches = records.Where(record => (record.ClassName is AssetPropertyKeys.StaticMeshClass or "StaticMesh")
            && (identity.Equals(record.Path, name) || identity.Equals(record.Path, path) || identity.Equals(record.Path, fullPath)))
            .Take(2).ToArray();
        if (matches.Length != 1) return;

        foreach (var (tag, key, isNumber) in Tags)
        {
            if (!matches[0].TagMap.TryGetValue(tag, out var value) || value == null) continue;
            if (isNumber && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                && double.IsFinite(number))
                add(new(key, value, SnapshotValueKind.Number, [number]));
            else
                add(new(key, value));
        }
    }
}
