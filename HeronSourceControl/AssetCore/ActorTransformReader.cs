namespace HeronUAssetDiff.Core;

internal static class ActorTransformReader
{
    // Unreal writes FGuid as four little-endian uint32s, in A/B/C/D order.
    private static readonly (uint, uint, uint, uint) FortniteSeason = (0x5B4C06B7, 0x24634AF8, 0x805BBF70, 0xCDF5D0DD);
    private static readonly (uint, uint, uint, uint) FortniteMain = (0x601D1886, 0xAC644F84, 0xAA16D3DE, 0x0DEAC7D6);
    private static readonly (uint, uint, uint, uint) Ue5Main = (0x697DD581, 0xE64F41AB, 0xAA4A51EC, 0xBEB7B628);
    private const int SerializeActorTransform = 11;
    private const int SerializeClassDescriptors = 88;
    private const int SerializeTopLevelClassPaths = 88;

    public static ActorTransform? Read(string metadata)
    {
        try
        {
            using var stream = new MemoryStream(Convert.FromBase64String(metadata), writable: false);
            using var reader = new BinaryReader(stream);

            // FCustomVersionContainer uses the Optimized format: count, then (FGuid, int32) entries.
            var count = reader.ReadInt32();
            if (count < 0 || count > (stream.Length - stream.Position) / 20) return null;
            var versions = new Dictionary<(uint, uint, uint, uint), int>();
            for (var i = 0; i < count; i++)
            {
                var id = (reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32());
                if (!versions.TryAdd(id, reader.ReadInt32())) return null;
            }

            var season = versions.GetValueOrDefault(FortniteSeason, -1);
            if (season < SerializeActorTransform) return null;

            // FActorDescArchive::Init writes a four-byte default flag and the class names.
            if (versions.GetValueOrDefault(FortniteMain, -1) >= SerializeClassDescriptors && reader.ReadInt32() != 0)
                return null;
            // Every descriptor version with transforms also stores both native and base class names.
            var classNameCount = versions.GetValueOrDefault(Ue5Main, -1) >= SerializeTopLevelClassPaths ? 4 : 2;
            for (var i = 0; i < classNameCount; i++)
            {
                // FMemoryArchive serializes FNames as FStrings. Negative lengths count UTF-16 code units.
                long length = reader.ReadInt32();
                stream.Position += length < 0 ? -length * 2 : length;
                if (stream.Position > stream.Length) return null;
            }

            // Non-default descriptors write ActorGuid, then FTransform as quaternion, translation and scale.
            // The descriptor's UE5 memory archive uses doubles independently of the enclosing package version.
            const int transformBytes = 10 * sizeof(double);
            if (stream.Length - stream.Position < 16 + transformBytes) return null;
            stream.Position += 16;
            var rotation = new TransformQuaternion(reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble());
            var translation = new TransformVector(reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble());
            var scale = new TransformVector(reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble());
            if (!double.IsFinite(rotation.X) || !double.IsFinite(rotation.Y) || !double.IsFinite(rotation.Z) || !double.IsFinite(rotation.W)
                || !IsFinite(translation) || !IsFinite(scale))
                return null;
            return new ActorTransform(translation, rotation, scale);
        }
        catch (Exception ex) when (ex is FormatException or EndOfStreamException)
        {
            return null;
        }
    }

    private static bool IsFinite(TransformVector value) =>
        double.IsFinite(value.X) && double.IsFinite(value.Y) && double.IsFinite(value.Z);
}
