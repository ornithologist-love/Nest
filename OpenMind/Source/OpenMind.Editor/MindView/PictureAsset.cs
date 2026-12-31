using System.Security.Cryptography;

namespace OpenMind.MindView;

// Multiple nodes and history entries share one immutable attachment. The preview is used only for display and text formats.
internal sealed class PictureAsset
{
    public const int Limit = 32 << 20;
    public string Path { get; }
    public string Preview { get; }
    public ReadOnlyMemory<byte> Bytes { get; }

    internal PictureAsset(byte[] bytes, string extension, string preview)
    {
        Bytes = bytes;
        Preview = preview;
        Path = $"resources/{Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()}.{extension}";
    }

    public static PictureAsset For(TopicStyle style)
    {
        if (style.Asset is { } asset && asset.Preview == style.Picture) return asset;
        var preview = style.Picture ?? throw new InvalidDataException(Tr("error.missingPicture"));
        var bytes = Convert.FromBase64String(preview);
        if (!TopicStyle.IsPicture(bytes)) throw new InvalidDataException(Tr("error.invalidPicture"));
        return new PictureAsset(bytes, "png", preview);
    }
}
