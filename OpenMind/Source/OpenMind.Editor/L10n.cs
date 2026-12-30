global using static OpenMind.L10n;
using Heron.ClientControls.Localization;

namespace OpenMind;

/// <summary>OpenMind UI text. The standalone app, plugin, CLI and tests select the language before views load.</summary>
public static class L10n
{
    private static TextCatalog? _catalog;
    private static string? _dataDirectory;
    private static string? _testSetting;

    public static TextCatalog Catalog => _catalog ?? Initialize(_dataDirectory ?? LanguageSettings.ResolveDataDirectory());

    public static string? DataDirectory => _dataDirectory;

    public static TextCatalog Initialize(string? dataDirectory)
    {
        _dataDirectory = dataDirectory;
        var setting = _testSetting ?? LanguageSettings.Read(dataDirectory);
        return _catalog = TextCatalog.Load(typeof(L10n).Assembly, setting);
    }

    internal static void UseSettingForTests(string setting)
    {
        _testSetting = setting;
        _catalog = null;
    }

    public static string Tr(string key) => Catalog[key];
    public static string Tr(string key, params object?[] args) => Catalog.Format(key, args);
}
