using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Heron.ClientControls.Localization;

namespace Heron.Plugins.SessionArchive;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        var profile = Environment.GetEnvironmentVariable("HERON_SESSION_ARCHIVE_PROFILE");
        L10n.Initialize(new ArchiveLibrary(profile).MemoryDirectory);
        ControlText.Use(Catalog.Language);
        AppBuilder.Configure<ArchiveDesktopApp>()
            .UsePlatformDetect().LogToTrace().StartWithClassicDesktopLifetime(args);
    }
}

internal sealed class ArchiveDesktopApp : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        if (Catalog.Language == Heron.ClientControls.Localization.TextCatalog.English)
            foreach (var style in Styles)
                if (style is Semi.Avalonia.SemiTheme theme) theme.Locale = new System.Globalization.CultureInfo("en-US");
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var profile = Environment.GetEnvironmentVariable("HERON_SESSION_ARCHIVE_PROFILE");
            using var icon = AssetLoader.Open(new Uri("avares://SessionArchive/Assets/SessionArchive.ico"));
            desktop.MainWindow = new Window
            {
                Icon = new WindowIcon(icon),
                Title = Tr("page.standaloneTitle"), Width = 980, Height = 780, MinWidth = 500, MinHeight = 420,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Content = new ArchivePage(new ArchiveLibrary(profile), showSettings: desktop.Args?.Contains("--settings") == true,
                    showAudit: desktop.Args?.Contains("--audit") == true)
            };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
