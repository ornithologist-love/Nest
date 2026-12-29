using Avalonia;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;

namespace HeronUAssetDiff;

internal sealed partial class AssetTableTheme : Styles
{
    public AssetTableTheme() => AvaloniaXamlLoader.Load(this);

    public static void EnsureLoaded()
    {
        if (Application.Current is not { } app || app.Styles.OfType<AssetTableTheme>().Any()) return;
        // Semi's base theme comes before the table theme and shared controls.
        app.Styles.Insert(1, new AssetTableTheme());
    }
}
