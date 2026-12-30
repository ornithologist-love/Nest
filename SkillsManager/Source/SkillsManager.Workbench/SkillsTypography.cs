using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Semi.Avalonia;

namespace SkillsManager;

public sealed class SkillsTypography : FontCollectionBase
{
    private const string Collection = "fonts:skills-manager";
    private static readonly FontFamily BundledLatin = new(Collection + "#Google Sans");
    private static readonly FontFamily BundledChinese = new(Collection + "#Noto Sans SC");
    private const string Families = Collection + "#Google Sans," + Collection + "#Noto Sans SC,Microsoft YaHei UI,Segoe UI";
    private static bool _standaloneConfigured;

    public static FontFamily Latin => ResolveLatin();
    public static FontFamily Chinese => ResolveChinese();

    public override Uri Key { get; } = new(Collection);

    private SkillsTypography()
    {
        foreach (var prefix in new[] { "GoogleSans", "NotoSansSC" })
        foreach (var weight in new[] { 400, 500, 600, 700 })
        {
            var file = Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", $"{prefix}-{weight}.ttf");
            using var stream = File.OpenRead(file);
            if (!TryAddGlyphTypeface(stream, out _)) throw new InvalidDataException(Tr("font.loadFailed", file));
        }
    }

    public static AppBuilder Configure(AppBuilder builder) => builder.With(new FontManagerOptions
    {
        DefaultFamilyName = Families,
        FontFallbacks = [new FontFallback { FontFamily = BundledChinese }, new FontFallback { FontFamily = new("Microsoft YaHei UI") }]
    }).AfterPlatformServicesSetup(_ =>
    {
        var manager = FontManager.Current;
        manager.AddFontCollection(new SkillsTypography());
        Verify(manager, BundledLatin, "Google Sans", 'A');
        Verify(manager, BundledChinese, "Noto Sans SC", '技');
        _standaloneConfigured = true;
    }).AfterSetup(_ =>
    {
        if (Application.Current is not { } app) return;
        var family = new FontFamily(Families);
        app.Resources["SemiFontFamilyRegular"] = family;
        foreach (var style in app.Styles.OfType<SemiTheme>()) style.Resources["SemiFontFamilyRegular"] = family;
    });

    private static FontFamily ResolveLatin()
    {
        if (_standaloneConfigured) return BundledLatin;
        if (Application.Current?.Resources.TryGetValue("SemiFontFamilyRegular", out var res) == true && res is FontFamily hostFamily)
            return hostFamily;
        return new FontFamily("Google Sans, Noto Sans SC, Microsoft YaHei UI, Segoe UI");
    }

    private static FontFamily ResolveChinese()
    {
        if (_standaloneConfigured) return BundledChinese;
        return new FontFamily("Noto Sans SC, Microsoft YaHei UI, Segoe UI");
    }

    private static void Verify(FontManager manager, FontFamily family, string expected, char glyph)
    {
        if (!manager.TryGetGlyphTypeface(new Typeface(family), out var resolved) || resolved.FamilyName != expected ||
            !resolved.CharacterToGlyphMap.ContainsGlyph(glyph))
            throw new InvalidDataException(Tr("font.glyphMismatch", expected, glyph));
    }
}
