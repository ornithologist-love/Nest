namespace GitDeck.Common;

internal static class AppInfo
{
    public const string ProductName = "HeronSourceControl";
#if DEBUG
    public const bool IsDebugBuild = true;
#else
    public const bool IsDebugBuild = false;
#endif
    public static string DataDirectory { get; } = Directory.CreateDirectory(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            ProductName + (IsDebugBuild ? ".debug" : ""))).FullName;

    internal static string P4SessionFile { get; } = Path.Combine(DataDirectory, "perforce.json");
}

internal static class FontCatalog
{
    static string[]? _families;
    public static string[] Families => _families ??= [.. FontManager.Current.SystemFonts
        .Select(font => font.Name).Distinct().Order(StringComparer.OrdinalIgnoreCase)];
    public static bool IsInstalled(string name) => Families.Contains(name, StringComparer.OrdinalIgnoreCase);
}
