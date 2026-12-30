using Heron.ClientControls.Localization;

namespace OpenMind;

internal static class LanguageSettings
{
    internal const string FileName = "language.txt";

    internal static string Read(string? dataDirectory)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dataDirectory)) return TextCatalog.SystemLanguage;
            var path = Path.Combine(dataDirectory, FileName);
            if (!File.Exists(path)) return TextCatalog.SystemLanguage;
            var value = File.ReadAllText(path).Trim();
            return value is TextCatalog.English or TextCatalog.ChineseSimplified or TextCatalog.SystemLanguage
                ? value
                : TextCatalog.SystemLanguage;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return TextCatalog.SystemLanguage;
        }
    }

    internal static bool Write(string? dataDirectory, string setting)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dataDirectory)) return false;
            Directory.CreateDirectory(dataDirectory);
            File.WriteAllText(Path.Combine(dataDirectory, FileName), setting);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    internal static string ResolveDataDirectory()
    {
        if (Environment.GetEnvironmentVariable("HERON_OPENMIND_DATA_DIR") is { } root && Path.IsPathFullyQualified(root))
            return Path.GetFullPath(root);
        var portable = Path.Combine(AppContext.BaseDirectory, "Data");
        if (Directory.Exists(portable)) return portable;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenMind");
    }
}
