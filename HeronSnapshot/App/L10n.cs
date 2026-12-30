global using static Snap.L10n;
using System;
using System.IO;
using System.Text.Json;
using Heron.ClientControls.Localization;

namespace Snap;

/// <summary>Product text catalog. Language is stored in settings.json under SnapshotPaths.DataDirectory.</summary>
public static class L10n
{
    public const string SystemLanguage = "system";
    public const string English = "en";
    public const string ChineseSimplified = "zh-Hans";

    private static readonly object Gate = new();
    private static TextCatalog? _catalog;
    public static TextCatalog Catalog
    {
        get { lock (Gate) return _catalog ??= LoadCatalog(ReadSetting()); }
    }

    public static string LanguageSetting => ReadSetting();

    public static string Language
    {
        get
        {
            return Catalog.Language;
        }
    }

    public static void Reload()
    {
        lock (Gate)
        {
            _catalog = LoadCatalog(ReadSetting());
        }
    }

    public static string Tr(string key)
    {
        return Catalog[key];
    }

    public static string Tr(string key, params object?[] args)
    {
        return Catalog.Format(key, args);
    }

    internal static string NormalizeSetting(string? setting) => setting switch
    {
        English or ChineseSimplified or SystemLanguage => setting,
        _ => SystemLanguage
    };

    private static string ReadSetting()
    {
        try
        {
            var path = Path.Combine(SnapshotPaths.DataDirectory, "settings.json");
            if (!File.Exists(path)) return SystemLanguage;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("language", out var value)
                && value.ValueKind == JsonValueKind.String)
                return NormalizeSetting(value.GetString());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return SystemLanguage;
    }

    private static TextCatalog LoadCatalog(string? setting) =>
        TextCatalog.Load(typeof(L10n).Assembly, setting);
}
