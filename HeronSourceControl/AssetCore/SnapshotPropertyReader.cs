using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.Kismet.Bytecode;
using UAssetAPI.PropertyTypes.Objects;
using UAssetAPI.PropertyTypes.Structs;
using UAssetAPI.UnrealTypes;

namespace HeronUAssetDiff.Core;

internal static class SnapshotPropertyReader
{
    private const int MaxDepth = 48;
    private const BindingFlags PublicFields = BindingFlags.Instance | BindingFlags.Public;
    private static readonly ConcurrentDictionary<Type, MemberInfo[]> PayloadMembers = new();
    private static readonly ConcurrentDictionary<Type, FieldInfo[]> CustomPropertyFields = new();
    private static readonly HashSet<string> InternalMembers = new(StringComparer.Ordinal)
        { "Asset", "Reader", "Writer", "Ancestry", "OuterAsset", "SerializationContext" };

    internal static void Add(UAsset asset, PropertyData property, string key, Action<SnapshotField> add, string? ownerClass = null) =>
        Walk(asset, property, key, add, 0, ownerClass);

    internal static void AddValue(UAsset asset, object? value, string key, Action<SnapshotField> add) =>
        Walk(asset, value, key, add, 0);

    private static void Walk(UAsset asset, object? value, string key, Action<SnapshotField> add, int depth, string? ownerClass = null)
    {
        if (depth >= MaxDepth)
        {
            add(new(key, AssetText.Tr("assetcore.nestingLimit", "属性嵌套超过解析上限"), SnapshotValueKind.Unavailable));
            return;
        }

        try
        {
            WalkValue(asset, value, key, add, depth, ownerClass);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        {
            add(new(key, error.GetBaseException().Message, SnapshotValueKind.Unavailable));
        }
    }

    private static void WalkValue(UAsset asset, object? value, string key, Action<SnapshotField> add, int depth, string? ownerClass)
    {
        switch (value)
        {
            case PropertyData property:
                WalkProperty(asset, property, key, add, depth, ownerClass);
                return;
            case null:
                add(new(key, "∅"));
                return;
            case byte[] bytes:
                add(SnapshotField.Opaque(key, bytes));
                return;
            case FPackageIndex reference:
                AddHardPath(asset, key, reference.Index, add);
                return;
            case FSoftObjectPath reference:
                AddSoftPath(key, AssetInspector.SoftObjectPath(reference), add);
                return;
            case FTopLevelAssetPath reference:
                AddSoftPath(key, AssetInspector.SoftObjectPath(new() { AssetPath = reference }), add);
                return;
            case bool flag:
                add(new(key, flag.ToString()) { BooleanValue = flag });
                return;
            case FName or FString or string or char or Enum or Guid or TimeSpan:
                add(new(key, Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""));
                return;
            case DateTime date:
                add(new(key, date.ToString("O", CultureInfo.InvariantCulture)));
                return;
            case float number:
                add(new(key, number.ToString("R", CultureInfo.InvariantCulture), SnapshotValueKind.Number, [number]));
                return;
            case double number:
                add(new(key, number.ToString("R", CultureInfo.InvariantCulture), SnapshotValueKind.Number, [number]));
                return;
            case sbyte or byte or short or ushort or int or uint or long or ulong or decimal:
                add(new(key, Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""));
                return;
            case FVector vector:
                add(Numeric(key, SnapshotValueKind.Vector, vector.X, vector.Y, vector.Z));
                return;
            case FVector2D vector:
                add(Numeric(key, SnapshotValueKind.Vector, vector.X, vector.Y));
                return;
            case FVector2f vector:
                add(Numeric(key, SnapshotValueKind.Vector, vector.X, vector.Y));
                return;
            case FVector3f vector:
                add(Numeric(key, SnapshotValueKind.Vector, vector.X, vector.Y, vector.Z));
                return;
            case FVector4f vector:
                add(Numeric(key, SnapshotValueKind.Vector, vector.X, vector.Y, vector.Z, vector.W));
                return;
            case FVector4 vector:
                add(Numeric(key, SnapshotValueKind.Vector, vector.X, vector.Y, vector.Z, vector.W));
                return;
            case FPlane plane:
                add(Numeric(key, SnapshotValueKind.Vector, plane.X, plane.Y, plane.Z, plane.W));
                return;
            case FQuat quaternion:
                add(Numeric(key, SnapshotValueKind.Quaternion, quaternion.X, quaternion.Y, quaternion.Z, quaternion.W));
                return;
            case FRotator rotation:
                add(Numeric(key, SnapshotValueKind.Euler, rotation.Pitch, rotation.Yaw, rotation.Roll));
                return;
            case FLinearColor color:
                add(Numeric(key, SnapshotValueKind.Vector, color.R, color.G, color.B, color.A));
                return;
            case System.Drawing.Color color:
                add(new(key, $"#{color.R:X2}{color.G:X2}{color.B:X2}{color.A:X2}"));
                return;
            case ITuple tuple:
                for (var index = 0; index < tuple.Length; index++)
                    Walk(asset, tuple[index], At(key, index), add, depth + 1);
                if (tuple.Length == 0) add(new(key, "()"));
                return;
            case IDictionary dictionary:
                WalkDictionary(asset, dictionary, key, add, depth);
                return;
            case IEnumerable sequence:
                WalkSequence(asset, sequence, key, add, depth);
                return;
            default:
                WalkPayload(asset, value, key, add, depth);
                return;
        }
    }

    private static void WalkProperty(UAsset asset, PropertyData property, string key, Action<SnapshotField> add, int depth, string? ownerClass)
    {
        switch (property)
        {
            case UnknownPropertyData or RawStructPropertyData:
                if (property.RawValue is byte[] bytes)
                    Walk(asset, bytes, key, add, depth + 1);
                else
                    add(new(key, AssetText.Tr("assetcore.undecodedProperty", "未解码的属性"), SnapshotValueKind.Unavailable));
                return;
            case BytePropertyData number:
                Walk(asset, number.ByteType == BytePropertyType.FName ? (object?)number.EnumValue : number.Value, key, add, depth + 1);
                break;
            case FloatPropertyData number:
                Walk(asset, number.Value, key, add, depth + 1);
                break;
            case DoublePropertyData number:
                Walk(asset, number.Value, key, add, depth + 1);
                break;
            case SoftObjectPathPropertyData reference:
                var objectPath = AssetInspector.SoftObjectPath(reference.Value);
                AddSoftPath(key, objectPath.Length > 0 ? objectPath : AssetInspector.Canonical(reference.Path?.ToString() ?? ""), add);
                return;
            case AssetObjectPropertyData reference:
                AddSoftPath(key, AssetInspector.Canonical(reference.Value?.ToString() ?? ""), add);
                break;
            case ObjectPropertyData reference:
                AddHardPath(asset, key, reference.Value?.Index ?? 0, add);
                return;
            case StructPropertyData structure:
                WalkStruct(asset, structure, key, add, depth, ownerClass);
                break;
            case MapPropertyData map:
                if (map.Value is { } sectionMap && AssetPropertyKeys.IsMeshSectionMap(ownerClass, key))
                    WalkDictionary(asset, sectionMap, key, add, depth + 1, AssetPropertyKeys.MeshSectionIdentity);
                else
                    Walk(asset, map.Value, key, add, depth + 1);
                if (map.KeysToRemove is { Length: > 0 })
                    WalkSet(asset, map.KeysToRemove, Child(key, "$KeysToRemove"), add, depth);
                return;
            case SetPropertyData set:
                WalkSet(asset, set.Value, key, add, depth);
                if (set.ElementsToRemove is { Length: > 0 })
                    WalkSet(asset, set.ElementsToRemove, Child(key, "$ElementsToRemove"), add, depth);
                return;
            case GameplayTagContainerPropertyData tags:
                WalkSet(asset, tags.Value, key, add, depth);
                return;
            case ArrayPropertyData array:
                WalkArray(asset, array, key, add, depth, ownerClass);
                return;
            default:
                Walk(asset, property.RawValue, key, add, depth + 1);
                break;
        }

        // Some custom structs keep decoded data next to Value, such as Text history or Niagara variables.
        foreach (var field in CustomPropertyFields.GetOrAdd(property.GetType(), GetCustomPropertyFields))
        {
            var memberValue = field.GetValue(property);
            if (memberValue != null)
                Walk(asset, memberValue, Child(key, "$" + field.Name), add, depth + 1);
        }
    }

    private static void WalkStruct(UAsset asset, StructPropertyData structure, string key, Action<SnapshotField> add, int depth, string? ownerClass)
    {
        if (structure.Value is not { Count: > 0 } children)
        {
            add(new(key, structure.Value == null ? "∅" : "{}"));
            return;
        }

        for (var index = 0; index < children.Count; index++)
        {
            var child = children[index];
            var name = child?.Name?.ToString();
            // The scalar backing a native struct often repeats the parent name (Vector, Guid, etc.).
            var childKey = children.Count == 1 && child != null && child is not (StructPropertyData or ArrayPropertyData)
                && StringComparer.Ordinal.Equals(name, structure.Name?.ToString()) ? key
                : name == null ? At(key, index) : Child(key, TaggedName(child!, name));
            Walk(asset, child, childKey, add, depth + 1, ownerClass);
        }
    }

    private static void WalkArray(UAsset asset, ArrayPropertyData array, string key, Action<SnapshotField> add, int depth, string? ownerClass)
    {
        var items = array.Value;
        if (items is not { Length: > 0 })
        {
            add(new(key, items == null ? "∅" : "[]"));
            return;
        }

        var isMeshMaterials = AssetPropertyKeys.IsMeshMaterials(ownerClass, key);
        var identity = isMeshMaterials ? AssetPropertyKeys.MaterialSlotIdentity
            : AssetPropertyKeys.IsMaterialParameters(ownerClass, array.Name?.ToString()) ? AssetPropertyKeys.ParameterIdentity
            : (Func<PropertyData?, string?>?)null;
        var names = identity == null ? [] : items.Select(identity).ToArray();
        var duplicates = names.Where(name => name != null).GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < items.Length; index++)
        {
            var name = names.Length > 0 ? names[index] : null;
            var itemKey = name != null && !duplicates.Contains(name) ? Named(key, name) : At(key, index);
            if (isMeshMaterials && name != null && !duplicates.Contains(name))
                add(new(Child(itemKey, "SlotIndex"), index.ToString(CultureInfo.InvariantCulture)));
            Walk(asset, items[index], itemKey, add, depth + 1, ownerClass);
        }
    }

    private static void WalkSequence(UAsset asset, IEnumerable sequence, string key, Action<SnapshotField> add, int depth)
    {
        var index = 0;
        foreach (var item in sequence)
            Walk(asset, item, At(key, index++), add, depth + 1);
        if (index == 0) add(new(key, "[]"));
    }

    private static void WalkDictionary(UAsset asset, IDictionary dictionary, string key, Action<SnapshotField> add, int depth,
        Func<object?, string?>? keyIdentity = null)
    {
        if (dictionary.Count == 0)
        {
            add(new(key, "{}"));
            return;
        }

        var entries = new List<(string? Name, object? Value)>();
        var enumerator = dictionary.GetEnumerator();
        while (enumerator.MoveNext())
            entries.Add((keyIdentity?.Invoke(enumerator.Key) ?? Identity(asset, enumerator.Key, depth), enumerator.Value));
        var groups = entries.GroupBy(item => item.Name, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal);
        foreach (var group in groups)
        {
            if (group.Key == null || group.Count() > 1)
            {
                add(new(Named(key, group.Key ?? "?"), AssetText.Tr("assetcore.ambiguousKey", "无法唯一确定键"), SnapshotValueKind.Unavailable));
                continue;
            }
            Walk(asset, group.Single().Value, Named(key, group.Key), add, depth + 1);
        }
    }

    private static void WalkSet(UAsset asset, IEnumerable? values, string key, Action<SnapshotField> add, int depth)
    {
        if (values == null)
        {
            add(new(key, "∅"));
            return;
        }

        var count = 0;
        var groups = values.Cast<object?>().Select(item => (Name: Identity(asset, item, depth), Item: item))
            .GroupBy(item => item.Name, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal);
        foreach (var group in groups)
        {
            count++;
            if (group.Key == null || group.Count() > 1)
                add(new(Named(key, group.Key ?? "?"), AssetText.Tr("assetcore.ambiguousElement", "无法唯一确定元素"), SnapshotValueKind.Unavailable));
            else
                Walk(asset, group.Single().Item, Named(key, group.Key), add, depth + 1);
        }
        if (count == 0) add(new(key, "[]"));
    }

    private static string? Identity(UAsset asset, object? value, int depth)
    {
        var fields = new List<SnapshotField>();
        Walk(asset, value, "", fields.Add, depth + 1);
        if (fields.Count == 0 || fields.Any(field => field.Kind == SnapshotValueKind.Unavailable)) return null;
        return string.Join(", ", fields.OrderBy(field => field.Key, StringComparer.Ordinal).Select(field =>
        {
            var identity = field.Kind == SnapshotValueKind.ObjectPath ? field.Value.ToUpperInvariant() : field.Value;
            return field.Key.Length == 0 ? identity : field.Key + "=" + identity;
        }));
    }

    private static void WalkPayload(UAsset asset, object value, string key, Action<SnapshotField> add, int depth)
    {
        var type = value.GetType();
        if (!IsPayload(type))
        {
            add(new(key, AssetText.Tr("assetcore.unsupportedType", "未覆盖类型 {0}", type.Name), SnapshotValueKind.Unavailable));
            return;
        }

        var members = PayloadMembers.GetOrAdd(type, GetPayloadMembers);
        if (members.Length == 0)
        {
            add(new(key, AssetText.Tr("assetcore.unsupportedType", "未覆盖类型 {0}", type.Name), SnapshotValueKind.Unavailable));
            return;
        }
        foreach (var member in members)
        {
            var memberKey = Child(key, member.Name);
            try
            {
                var nested = member is FieldInfo field ? field.GetValue(value) : ((PropertyInfo)member).GetValue(value);
                Walk(asset, nested, memberKey, add, depth + 1);
            }
            catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
            {
                add(new(memberKey, error.GetBaseException().Message, SnapshotValueKind.Unavailable));
            }
        }
    }

    private static bool IsPayload(Type type) =>
        type.Assembly == typeof(UAsset).Assembly && !typeof(Export).IsAssignableFrom(type)
        && type.Namespace is { } scope
        && (scope.StartsWith("UAssetAPI.UnrealTypes", StringComparison.Ordinal)
            || scope.StartsWith("UAssetAPI.PropertyTypes", StringComparison.Ordinal)
            || scope.StartsWith("UAssetAPI.FieldTypes", StringComparison.Ordinal)
            || scope.StartsWith("UAssetAPI.Kismet", StringComparison.Ordinal)
            || scope.StartsWith("UAssetAPI.ExportTypes", StringComparison.Ordinal));

    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification =
        "IsPayload permits only UAssetAPI types, and the Native AOT product preserves the entire UAssetAPI assembly.")]
    private static MemberInfo[] GetPayloadMembers(Type type)
    {
        var members = type.GetFields(PublicFields).Cast<MemberInfo>()
            .Concat(type.GetProperties(PublicFields).Where(property => property.GetMethod?.IsPublic == true && property.GetIndexParameters().Length == 0))
            .Where(member => !InternalMembers.Contains(member.Name))
            .DistinctBy(member => member.Name, StringComparer.Ordinal).ToArray();

        // KismetExpression<T>.Value exposes the base RawValue field. Other payload members can store independent data.
        var hasTypedKismetValue = members.Any(member => member is PropertyInfo
            { Name: nameof(KismetExpression<object>.Value), DeclaringType: { IsGenericType: true } owner }
            && owner.GetGenericTypeDefinition() == typeof(KismetExpression<>));
        return members.Where(member => !hasTypedKismetValue || member.Name != nameof(KismetExpression.RawValue)
            || member.DeclaringType != typeof(KismetExpression))
            .OrderBy(member => member.Name, StringComparer.Ordinal).ToArray();
    }

    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification =
        "The Native AOT vendor registers property types only from the fully rooted UAssetAPI assembly.")]
    private static FieldInfo[] GetCustomPropertyFields(Type type)
    {
        var fields = new List<FieldInfo>();
        while (type != typeof(PropertyData) && type != typeof(StructPropertyData)
            && type.IsAssignableTo(typeof(PropertyData)))
        {
            fields.AddRange(type.GetFields(PublicFields | BindingFlags.DeclaredOnly).Where(field =>
                !InternalMembers.Contains(field.Name) && field.Name is not "Value" and not "EnumValue" and not "ByteType"));
            type = type.BaseType!;
        }
        return fields.DistinctBy(field => field.Name, StringComparer.Ordinal)
            .OrderBy(field => field.Name, StringComparer.Ordinal).ToArray();
    }

    private static string Child(string key, string name) => key.Length == 0 ? name : key + "." + name;
    private static string At(string key, int index) => key + "[" + index.ToString(CultureInfo.InvariantCulture) + "]";
    private static string Named(string key, string name) => key + "[" + name.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("]", "\\]", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal) + "]";
    private static string TaggedName(PropertyData property, string name) =>
        property.ArrayIndex == 0 ? name : At(name, property.ArrayIndex);

    private static void AddHardPath(UAsset asset, string key, int index, Action<SnapshotField> add)
    {
        var path = AssetInspector.ObjectPath(asset, index);
        AddPath(key, path, AssetReferenceKind.Hard, ExternalAssetReferences.HardTarget(asset, index, path), add);
    }

    private static void AddSoftPath(string key, string path, Action<SnapshotField> add) =>
        AddPath(key, path, AssetReferenceKind.Soft, ExternalAssetReferences.PathTarget(path), add);

    private static void AddPath(string key, string path, AssetReferenceKind kind, AssetReferenceTarget? target, Action<SnapshotField> add) =>
        add(new(key, path.Length > 0 ? path : "∅", SnapshotValueKind.ObjectPath)
        {
            ReferenceKind = kind,
            ReferenceTarget = target,
        });

    private static SnapshotField Numeric(string key, SnapshotValueKind kind, params double[] values) =>
        new(key, "(" + string.Join(", ", values.Select(value => value.ToString("R", CultureInfo.InvariantCulture))) + ")",
            kind, values);
}
