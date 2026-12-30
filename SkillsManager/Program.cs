using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using Heron.ClientFramework.Infrastructure;

namespace SkillsManager;

public sealed class App : Application
{
    public override void Initialize()
    {
        L10n.Initialize();
        Heron.ClientControls.Localization.ControlText.Use(L10n.Catalog.Language);
        AvaloniaXamlLoader.Load(this);
        foreach (var style in Styles.OfType<Semi.Avalonia.SemiTheme>())
            style.Locale = L10n.Catalog.Language == Heron.ClientControls.Localization.TextCatalog.ChineseSimplified
                ? System.Globalization.CultureInfo.GetCultureInfo("zh-CN")
                : System.Globalization.CultureInfo.GetCultureInfo("en-US");
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var mode = Path.Combine(Settings.DataRoot, "theme.txt");
            ClientHostProfile.Configure(
                "SkillsManager",
                "SkillsManager",
                "SkillsManager",
                Path.Combine(Settings.DataRoot, "logs"),
                Path.Combine(Settings.DataRoot, "cache"),
                value =>
                {
                    Directory.CreateDirectory(Settings.DataRoot);
                    File.WriteAllText(mode, value);
                });
            ThemeService.Initialize(
                File.Exists(mode) ? File.ReadAllText(mode).Trim() : "system",
                PlatformSettings?.GetColorValues().ThemeVariant == Avalonia.Platform.PlatformThemeVariant.Dark ? "dark" : "light");
            ThemeService.ThemeChanged += ApplyTheme;
            if (PlatformSettings is not null)
            {
                PlatformSettings.ColorValuesChanged += (_, values) => Dispatcher.UIThread.Post(() =>
                    ThemeService.UpdateSystemTheme(
                        values.ThemeVariant == Avalonia.Platform.PlatformThemeVariant.Dark ? "dark" : "light"));
            }
            ApplyTheme(ThemeService.Current);
            Heron.ClientFramework.Shell.ShellBranding.Configure(new Uri("avares://SkillsManager/Assets/SkillsManager.ico"));
            desktop.MainWindow = new MainWindow();
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void ApplyTheme(string theme) =>
        RequestedThemeVariant = theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;
}

internal static class Program
{
    [STAThread]
    public static void Main(string[] args) =>
        SkillsTypography.Configure(AppBuilder.Configure<App>().UsePlatformDetect())
            .StartWithClassicDesktopLifetime(args);
}
