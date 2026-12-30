global using static SkillsManager.L10n;
using System.Globalization;
using System.Text.Json;

namespace SkillsManager;

/// <summary>Minimal catalog reader for the smoke project, which does not reference ClientControls.</summary>
internal static class L10n
{
    private static readonly Dictionary<string, string> Texts = Load();

    internal static string Tr(string key) => Texts.GetValueOrDefault(key) ?? key;

    internal static string Tr(string key, params object?[] args) =>
        Texts.TryGetValue(key, out var text)
            ? string.Format(CultureInfo.GetCultureInfo("zh-CN"), text, args)
            : key;

    private static Dictionary<string, string> Load()
    {
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        var assembly = typeof(L10n).Assembly;
        foreach (var name in assembly.GetManifestResourceNames()
                     .Where(n => n.StartsWith("I18n.", StringComparison.Ordinal) && n.EndsWith(".json", StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(name)
                ?? throw new FileNotFoundException(name);
            using var document = JsonDocument.Parse(stream);
            foreach (var item in document.RootElement.EnumerateObject())
            {
                var zh = item.Value.TryGetProperty("zh-Hans", out var chinese) ? chinese.GetString() : null;
                var en = item.Value.TryGetProperty("en", out var english) ? english.GetString() : null;
                texts[item.Name] = zh ?? en ?? item.Name;
            }
        }
        return texts;
    }
}
