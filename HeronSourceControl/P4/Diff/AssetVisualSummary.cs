using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using HeronUAssetDiff.Core;

namespace HeronUAssetDiff;

internal sealed record VisualFact(string Label, string Value, string? Tooltip = null, Color? LeftSwatch = null, Color? RightSwatch = null);

internal sealed record VisualPreviewData(
    Bitmap? LeftThumbnail,
    Bitmap? RightThumbnail,
    string? SectionTitle,
    IReadOnlyList<VisualFact> Facts,
    bool SingleSideAdded,
    bool SingleSideRemoved)
{
    public bool HasAny => LeftThumbnail != null || RightThumbnail != null || Facts.Count > 0;
    public string? LeftThumbnailCaption => Caption(LeftThumbnail, SingleSideRemoved ? Tr("diff.beforeDelete") : Tr("diff.oldRevision"));
    public string? RightThumbnailCaption => Caption(RightThumbnail, SingleSideAdded ? Tr("diff.added") : Tr("diff.newRevision"));
    public string? ThumbnailCaption => RightThumbnailCaption ?? LeftThumbnailCaption;

    private static string? Caption(Bitmap? bitmap, string side) => bitmap == null
        ? null : $"{side} · {bitmap.PixelSize.Width} × {bitmap.PixelSize.Height}";
}

internal static class AssetVisualSummary
{
    public static VisualPreviewData? Build(AssetSnapshot? left, AssetSnapshot? right, AssetDiffResult? result,
        bool leftMissing, bool rightMissing)
    {
        if (result == null) return null;
        var facts = new List<VisualFact>();
        string? title = null;
        var mainClass = right?.MainClassPath ?? left?.MainClassPath;
        var primaryId = "asset:" + mainClass;
        var sameClass = left?.MainClassPath == null || right?.MainClassPath == null ||
            StringComparer.OrdinalIgnoreCase.Equals(left.MainClassPath, right.MainClassPath);
        var primary = sameClass && mainClass != null ? result.Objects.FirstOrDefault(item =>
            item.Importance == DiffImportance.Business && StringComparer.OrdinalIgnoreCase.Equals(item.Id, primaryId) &&
            StringComparer.OrdinalIgnoreCase.Equals(item.ClassPath, mainClass)) : null;
        var previous = primary == null ? null : left?.Objects.FirstOrDefault(item => StringComparer.OrdinalIgnoreCase.Equals(item.Id, primaryId));
        var current = primary == null ? null : right?.Objects.FirstOrDefault(item => StringComparer.OrdinalIgnoreCase.Equals(item.Id, primaryId));

        if (primary != null && mainClass is "/Script/Engine.MaterialInstance" or "/Script/Engine.MaterialInstanceConstant"
            or "/Script/Engine.MaterialInstanceDynamic")
        {
            title = Tr("diff.materialInstancePreview");
            CollectMaterialInstanceFacts(primary, previous, current, facts, leftMissing, rightMissing);
        }
        else if (primary != null && mainClass is "/Script/Engine.Texture2D" or "/Script/Engine.Texture2DArray"
            or "/Script/Engine.TextureCube" or "/Script/Engine.TextureCubeArray" or "/Script/Engine.TextureLightProfile"
            or "/Script/Engine.VolumeTexture")
        {
            title = Tr("diff.texturePreview");
            CollectTextureFacts(primary, previous, current, TextureRegistry(left, previous), TextureRegistry(right, current),
                facts, leftMissing, rightMissing);
        }

        var leftThumb = leftMissing ? null : DecodeThumbnail(left?.Thumbnail);
        var rightThumb = rightMissing ? null : DecodeThumbnail(right?.Thumbnail);
        var data = new VisualPreviewData(leftThumb, rightThumb, title, facts, leftMissing, rightMissing);
        return data.HasAny ? data : null;
    }

    private static void CollectMaterialInstanceFacts(ObjectComparison primary, SnapshotObject? previous, SnapshotObject? current,
        List<VisualFact> facts, bool leftMissing, bool rightMissing)
    {
        var fields = primary.Fields;
        var parent = fields.FirstOrDefault(f => f.Key == "Parent");
        if (parent != null)
            facts.Add(new(Tr("diff.parentMaterial"), FormatAssetPair(parent, leftMissing, rightMissing), PairTip(parent.Left, parent.Right)));

        AddOverride(Tr("diff.blendMode"), "BlendMode", ShortEnum);
        AddOverride(Tr("diff.opacityClip"), "OpacityMaskClipValue");
        AddOverride(Tr("diff.twoSided"), "TwoSided", FormatBool);

        foreach (var tex in fields.Where(f => f.Key.StartsWith("TextureParameterValues[", StringComparison.Ordinal)
                                              && f.Key.EndsWith("].ParameterValue", StringComparison.Ordinal)))
        {
            var param = ExtractBracketKey(tex.Key, "TextureParameterValues[");
            if (!string.IsNullOrEmpty(param))
                facts.Add(new(Tr("diff.textureParam", param), FormatAssetPair(tex, leftMissing, rightMissing), PairTip(tex.Left, tex.Right)));
        }

        foreach (var vec in fields.Where(f => f.Key.StartsWith("VectorParameterValues[", StringComparison.Ordinal)
                                              && f.Key.EndsWith("].ParameterValue", StringComparison.Ordinal)))
        {
            var param = ExtractBracketKey(vec.Key, "VectorParameterValues[");
            if (string.IsNullOrEmpty(param)) continue;
            var leftColor = ParseLinearColor(vec.Left);
            var rightColor = ParseLinearColor(vec.Right);
            facts.Add(new(Tr("diff.colorParam", param), FormatSimplePair(vec, leftMissing, rightMissing),
                PairTip(vec.Left, vec.Right), leftColor, rightColor));
        }

        foreach (var scalar in fields.Where(f => f.Key.StartsWith("ScalarParameterValues[", StringComparison.Ordinal)
                                                 && f.Key.EndsWith("].ParameterValue", StringComparison.Ordinal)).Take(6))
        {
            var param = ExtractBracketKey(scalar.Key, "ScalarParameterValues[");
            if (!string.IsNullOrEmpty(param))
                facts.Add(new(Tr("diff.scalarParam", param), FormatSimplePair(scalar, leftMissing, rightMissing)));
        }

        void AddOverride(string label, string name, Func<string, string>? formatter = null)
        {
            var value = fields.FirstOrDefault(field => field.Key == "BasePropertyOverrides." + name);
            var flag = fields.FirstOrDefault(field => field.Key == "BasePropertyOverrides.bOverride_" + name);
            if (value == null && flag == null) return;

            var left = EffectiveOverride(previous, flag?.Left, value?.DisplayLeft ?? value?.Left, formatter);
            var right = EffectiveOverride(current, flag?.Right, value?.DisplayRight ?? value?.Right, formatter);
            facts.Add(new(label, FormatPair(left, right, leftMissing, rightMissing)));
        }
    }

    private static string EffectiveOverride(SnapshotObject? owner, string? flag, string? value, Func<string, string>? formatter)
    {
        if (ReadBool(flag) == true)
            return value == null ? Tr("diff.overriddenUnresolved") : Tr("diff.overrideValue", (formatter?.Invoke(value) ?? value));
        if (ReadBool(flag) == false || flag == null && owner is { PropertiesReadable: true } &&
            !owner.Fields.Any(field => field.Key == "BasePropertyOverrides" && field.Kind == SnapshotValueKind.Unavailable))
            return Tr("diff.inheritParent");
        return "—";
    }

    private static void CollectTextureFacts(ObjectComparison primary, SnapshotObject? previous, SnapshotObject? current,
        IReadOnlyDictionary<string, string> leftRegistry, IReadOnlyDictionary<string, string> rightRegistry,
        List<VisualFact> facts, bool leftMissing, bool rightMissing)
    {
        AddField(Tr("diff.importedSize"), null, "Dimensions");
        AddField(Tr("diff.pixelFormat"), null, "Format");
        AddField(Tr("diff.sourceFormat"), null, "SourceFormat");
        AddField(Tr("diff.compression"), "CompressionSettings", "CompressionSettings", ShortEnum);
        AddField(Tr("diff.textureGroup"), "LODGroup", "LODGroup", ShortEnum);
        AddField("sRGB", "SRGB", "SRGB", FormatBool);
        AddField(Tr("diff.mipPolicy"), "MipGenSettings", "MipGenSettings", ShortEnum);
        AddField(Tr("diff.maxSize"), "MaxTextureSize", "MaxTextureSize");
        AddField("LODBias", "LODBias", "LODBias");

        void AddField(string label, string? key, string tag, Func<string, string>? formatter = null)
        {
            var field = key == null ? null : primary.Fields.FirstOrDefault(f => f.Key == key);
            var left = ReliableValue(previous, key, field?.DisplayLeft ?? field?.Left) ?? leftRegistry.GetValueOrDefault(tag);
            var right = ReliableValue(current, key, field?.DisplayRight ?? field?.Right) ?? rightRegistry.GetValueOrDefault(tag);
            if (left == null && right == null) return;
            facts.Add(new(label, FormatPair(Apply(left, formatter), Apply(right, formatter), leftMissing, rightMissing), PairTip(left, right)));
        }

        static string? ReliableValue(SnapshotObject? owner, string? key, string? value) =>
            value != null && owner?.Fields.Any(field => field.Key == key && field.Kind != SnapshotValueKind.Unavailable) == true
                ? value : null;
    }

    private static IReadOnlyDictionary<string, string> TextureRegistry(AssetSnapshot? snapshot, SnapshotObject? primary)
    {
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (snapshot == null || primary == null || snapshot.Objects.FirstOrDefault(item => item.Id == "package:registry") is not { } registry)
            return tags;

        var path = primary.Fields.FirstOrDefault(field => field.Key == "Object.Path")?.Value;
        var candidates = new[] { primary.Name, path, snapshot.PackagePath == null ? null : snapshot.PackagePath + "." + primary.Name }
            .Where(name => name != null).Select(name => $"Registry[{name}].Class").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var leaf = primary.ClassPath[(primary.ClassPath.LastIndexOf('.') + 1)..];
        var records = registry.Fields.Where(field => candidates.Contains(field.Key) &&
            (StringComparer.OrdinalIgnoreCase.Equals(field.Value, primary.ClassPath) || StringComparer.OrdinalIgnoreCase.Equals(field.Value, leaf)))
            .Take(2).ToArray();
        if (records.Length != 1) return tags;

        var prefix = records[0].Key[..^"Class".Length];
        foreach (var field in registry.Fields.Where(field => field.Key.StartsWith(prefix, StringComparison.Ordinal) && field.Kind != SnapshotValueKind.Unavailable))
            tags.TryAdd(field.Key[prefix.Length..], field.Value);
        return tags;
    }

    private static string FormatAssetPair(FieldComparison field, bool leftMissing, bool rightMissing)
    {
        var l = ShortAsset(field.DisplayLeft ?? field.Left);
        var r = ShortAsset(field.DisplayRight ?? field.Right);
        if (leftMissing) return r;
        if (rightMissing) return l;
        if (!string.Equals(l, r, StringComparison.OrdinalIgnoreCase)) return $"{l}  →  {r}";
        return r != Tr("diff.none") && !string.Equals(field.Left, field.Right, StringComparison.OrdinalIgnoreCase)
            ? Tr("diff.pathChanged", r) : r;
    }

    private static string FormatSimplePair(FieldComparison field, bool leftMissing, bool rightMissing) =>
        FormatPair(Apply(field.DisplayLeft ?? field.Left, null), Apply(field.DisplayRight ?? field.Right, null), leftMissing, rightMissing);

    private static string Apply(string? value, Func<string, string>? formatter) =>
        string.IsNullOrWhiteSpace(value) ? "—" : formatter?.Invoke(value) ?? value;

    private static string FormatPair(string left, string right, bool leftMissing, bool rightMissing) =>
        leftMissing || left == right ? right : rightMissing ? left : $"{left}  →  {right}";

    private static string ShortAsset(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path is "None" or "∅") return Tr("diff.none");
        var cleaned = path.Trim();
        var dot = cleaned.LastIndexOf('.');
        if (dot >= 0 && dot + 1 < cleaned.Length) return cleaned[(dot + 1)..];
        var slash = cleaned.LastIndexOf('/');
        return slash >= 0 && slash + 1 < cleaned.Length ? cleaned[(slash + 1)..] : cleaned;
    }

    private static string ShortEnum(string value)
    {
        var sep = value.LastIndexOf("::", StringComparison.Ordinal);
        if (sep >= 0 && sep + 2 < value.Length) value = value[(sep + 2)..];
        if (value.StartsWith("BLEND_", StringComparison.Ordinal)) value = value["BLEND_".Length..];
        if (value.StartsWith("TC_", StringComparison.Ordinal)) value = value["TC_".Length..];
        if (value.StartsWith("TEXTUREGROUP_", StringComparison.Ordinal)) value = value["TEXTUREGROUP_".Length..];
        if (value.StartsWith("TMGS_", StringComparison.Ordinal)) value = value["TMGS_".Length..];
        return value;
    }

    private static string FormatBool(string value) => ReadBool(value) switch { true => Tr("diff.on"), false => Tr("diff.off"), _ => value };

    private static bool? ReadBool(string? value) => value switch
    {
        "1" => true,
        "0" => false,
        _ => bool.TryParse(value, out var parsed) ? parsed : null,
    };

    private static string? ExtractBracketKey(string key, string prefix)
    {
        var start = prefix.Length;
        var end = key.LastIndexOf("].ParameterValue", StringComparison.Ordinal);
        return end > start ? key[start..end] : null;
    }

    private static string? PairTip(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) && string.IsNullOrWhiteSpace(right)) return null;
        if (string.IsNullOrWhiteSpace(left)) return right;
        if (string.IsNullOrWhiteSpace(right)) return left;
        return string.Equals(left, right, StringComparison.Ordinal) ? right : Tr("diff.leftRightTip", left, right);
    }

    private static Color? ParseLinearColor(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim().Trim('(', ')');
        var parts = trimmed.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length is < 3 or > 4) return null;
        if (!TryChannel(parts[0], out var r) || !TryChannel(parts[1], out var g) || !TryChannel(parts[2], out var b))
            return null;
        var a = 1.0;
        if (parts.Length == 4 && !TryChannel(parts[3], out a)) return null;
        return Color.FromArgb(ToByte(a, linear: false), ToByte(r, linear: true), ToByte(g, linear: true), ToByte(b, linear: true));

        static bool TryChannel(string text, out double value) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

        static byte ToByte(double value, bool linear)
        {
            var clamped = Math.Clamp(value, 0.0, 1.0);
            if (linear)
                clamped = clamped <= 0.0031308 ? 12.92 * clamped : 1.055 * Math.Pow(clamped, 1.0 / 2.4) - 0.055;
            return (byte)Math.Round(clamped * 255.0, MidpointRounding.AwayFromZero);
        }
    }

    public static Bitmap? DecodeThumbnail(AssetThumbnail? thumbnail)
    {
        if (thumbnail == null) return null;
        if (thumbnail.CompressedBytes is { Length: > 0 } compressed)
        {
            try
            {
                using var stream = new MemoryStream(compressed, writable: false);
                return new Bitmap(stream);
            }
            catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
            {
                // A valid raw thumbnail may still be present when the compressed form is unreadable.
            }
        }

        var pixels = (long)thumbnail.Width * thumbnail.Height;
        if (thumbnail.Width <= 0 || thumbnail.Height <= 0 || pixels > int.MaxValue / 4 ||
            thumbnail.RawBgraBytes is not { } raw || raw.Length != pixels * 4) return null;

        WriteableBitmap? bitmap = null;
        try
        {
            bitmap = new WriteableBitmap(new PixelSize(thumbnail.Width, thumbnail.Height), new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Unpremul);
            using var buffer = bitmap.Lock();
            var rowBytes = thumbnail.Width * 4;
            for (var y = 0; y < thumbnail.Height; y++)
                Marshal.Copy(raw, y * rowBytes, buffer.Address + y * buffer.RowBytes, rowBytes);
            return bitmap;
        }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        {
            bitmap?.Dispose();
            return null;
        }
    }
}
