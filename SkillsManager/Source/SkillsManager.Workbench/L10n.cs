global using static SkillsManager.L10n;
using Heron.ClientControls.Localization;

namespace SkillsManager;

/// <summary>Product text catalog. Language is stored in settings.json under the Skills Manager data root.</summary>
public static class L10n
{
    private static readonly object Gate = new();
    private static TextCatalog? _catalog;

    public static TextCatalog Catalog
    {
        get
        {
            if (_catalog is { } catalog) return catalog;
            lock (Gate) return _catalog ??= Load();
        }
    }

    public static void Initialize(string? setting = null)
    {
        lock (Gate) _catalog = TextCatalog.Load(typeof(L10n).Assembly, setting ?? ReadLanguageSetting());
    }

    public static string Tr(string key) => Catalog[key];
    public static string Tr(string key, params object?[] args) => Catalog.Format(key, args);

    internal static string ReadLanguageSetting()
    {
        try
        {
            var language = Settings.Load().Language;
            return language is TextCatalog.English or TextCatalog.ChineseSimplified or TextCatalog.SystemLanguage
                ? language
                : TextCatalog.SystemLanguage;
        }
        catch
        {
            return TextCatalog.SystemLanguage;
        }
    }

    private static TextCatalog Load() => TextCatalog.Load(typeof(L10n).Assembly, ReadLanguageSetting());
}
