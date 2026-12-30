global using static Heron.Plugins.SourceControl.L10n;
using System.Text.Json;
using Heron.ClientControls.Localization;

namespace Heron.Plugins.SourceControl;

/// <summary>Follows the language chosen in the bundled application's settings.</summary>
internal static class L10n
{
#if DEBUG
    private const string DataFolder = "HeronSourceControl.debug";
#else
    private const string DataFolder = "HeronSourceControl";
#endif
    private static TextCatalog _catalog = Load();

    internal static void Reload() => _catalog = Load();
    internal static string Tr(string key) => _catalog[key];

    private static TextCatalog Load() => TextCatalog.Load(typeof(L10n).Assembly, ReadSetting());

    private static string? ReadSetting()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), DataFolder, "settings.json");
        try
        {
            if (!File.Exists(path)) return null;
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("language", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
