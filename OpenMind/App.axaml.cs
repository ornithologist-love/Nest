using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Heron.ClientFramework.Infrastructure;
using Heron.ClientFramework.Shell;
using OpenMind.Services;
using OpenMind.ViewModels;
using OpenMind.Views;

namespace OpenMind;

public partial class App : Application
{
#if OPENMIND_PORTABLE
    internal static readonly string DataDirectory = Path.Combine(AppContext.BaseDirectory, "Data");
#else
    internal static readonly string DataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenMind");
#endif

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        if (L10n.Catalog.Language == Heron.ClientControls.Localization.TextCatalog.English)
            foreach (var style in Styles)
                if (style is Semi.Avalonia.SemiTheme theme) theme.Locale = new System.Globalization.CultureInfo("en-US");
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var path = Path.Combine(DataDirectory, "theme.txt");
            ClientHostProfile.Configure("OpenMind", "OpenMind", "OpenMind", Path.Combine(DataDirectory, "logs"),
                Path.Combine(DataDirectory, "cache"), mode => File.WriteAllText(path, mode));
            var system = PlatformSettings?.GetColorValues().ThemeVariant == PlatformThemeVariant.Dark ? "dark" : "light";
            ThemeService.Initialize(File.Exists(path) ? File.ReadAllText(path).Trim() : "dark", system);
            if (PlatformSettings != null)
                PlatformSettings.ColorValuesChanged += (_, values) => Dispatcher.UIThread.Post(() =>
                    ThemeService.UpdateSystemTheme(values.ThemeVariant == PlatformThemeVariant.Dark ? "dark" : "light"));
            ThemeService.ThemeChanged += ApplyTheme;
            ApplyTheme(ThemeService.Current);
            ShellBranding.Configure(new Uri("avares://OpenMind/Assets/OpenMind.ico"));
            var args = desktop.Args ?? [];
            var window = new MainWindow(DataDirectory, args.Where(a => a is not ("--new-window" or "--inspect")).ToArray(),
                rememberWorkspace: !args.Contains("--new-window"), showInspector: args.Contains("--inspect"));
            desktop.MainWindow = window;
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void ApplyTheme(string theme) =>
        RequestedThemeVariant = theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;
}
