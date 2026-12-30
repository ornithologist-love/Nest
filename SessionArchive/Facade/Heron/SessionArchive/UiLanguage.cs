using System.Text.Json;
using System.Text.Json.Nodes;
using Heron.ClientControls.Localization;

namespace Heron.Plugins.SessionArchive;

internal static class UiLanguage
{
    public static string FilePath(string memoryDirectory) => Path.Combine(memoryDirectory, "ui.json");

    public static string Read(string? memoryDirectory)
    {
        if (string.IsNullOrWhiteSpace(memoryDirectory)) return TextCatalog.SystemLanguage;
        try
        {
            var path = FilePath(memoryDirectory);
            if (!File.Exists(path)) return TextCatalog.SystemLanguage;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            var value = document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("language", out var language) ? language.GetString() : null;
            return value is TextCatalog.English or TextCatalog.ChineseSimplified or TextCatalog.SystemLanguage
                ? value : TextCatalog.SystemLanguage;
        }
        catch { return TextCatalog.SystemLanguage; }
    }

    public static void Write(string memoryDirectory, string language)
    {
        if (language is not (TextCatalog.English or TextCatalog.ChineseSimplified or TextCatalog.SystemLanguage))
            language = TextCatalog.SystemLanguage;
        try
        {
            Directory.CreateDirectory(memoryDirectory);
            var path = FilePath(memoryDirectory);
            var document = new JsonObject { ["language"] = language };
            var temp = Path.Combine(memoryDirectory, $".ui-{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(temp, document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        catch { }
    }
}
