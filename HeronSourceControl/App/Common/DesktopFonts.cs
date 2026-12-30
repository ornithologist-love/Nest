using Avalonia.Media.Fonts;

namespace GitDeck.Common;

internal sealed class DesktopFonts : FontCollectionBase
{
    const string Collection = "fonts:heron-desktop";
    const string English = Collection + "#Google Sans";
    const string Chinese = Collection + "#Noto Sans SC";
    public const string DefaultFamily = English + "," + Chinese + ",Segoe UI,PingFang SC";
    public override Uri Key { get; } = new(Collection);

    public DesktopFonts()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", "ClientUi");
        foreach (var face in new[] { "GoogleSans", "NotoSansSC" })
        foreach (var weight in new[] { 400, 500, 600, 700 })
        {
            var name = $"{face}-{weight}.ttf";
            using var stream = File.OpenRead(Path.Combine(directory, name));
            if (!TryAddGlyphTypeface(stream, out _)) throw new InvalidOperationException(Tr("fonts.loadFailed", name));
        }
    }

    public static FontFamily Interface(string? preferred)
    {
        const string defaults = English + "," + Chinese + ",PingFang SC,Microsoft YaHei UI,Microsoft YaHei,Segoe UI";
        return new FontFamily(string.IsNullOrWhiteSpace(preferred) ? defaults : preferred + "," + defaults);
    }
}
