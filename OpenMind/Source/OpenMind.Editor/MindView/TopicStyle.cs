using System.Buffers.Binary;

namespace OpenMind.MindView;

// Numeric IDs are written to the file. 0 always means the default appearance.
public enum MapPalette { Rainbow, Ocean, Forest, Sunset, Monochrome, Pastel, Indigo, Clay }
public enum BranchLine { Curve, Straight, Elbow, Dashed, RoundedElbow, RoundedFold }
public enum TopicShape { Auto, Rounded, Rectangle, Capsule, Solid, Underline, Plain, Circle, Diamond, Hexagon }
public enum TopicTone { Auto, Red, Orange, Gold, Green, Teal, Blue, Purple, Pink, Gray }

public readonly record struct TopicStyle(
    TopicShape Shape = default,
    TopicTone Tone = default,
    string? Emoji = null,
    string? Badge = null,
    string? Picture = null, OpenMind.Formats.XMind.TopicVisual? Visual = null)
{
    internal PictureAsset? Asset { get; init; }
    internal TopicStyle WithPicture(PictureAsset? asset) => this with { Picture = asset?.Preview, Asset = asset };

    public const int MaxBadgeLength = 12;
    public const int MaxPictureLength = 1_500_000;
    internal const int MaxPictureBytes = MaxPictureLength / 4 * 3;
    internal const int MaxPictureWidth = 600;
    internal const int MaxPictureHeight = 420;

    internal static bool IsPicture(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> png = [137, 80, 78, 71, 13, 10, 26, 10];
        return bytes.Length is >= 45 and <= MaxPictureBytes
            && bytes.StartsWith(png) && bytes[12..16].SequenceEqual("IHDR"u8)
            && BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]) is > 0 and <= MaxPictureWidth
            && BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]) is > 0 and <= MaxPictureHeight
            && bytes[^8..^4].SequenceEqual("IEND"u8);
    }

    public bool IsValid => Enum.IsDefined(Shape) && Enum.IsDefined(Tone)
        && Emoji is not { Length: > 32 } && Badge is not { Length: > MaxBadgeLength }
        && Picture is not { Length: > MaxPictureLength };
}
