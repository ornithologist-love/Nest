global using static HeronUAssetDiff.P4L10n;
using Heron.ClientControls.Localization;
using HeronSourceControl.Perforce;
using HeronUAssetDiff.Core;

namespace HeronUAssetDiff;

/// <summary>Text for the P4 and asset diff views. The owning application selects the language before creating views.</summary>
public static class P4L10n
{
    private static TextCatalog? _catalog;

    public static TextCatalog Catalog => _catalog ?? Initialize(TextCatalog.ChineseSimplified);

    public static TextCatalog Initialize(string language)
    {
        var catalog = _catalog = TextCatalog.Load(typeof(P4L10n).Assembly, language);
        // The shared libraries already speak Chinese; only override them for another language.
        Func<string, string?>? resolve = catalog.Language == TextCatalog.ChineseSimplified ? null : catalog.Find;
        P4Text.Use(resolve, catalog.FormatCulture);
        AssetText.Use(resolve, catalog.FormatCulture);
        return catalog;
    }

    internal static string Tr(string key) => Catalog[key];
    internal static string Tr(string key, params object?[] args) => Catalog.Format(key, args);
}
