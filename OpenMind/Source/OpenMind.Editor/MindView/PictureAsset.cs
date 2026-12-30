using System.Security.Cryptography;

namespace OpenMind.MindView;

// 一个不可变的附件由多个节点和历史记录共享，预览只供显示及文本格式使用。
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
