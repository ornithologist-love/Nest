using System.Text.Json;
using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.UnrealTypes;

namespace HeronUAssetDiff.Core;

internal static class SnapshotExportReader
{
    public static bool HasReadableProperties(Export export) => export is
        NormalExport { Data: not null } or AssetImportDataExport or DataTableExport or EnumExport
        or FieldExport or LevelExport or MetaDataExport or PropertyExport or StringTableExport;

    public static void Add(UAsset asset, Export export, Action<SnapshotField> add, int decodedBytes = 0)
    {
        void Value(string key, object? value) => SnapshotPropertyReader.AddValue(asset, value, key, add);

        Value("Export.Outer", export.OuterIndex);
        Value("Export.Super", export.SuperIndex);
        Value("Export.Template", export.TemplateIndex);
        Value("Export.ObjectFlags", export.ObjectFlags);
        Value("Export.PackageFlags", export.PackageFlags);
        Value("Export.PackageGuid", export.PackageGuid);
        Value("Export.Forced", export.bForcedExport);
        Value("Export.NotForClient", export.bNotForClient);
        Value("Export.NotForServer", export.bNotForServer);
        Value("Export.NotAlwaysLoadedForEditorGame", export.bNotAlwaysLoadedForEditorGame);
        Value("Export.IsInheritedInstance", export.IsInheritedInstance);
        Value("Export.IsAsset", export.bIsAsset);
        Value("Export.GeneratePublicHash", export.GeneratePublicHash);
        AddDependencies(asset, export.CreateBeforeCreateDependencies, "Export.Dependencies.CreateBeforeCreate", add);
        AddDependencies(asset, export.CreateBeforeSerializationDependencies, "Export.Dependencies.CreateBeforeSerialization", add);
        AddDependencies(asset, export.SerializationBeforeCreateDependencies, "Export.Dependencies.SerializationBeforeCreate", add);
        AddDependencies(asset, export.SerializationBeforeSerializationDependencies, "Export.Dependencies.SerializationBeforeSerialization", add);

        if (export.Extras is { } extra && (decodedBytes == 0 || decodedBytes < extra.Length))
            add(SnapshotField.Opaque("Export.ExtraData", decodedBytes == 0 ? extra : extra[decodedBytes..]));
        if (export is RawExport { Data: { } raw })
            add(SnapshotField.Opaque("Export.RawData", raw));

        if (export is NormalExport normal)
        {
            Value("Export.ObjectGuid", normal.ObjectGuid);
            Value("Export.SerializationControl", normal.SerializationControl);
            Value("Export.OverrideOperation", normal.Operation);
        }

        if (export is FieldExport field)
            Value("Field", field.Field);
        if (export is StructExport structure)
        {
            Value("Struct.Super", structure.SuperStruct);
            Value("Struct.Children", structure.Children);
            Value("Struct.Properties", structure.LoadedProperties);
            if (structure.ScriptBytecodeRaw is { Length: > 0 } script)
                add(SnapshotField.Opaque("Struct.Bytecode", script));
            else
                Value("Struct.Bytecode", structure.ScriptBytecode);
        }

        switch (export)
        {
            case ClassExport blueprint:
                Value("Class.Flags", blueprint.ClassFlags);
                Value("Class.Within", blueprint.ClassWithin);
                Value("Class.ConfigName", blueprint.ClassConfigName);
                Value("Class.GeneratedBy", blueprint.ClassGeneratedBy);
                Value("Class.DeprecatedForceScriptOrder", blueprint.bDeprecatedForceScriptOrder);
                Value("Class.Cooked", blueprint.bCooked);
                Value("Class.DefaultObject", blueprint.ClassDefaultObject);
                AddMap(blueprint.FuncMap, "Class.Functions", Value);
                AddInterfaces(asset, blueprint.Interfaces, Value, add);
                break;
            case FunctionExport function:
                Value("Function.Flags", function.FunctionFlags);
                break;
            case UserDefinedStructExport definedStruct:
                Value("UserStruct.Flags", definedStruct.StructFlags);
                Value("UserStruct.SerializationControl", definedStruct.SerializationControl2);
                Value("UserStruct.OverrideOperation", definedStruct.Operation2);
                Value("UserStruct.DefaultValues", definedStruct.StructData);
                break;
            case PropertyExport property:
                Value("PropertyDefinition", property.Property);
                break;
            case EnumExport enumeration when enumeration.Enum != null:
                Value("Enum.CppForm", enumeration.Enum.CppForm);
                AddMap(enumeration.Enum.Names?.Select(item => KeyValuePair.Create(item.Item1, item.Item2)), "Enum.Values", Value);
                break;
            case DataTableExport table when table.Table?.Data != null:
                if (table.Table.Data.Count == 0) Value("DataTable.Rows", AssetText.Tr("assetcore.empty", "空"));
                foreach (var row in table.Table.Data)
                    SnapshotPropertyReader.Add(asset, row, NamedKey("DataTable.Rows", row.Name), add);
                break;
            case StringTableExport table when table.Table != null:
                Value("StringTable.Namespace", table.Table.TableNamespace);
                AddMap(table.Table, "StringTable.Entries", Value);
                break;
            case LevelExport level:
                Value("Level.Owner", level.Owner);
                Value("Level.Actors", level.Actors);
                Value("Level.URL", level.URL);
                Value("Level.Model", level.Model);
                Value("Level.ModelComponents", level.ModelComponents);
                Value("Level.ScriptActor", level.LevelScriptActor);
                Value("Level.NavListStart", level.NavListStart);
                Value("Level.NavListEnd", level.NavListEnd);
                break;
            case MetaDataExport metadata:
                AddMap(metadata.RootMetaData, "Metadata.Root", Value);
                AddObjectMetadata(asset, metadata.ObjectMetaData, Value, add);
                break;
            case AssetImportDataExport import:
                AddImportData(import.Json?.ToString(), Value);
                break;
        }
    }

    private static void AddDependencies(UAsset asset, IEnumerable<FPackageIndex>? dependencies, string key, Action<SnapshotField> add)
    {
        if (dependencies == null) return;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unresolved = false;
        foreach (var dependency in dependencies)
        {
            if (Resolve(asset, dependency?.Index ?? 0) is { Length: > 0 } path)
                paths.Add(path);
            else
                unresolved = true;
        }
        foreach (var path in paths.Order(StringComparer.OrdinalIgnoreCase))
            add(new(NamedKey(key, path.ToUpperInvariant()), path, SnapshotValueKind.ObjectPath));
        if (unresolved) add(new(key, AssetText.Tr("assetcore.unresolvedDependency", "存在未解析的依赖索引"), SnapshotValueKind.Unavailable));
    }

    private static void AddInterfaces(UAsset asset, IEnumerable<SerializedInterfaceReference>? interfaces,
        Action<string, object?> value, Action<SnapshotField> add)
    {
        if (interfaces == null) return;
        foreach (var implemented in interfaces)
        {
            if (Resolve(asset, implemented.Class) is not { Length: > 0 } path)
            {
                add(new("Class.Interfaces", AssetText.Tr("assetcore.unresolvedInterface", "存在未解析的接口类型"), SnapshotValueKind.Unavailable));
                continue;
            }
            var key = NamedKey("Class.Interfaces", path.ToUpperInvariant());
            add(new(key + ".Type", path, SnapshotValueKind.ObjectPath));
            value(key + ".PointerOffset", implemented.PointerOffset);
            value(key + ".ImplementedByBlueprint", implemented.bImplementedByK2);
        }
    }

    private static void AddObjectMetadata(UAsset asset, IEnumerable<ObjectMetaDataEntry>? entries,
        Action<string, object?> value, Action<SnapshotField> add)
    {
        if (entries == null) return;
        foreach (var entry in entries)
        {
            if (Resolve(asset, entry.Import) is not { Length: > 0 } path)
            {
                add(new("Metadata.Objects", AssetText.Tr("assetcore.unresolvedMetadata", "存在未解析的对象元数据引用"), SnapshotValueKind.Unavailable));
                continue;
            }
            AddMap(entry.MetaData, NamedKey("Metadata.Objects", path.ToUpperInvariant()), value);
        }
    }

    private static string? Resolve(UAsset asset, int index)
    {
        try { return AssetInspector.ObjectPath(asset, index); }
        catch (Exception error) when (error is IOException or ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    private static void AddMap<TKey, TValue>(IEnumerable<KeyValuePair<TKey, TValue>>? entries, string key,
        Action<string, object?> value)
    {
        if (entries == null) return;
        var any = false;
        foreach (var (name, item) in entries)
        {
            any = true;
            value(NamedKey(key, name), item);
        }
        if (!any) value(key, AssetText.Tr("assetcore.empty", "空"));
    }

    private static string NamedKey(string prefix, object? name)
    {
        var text = name?.ToString() ?? "∅";
        return prefix + "[" + text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("]", "\\]", StringComparison.Ordinal) + "]";
    }

    private static void AddImportData(string? json, Action<string, object?> value)
    {
        if (string.IsNullOrEmpty(json)) return;
        const string key = "ImportData";
        try
        {
            using var document = JsonDocument.Parse(json);
            AddJson(document.RootElement, key, value);
        }
        catch (JsonException)
        {
            value(key, json);
        }
    }

    private static void AddJson(JsonElement element, string key, Action<string, object?> value)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var properties = element.EnumerateObject();
                if (!properties.MoveNext()) value(key, "{}");
                foreach (var property in element.EnumerateObject())
                    AddJson(property.Value, NamedKey(key, property.Name), value);
                break;
            case JsonValueKind.Array:
                if (element.GetArrayLength() == 0) value(key, "[]");
                var index = 0;
                foreach (var item in element.EnumerateArray())
                    AddJson(item, key + $"[{index++}]", value);
                break;
            default:
                value(key, element.ValueKind == JsonValueKind.String
                    ? JsonSerializer.Serialize(element.GetString()!, AssetDiffReportJsonContext.Default.String)
                    : element.GetRawText());
                break;
        }
    }
}
