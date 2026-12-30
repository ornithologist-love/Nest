using Avalonia;
using Heron.ClientControls.Localization;
using Serilog;

namespace OpenMind;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        Directory.CreateDirectory(App.DataDirectory);
        L10n.Initialize(App.DataDirectory);
        ControlText.Use(L10n.Catalog.Language);
        Log.Logger = new LoggerConfiguration().MinimumLevel.Warning()
            .WriteTo.File(Path.Combine(App.DataDirectory, "logs", "mindmap-.log"),
                rollingInterval: RollingInterval.Day, retainedFileCountLimit: 3, shared: true).CreateLogger();
        try
        {
            OpenMindFonts.Configure(AppBuilder.Configure<App>().UsePlatformDetect())
                .StartWithClassicDesktopLifetime(args);
        }
        catch (Exception error)
        {
            Log.Fatal(error, "Mind map startup failed");
            throw;
        }
        finally { Log.CloseAndFlush(); }
    }
}
