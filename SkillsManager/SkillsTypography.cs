using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Semi.Avalonia;

namespace SkillsManager;

internal sealed class SkillsTypography : FontCollectionBase
{
    private const string Collection = "fonts:skills-manager";
    internal static readonly FontFamily Latin = new(Collection + "#Google Sans");
    internal static readonly FontFamily Chinese = new(Collection + "#Noto Sans SC");
    private const string Families = Collection + "#Google Sans," + Collection + "#Noto Sans SC,Microsoft YaHei UI,Segoe UI";
    public override Uri Key { get; } = new(Collection);

    private SkillsTypography()
    {
        foreach (var prefix in new[] { "GoogleSans", "NotoSansSC" })
        foreach (var weight in new[] { 400, 500, 600, 700 })
        {
            var file = Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", $"{prefix}-{weight}.ttf");
            using var stream = File.OpenRead(file);
            if (!TryAddGlyphTypeface(stream, out _)) throw new InvalidDataException($"无法载入字体：{file}");
        }
    }

    internal static AppBuilder Configure(AppBuilder builder) => builder.With(new FontManagerOptions
    {
        DefaultFamilyName = Families,
        FontFallbacks = [new FontFallback { FontFamily = Chinese }, new FontFallback { FontFamily = new("Microsoft YaHei UI") }]
    }).AfterPlatformServicesSetup(_ =>
    {
        var manager = FontManager.Current;
        manager.AddFontCollection(new SkillsTypography());
        Verify(manager, Latin, "Google Sans", 'A');
        Verify(manager, Chinese, "Noto Sans SC", '技');
    }).AfterSetup(_ =>
    {
        if (Application.Current is not { } app) return;
        var family = new FontFamily(Families);
        app.Resources["SemiFontFamilyRegular"] = family;
        foreach (var style in app.Styles.OfType<SemiTheme>()) style.Resources["SemiFontFamilyRegular"] = family;
    });

    private static void Verify(FontManager manager, FontFamily family, string expected, char glyph)
    {
        if (!manager.TryGetGlyphTypeface(new Typeface(family), out var resolved) || resolved.FamilyName != expected ||
            !resolved.CharacterToGlyphMap.ContainsGlyph(glyph))
            throw new InvalidDataException($"桌面字体未命中预期字形：{expected} ({glyph})");
    }
}
