using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using SkiaSharp;
using System.Runtime.CompilerServices;

namespace OpenMind.MindView.Controls;

internal static class TopicPictures
{
    private static readonly string[] Extensions = [".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp"];
    private static readonly ConditionalWeakTable<string, Bitmap> Previews = new();

    public static IReadOnlyList<string> FilePickerPatterns { get; } = Extensions.Select(ext => "*" + ext).ToArray();

    public static bool IsSupportedFileName(string name) =>
        Extensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase);

    public static PictureAsset Import(Stream stream)
    {
        using var buffer = new MemoryStream();
        var block = new byte[81920];
        int count;
        while ((count = stream.Read(block)) > 0)
        {
            if (buffer.Length + count > PictureAsset.Limit) throw new InvalidDataException(Tr("image.tooLarge"));
            buffer.Write(block, 0, count);
        }
        return Import(buffer.ToArray());
    }

    public static PictureAsset Import(byte[] bytes)
    {
        if (bytes.Length > PictureAsset.Limit) throw new InvalidDataException(Tr("image.tooLarge"));
        using var stream = new MemoryStream(bytes, writable: false);
        using var codec = SKCodec.Create(stream) ?? throw new InvalidDataException(Tr("image.unrecognized"));
        var extension = codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Png => "png", SKEncodedImageFormat.Jpeg => "jpg",
            SKEncodedImageFormat.Webp => "webp", SKEncodedImageFormat.Gif => "gif",
            SKEncodedImageFormat.Bmp => "bmp", _ => null
        };
        var preview = MakePreview(codec);
        return extension == null ? new PictureAsset(Convert.FromBase64String(preview), "png", preview)
            : new PictureAsset(bytes, extension, preview);
    }

    private static string MakePreview(SKCodec codec)
    {
        var width = codec.Info.Width;
        var height = codec.Info.Height;
        if (width < 1 || height < 1 || (long)width * height > 50_000_000)
            throw new InvalidDataException(Tr("image.tooManyPixels"));

        var origin = codec.EncodedOrigin;
        var transpose = (int)origin >= (int)SKEncodedOrigin.LeftTop;
        var scale = Math.Min(1d, Math.Min(TopicStyle.MaxPictureWidth / (double)(transpose ? height : width),
            TopicStyle.MaxPictureHeight / (double)(transpose ? width : height)));
        var requested = codec.GetScaledDimensions((float)scale);
        var info = new SKImageInfo(requested.Width, requested.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var source = SKBitmap.Decode(codec, info) ?? throw new InvalidDataException(Tr("image.unreadable"));
        var w = Math.Max(1, (int)Math.Round(width * scale));
        var h = Math.Max(1, (int)Math.Round(height * scale));
        using var result = new SKBitmap(transpose ? h : w, transpose ? w : h);
        using (var canvas = new SKCanvas(result))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.Translate(result.Width / 2f, result.Height / 2f);
            switch (origin)
            {
                case SKEncodedOrigin.TopRight: canvas.Scale(-1, 1); break;
                case SKEncodedOrigin.BottomRight: canvas.RotateDegrees(180); break;
                case SKEncodedOrigin.BottomLeft: canvas.Scale(1, -1); break;
                case SKEncodedOrigin.LeftTop: canvas.RotateDegrees(90); canvas.Scale(1, -1); break;
                case SKEncodedOrigin.RightTop: canvas.RotateDegrees(90); break;
                case SKEncodedOrigin.RightBottom: canvas.RotateDegrees(90); canvas.Scale(-1, 1); break;
                case SKEncodedOrigin.LeftBottom: canvas.RotateDegrees(-90); break;
            }
            using var image = SKImage.FromBitmap(source);
            canvas.DrawImage(image, new SKRect(-w / 2f, -h / 2f, w / 2f, h / 2f),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        }
        using var encoded = result.Encode(SKEncodedImageFormat.Png, 100);
        return Convert.ToBase64String(encoded.AsSpan());
    }

    public static Image? Preview(string data, OpenMind.Formats.XMind.TopicVisual? visual = null)
    {
        if (data.Length is 0 or > TopicStyle.MaxPictureLength) return null;
        try
        {
            var bitmap = Previews.GetValue(data, value =>
            {
                var bytes = Convert.FromBase64String(value);
                if (!TopicStyle.IsPicture(bytes)) throw new InvalidDataException();
                using var stream = new MemoryStream(bytes, writable: false);
                return new Bitmap(stream);
            });
            var size = bitmap.PixelSize;
            var width = Math.Clamp(visual?.ImageWidth ?? 200, 1, 220);
            var height = Math.Clamp(visual?.ImageHeight ?? 108, 1, 260);
            var scale = Math.Min(1d, Math.Min(width / size.Width, height / size.Height));
            return new Image
            {
                Source = bitmap, Stretch = Stretch.Uniform, IsHitTestVisible = false,
                Width = size.Width * scale, Height = size.Height * scale,
                HorizontalAlignment = HorizontalAlignment.Center
            };
        }
        catch (Exception e) when (e is FormatException or InvalidDataException or ArgumentException or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}
