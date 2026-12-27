using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;

namespace Heron.Plugins.SessionArchive;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args) => AppBuilder.Configure<ArchiveDesktopApp>()
        .UsePlatformDetect().LogToTrace().StartWithClassicDesktopLifetime(args);
}

internal sealed class ArchiveDesktopApp : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var profile = Environment.GetEnvironmentVariable("HERON_SESSION_ARCHIVE_PROFILE");
            using var icon = AssetLoader.Open(new Uri("avares://SessionArchive/Assets/SessionArchive.ico"));
            desktop.MainWindow = new Window
            {
                Icon = new WindowIcon(icon),
                Title = "会话归档 · 独立窗口", Width = 980, Height = 780, MinWidth = 500, MinHeight = 420,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Content = new ArchivePage(new ArchiveLibrary(profile), showSettings: desktop.Args?.Contains("--settings") == true,
                    showAudit: desktop.Args?.Contains("--audit") == true)
            };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
