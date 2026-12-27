using System.Globalization;
using UAssetAPI.PropertyTypes.Objects;
using UAssetAPI.PropertyTypes.Structs;
using UAssetAPI.UnrealTypes;

namespace HeronUAssetDiff.Core;

internal static class AssetPropertyKeys
{
    internal const string StaticMeshClass = "/Script/Engine.StaticMesh";

    internal static bool IsMaterialParameters(string? ownerClass, string? property) =>
        ownerClass is "/Script/Engine.MaterialInstance" or "/Script/Engine.MaterialInstanceConstant"
            or "/Script/Engine.MaterialInstanceDynamic" or "/Script/Engine.MaterialInstanceEditorOnlyData"
        && property is "ScalarParameterValues" or "VectorParameterValues" or "DoubleVectorParameterValues"
            or "TextureParameterValues" or "TextureCollectionParameterValues" or "ConstantDataCollectionParameterValues"
            or "RuntimeVirtualTextureParameterValues" or "SparseVolumeTextureParameterValues" or "FontParameterValues"
            or "StaticSwitchParameters" or "StaticSwitchParameters_DEPRECATED"
            or "StaticComponentMaskParameters" or "StaticComponentMaskParameters_DEPRECATED"
            or "TerrainLayerWeightParameters" or "TerrainLayerWeightParameters_DEPRECATED";

    internal static bool IsMeshMaterials(string? ownerClass, string key) => ownerClass == StaticMeshClass && key == "StaticMaterials";

    internal static bool IsMeshSectionMap(string? ownerClass, string key) => ownerClass == StaticMeshClass
        && key is "SectionInfoMap.Map" or "OriginalSectionInfoMap.Map";

    internal static string? MaterialSlotIdentity(PropertyData? property) =>
        Field(property, "MaterialSlotName")?.RawValue is FName name && IsNamed(name)
            ? "slot:" + name
            : null;

    internal static string? ParameterIdentity(PropertyData? property)
    {
        var info = Field(property, "ParameterInfo");
        if (Field(info, "Name")?.RawValue is not FName name || !IsNamed(name)) return null;

        var parameter = name.ToString().Replace("@", "@@", StringComparison.Ordinal);
        if (int.TryParse(parameter, NumberStyles.None, CultureInfo.InvariantCulture, out _)) parameter = "@" + parameter;
        var index = Field(info, "Index")?.RawValue as int?;
        var association = Field(info, "Association");
        var kind = association switch
        {
            BytePropertyData { ByteType: BytePropertyType.FName } value => value.EnumValue?.ToString(),
            BytePropertyData value => value.Value.ToString(CultureInfo.InvariantCulture),
            _ => association?.RawValue?.ToString(),
        };
        var separator = kind?.LastIndexOf(':') ?? -1;
        var associationName = separator >= 0 ? kind![(separator + 1)..] : kind;
        return associationName switch
        {
            null when index is null or -1 => parameter,
            "GlobalParameter" or "0" => parameter,
            "LayerParameter" or "1" when index is >= 0 => $"{parameter}@Layer:{index.Value.ToString(CultureInfo.InvariantCulture)}",
            "BlendParameter" or "2" when index is >= 0 => $"{parameter}@Blend:{index.Value.ToString(CultureInfo.InvariantCulture)}",
            _ => null,
        };
    }

    internal static string? MeshSectionIdentity(object? key) => key is PropertyData { RawValue: uint packed }
        ? string.Create(CultureInfo.InvariantCulture, $"LOD {packed >> 16}, Section {packed & 0xffff}")
        : null;

    private static bool IsNamed(FName name) => name.ToString() is not ("" or "None");

    private static PropertyData? Field(PropertyData? property, string name) =>
        (property as StructPropertyData)?.Value?.FirstOrDefault(field => field?.Name?.ToString() == name);
}
