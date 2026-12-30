using System.Security.Cryptography;

namespace HeronUAssetDiff.Core;

public enum SnapshotValueKind { Text, ObjectPath, Vector, Quaternion, Euler, Unavailable, Number }

public sealed record SnapshotField(string Key, string Value, SnapshotValueKind Kind = SnapshotValueKind.Text,
    IReadOnlyList<double>? Numbers = null)
{
    public string? OpaqueHash { get; init; }
    public AssetReferenceKind? ReferenceKind { get; init; }
    public AssetReferenceTarget? ReferenceTarget { get; init; }
    internal string? LinkIdentity { get; init; }
    internal bool? BooleanValue { get; init; }

    internal static SnapshotField Opaque(string key, byte[] bytes) =>
        new(key, AssetText.Tr("assetcore.byteCount", "{0:N0} 字节", bytes.Length), SnapshotValueKind.Unavailable)
        {
            OpaqueHash = Convert.ToHexString(SHA256.HashData(bytes)),
        };
}

public sealed record SnapshotObject(string Id, string? ParentId, string Name, string ClassPath, bool PropertiesReadable,
    IReadOnlyList<SnapshotField> Fields)
{
    public BlueprintNode? Blueprint { get; init; }

    public SnapshotField? FindField(string key) => Fields.FirstOrDefault(f => f.Key == key);
}

public sealed record SnapshotActorContext(string Id, string Name, string Label, string? MapPath, IReadOnlyList<string> DataLayers);

public sealed record AssetThumbnail(int Width, int Height, byte[]? CompressedBytes, byte[]? RawBgraBytes);

public sealed record AssetSnapshot(string FilePath, IReadOnlyList<SnapshotObject> Objects, IReadOnlyList<string> Issues)
{
    public bool IsReadable { get; init; } = true;
    public string? PackagePath { get; init; }
    public string? MainClassPath { get; init; }
    public bool IsExternalActor { get; init; }
    public IReadOnlyList<SnapshotActorContext> Actors { get; init; } = [];
    public AttachmentSnapshot? Attachments { get; init; }
    public IReadOnlyList<AssetReferenceEdge> ExternalReferences { get; init; } = [];
    public AssetThumbnail? Thumbnail { get; init; }
}
