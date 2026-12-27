using System.Buffers.Binary;
using System.Text;
using UAssetAPI;
using UAssetAPI.CustomVersions;
using UAssetAPI.UnrealTypes;

namespace HeronUAssetDiff.Core;

public sealed record BlueprintLink(string ObjectId, Guid PinId);

public sealed record BlueprintPin(Guid Id, string Key, string Name, string Label, bool IsOutput, string Category,
    string Type, string Default, string ToolTip, bool Hidden, bool Orphaned, IReadOnlyList<BlueprintLink> Links);

public sealed record BlueprintNode(IReadOnlyList<BlueprintPin> Pins, bool PinsReadable)
{
    internal int BytesRead { get; init; }
}

// UEdGraphNode serializes its owning pin array after the tagged properties. References
// are (node package index, PinId), never indices into either node's pin array.
internal sealed class BlueprintPins
{
    private static readonly Guid MainStream = new("697dd581-41ab-e64f-ec51-4aaa28b6b7be");
    private const int EdGraphPinSourceIndex = 50;
    private readonly UAsset asset;
    private readonly IReadOnlyDictionary<int, string> ids;
    private readonly byte[] data;
    private readonly bool sourceIndex;
    private readonly bool floatPrecision;
    private readonly List<SnapshotField> fields = [];
    private int offset;

    private BlueprintPins(UAsset asset, IReadOnlyDictionary<int, string> ids, byte[] data, bool sourceIndex)
    {
        this.asset = asset;
        this.ids = ids;
        this.data = data;
        this.sourceIndex = sourceIndex;
        floatPrecision = asset.GetCustomVersion<FUE5ReleaseStreamObjectVersion>() >=
            FUE5ReleaseStreamObjectVersion.SerializeFloatPinDefaultValuesAsSinglePrecision;
    }

    internal static BlueprintNode Read(UAsset asset, int owner, IReadOnlyDictionary<int, string> ids, byte[]? data,
        Action<SnapshotField> add, CancellationToken token)
    {
        if (data is not { Length: >= 4 }) return new([], false);
        int version = asset.GetCustomVersion(MainStream);
        // Some versionless packages have no main stream entry. Only accept a layout
        // when all pin headers, duplicated identities, names and references validate.
        return TryRead(version >= EdGraphPinSourceIndex) ?? (version < 0 ? TryRead(true) : null) ?? new([], false);

        BlueprintNode? TryRead(bool sourceIndex)
        {
            var reader = new BlueprintPins(asset, ids, data, sourceIndex);
            BlueprintPin[] pins;
            try
            {
                pins = reader.ReadPins(owner, token);
            }
            catch (InvalidDataException)
            {
                return null;
            }
            foreach (var field in reader.fields) add(field);
            return new(pins, true) { BytesRead = reader.offset };
        }
    }

    private BlueprintPin[] ReadPins(int owner, CancellationToken token)
    {
        var count = Count();
        var pins = new List<BlueprintPin>();
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        var seen = new HashSet<Guid>();
        for (int i = 0; i < count; ++i)
        {
            token.ThrowIfCancellationRequested();
            if (Bool()) continue;
            Check(Int() == owner);
            var id = ReadGuid();
            Check(id != Guid.Empty && seen.Add(id) && Int() == owner && ReadGuid() == id);
            string name = Name();
            string label = Text();
            int source = sourceIndex ? Int() : -1;
            string tip = StringValue();
            int direction = Byte();
            Check(direction <= 1);
            string key = (direction == 0 ? "Pins.In." : "Pins.Out.") + name;
            int occurrence = occurrences[key] = occurrences.GetValueOrDefault(key) + 1;
            if (occurrence > 1) key += $"[{occurrence}]";
            string type = PinType(key, out string category);
            string value = StringValue();
            string autoValue = StringValue();
            string defaultObject = ObjectPath(key + ".DefaultObject");
            string defaultText = Text();
            var links = References();
            SkipReferences(); // subpins
            Reference(); // parent
            Reference(); // reference pass-through
            var persistent = ReadGuid();
            int flags = Int();
            bool hidden = (flags & 1) != 0, orphaned = (flags & 32) != 0;
            fields.Add(new(key + ".Type", type));
            if (label.Length > 0) fields.Add(new("Export." + key + ".Label", label));
            if (tip.Length > 0) fields.Add(new("Export." + key + ".Tooltip", tip));
            if (source >= 0) fields.Add(new("Export." + key + ".SourceIndex", source.ToString()));
            if (persistent != Guid.Empty) fields.Add(new("Export." + key + ".PersistentGuid", persistent.ToString("D")));
            if (flags != 0) fields.Add(new("Export." + key + ".Flags", $"0x{flags:X}"));
            if (value.Length > 0) fields.Add(new(key + ".Default", value));
            if (autoValue.Length > 0) fields.Add(new(key + ".AutogeneratedDefault", autoValue));
            if (defaultText.Length > 0) fields.Add(new(key + ".DefaultText", defaultText));
            if (orphaned) fields.Add(new(key + ".Orphaned", "true"));
            string display = defaultObject.Length > 0 ? defaultObject : defaultText.Length > 0 ? defaultText : value;
            pins.Add(new(id, key, name, label.Length > 0 ? label : name, direction == 1, category, type,
                display, tip, hidden, orphaned, links));
        }
        return pins.ToArray();
    }

    private string PinType(string key, out string category)
    {
        string type = Atom(key, out category);
        int container = Byte();
        Check(container <= 3);
        if (container == 3)
        {
            string terminal = Atom(key + ".Value", out _);
            if (Bool()) terminal = "const " + terminal;
            if (Bool()) terminal = "weak " + terminal;
            if (Bool()) terminal = "TObjectPtr<" + terminal + ">";
            type = $"Map<{type}, {terminal}>";
        }
        else if (container == 2) type = $"Set<{type}>";
        else if (container == 1) type += "[]";

        bool byRef = Bool(), weak = Bool();
        ObjectPath(key + ".MemberParent");
        string member = Name();
        var memberGuid = ReadGuid();
        if (memberGuid != Guid.Empty) fields.Add(new(key + ".MemberGuid", memberGuid.ToString("D")));
        if (member != "None") type += "." + member;
        if (Bool()) type = "const " + type;
        if (Bool()) type = $"TObjectPtr<{type}>";
        if (floatPrecision && Bool()) type += " (float32)";
        if (weak) type = "weak " + type;
        return byRef ? type + "&" : type;
    }

    private string Atom(string key, out string category)
    {
        category = Name();
        string sub = Name();
        string path = ObjectPath(key + ".TypeObject");
        return category + (sub is "" or "None" ? "" : ":" + sub)
            + (path.Length == 0 ? "" : " " + path[(path.LastIndexOf('.') + 1)..]);
    }

    private string ObjectPath(string key)
    {
        int index = Int();
        if (index == 0) return "";
        Check(index < 0 ? index >= -(asset.Imports?.Count ?? 0) : ids.ContainsKey(index));
        SnapshotPropertyReader.AddValue(asset, new FPackageIndex(index), key, fields.Add);
        return AssetInspector.ObjectPath(asset, index);
    }

    private List<BlueprintLink> References()
    {
        var result = new List<BlueprintLink>();
        for (int i = Count(); i > 0; --i)
            if (Reference() is { } link) result.Add(link);
        return result;
    }

    private void SkipReferences()
    {
        for (int i = Count(); i > 0; --i) Reference();
    }

    private BlueprintLink? Reference()
    {
        if (Bool()) return null;
        int index = Int();
        var id = ReadGuid();
        if (index == 0) return null;
        if (!ids.TryGetValue(index, out var node)) throw new InvalidDataException();
        return new(node, id);
    }

    private string Name()
    {
        int index = Int(), number = Int();
        var names = asset.GetNameMapIndexList();
        Check((uint)index < (uint)names.Count && number >= 0);
        string name = names[index].ToString();
        return number > 0 ? $"{name}_{number - 1}" : name;
    }

    private string Text()
    {
        Int(); // ETextFlag
        switch (Byte())
        {
            case 255: return Bool() ? StringValue() : ""; // None / culture-invariant
            case 0: StringValue(); StringValue(); return StringValue(); // namespace, key, source
            case 11: return Name() + ":" + StringValue(); // string table
            default: throw new InvalidDataException();
        }
    }

    private string StringValue()
    {
        int length = Int();
        if (length == 0) return "";
        Check(length is >= -1048576 and <= 1048576);
        var bytes = Take(length < 0 ? -2 * length : length);
        Check(bytes[^1] == 0);
        if (length > 0) return Encoding.Latin1.GetString(bytes[..^1]);
        Check(bytes[^2] == 0);
        return Encoding.Unicode.GetString(bytes[..^2]);
    }

    private int Count()
    {
        int count = Int();
        Check(count is >= 0 and <= 65536 && count <= (data.Length - offset) / 4);
        return count;
    }

    private static void Check(bool valid)
    {
        if (!valid) throw new InvalidDataException();
    }

    private bool Bool() => Int() switch { 0 => false, 1 => true, _ => throw new InvalidDataException() };
    private int Int() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
    private Guid ReadGuid() => new(Take(16));
    private byte Byte() => Take(1)[0];

    private ReadOnlySpan<byte> Take(int size)
    {
        Check(size <= data.Length - offset);
        int start = offset;
        offset += size;
        return data.AsSpan(start, size);
    }
}
