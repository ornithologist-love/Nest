using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Fonts;

namespace OpenMind;

internal sealed class OpenMindFonts : FontCollectionBase
{
    private const string Collection = "fonts:openmind";
    private const string Latin = Collection + "#Google Sans";
    private const string Chinese = Collection + "#Noto Sans SC";
    private const string FamilyList = Latin + "," + Chinese + ",Noto Sans SC,Microsoft YaHei UI,Segoe UI";
    public override Uri Key { get; } = new(Collection);

    private OpenMindFonts()
    {
        foreach (var face in new[] { "GoogleSans", "NotoSansSC" })
        foreach (var weight in new[] { 400, 500, 600, 700 })
        {
            var name = $"{face}-{weight}.ttf";
            using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", name));
            if (!TryAddGlyphTypeface(stream, out _)) throw new InvalidDataException(L10n.Tr("error.font", name));
        }
    }

    internal static AppBuilder Configure(AppBuilder builder) => builder.With(new FontManagerOptions
    {
        DefaultFamilyName = FamilyList,
        FontFallbacks = [new FontFallback { FontFamily = new FontFamily(Chinese) },
            new FontFallback { FontFamily = new FontFamily("Microsoft YaHei UI") }]
    }).AfterPlatformServicesSetup(_ => FontManager.Current.AddFontCollection(new OpenMindFonts()))
      .AfterSetup(_ =>
      {
          if (Application.Current is { } app) app.Resources["SemiFontFamilyRegular"] = new FontFamily(FamilyList);
      });
}
