using System.Text;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Heron.ClientFramework.Shell;
using HeronUAssetDiff;
using HeronUAssetDiff.Core;

namespace GitDeck.Desktop;

public partial class App : Application
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Git reads the prompt response from this child process's stdout.
        if (Environment.GetEnvironmentVariable("GITDECK_ASKPASS") == "1") return RunDesktop(args);
        // P4V setup is a desktop integration command, independent of the interactive single instance.
        if (OperatingSystem.IsWindows() && args is ["--p4v-status"])
            return P4VIntegration.CheckStatus().IsFullyIntegrated ? 0 : 2;
        if (OperatingSystem.IsWindows() && args is ["--migrate-p4v", var previous, var changeTool, var fileTool])
        {
            try { return P4VIntegration.Migrate(previous, changeTool, fileTool) ? 0 : 1; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Xml.XmlException or InvalidOperationException)
            {
                Console.Error.WriteLine(error.Message);
                return 1;
            }
        }
        if (args is ["--install-p4v" or "--uninstall-p4v"])
        {
            L10n.Initialize();
            return RunP4VIntegration(args[0]);
        }
        // The JSON report is machine-read and keeps the library's default wording.
        if (args is ["--report", var left, var right, var report])
            return AssetDiffReport.Write(left, right, report, Console.Error.WriteLine);
        L10n.Initialize();
        if (!TryPrepareLaunch(args, out var request)) return 1;
        var result = OperatingSystem.IsWindows()
            ? DesktopInstance.Run(AppInfo.ProductName, AppInfo.ProductName, request, _ => RunDesktop(request))
            : RunDesktop(request);
        if (RestartRequest != null) System.Diagnostics.Process.Start(RestartRequest);
        return result;
    }

    internal static System.Diagnostics.ProcessStartInfo? RestartRequest { get; set; }

    private static int RunP4VIntegration(string command)
    {
        if (!OperatingSystem.IsWindows()) return 1;
        var result = command == "--install-p4v" ? P4VIntegration.Install() : P4VIntegration.Uninstall();
        if (result.Success ? Console.IsOutputRedirected : Console.IsErrorRedirected)
        {
            var stream = result.Success ? Console.OpenStandardOutput() : Console.OpenStandardError();
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
            writer.WriteLine(result.Message);
        }
        else (result.Success ? Console.Out : Console.Error).WriteLine(result.Message);
        return result.Success ? 0 : 1;
    }

    internal static bool TryPrepareLaunch(string[] args, out string[] request)
    {
        request = args;
        if (args.Length == 0 || args is ["--p4"]) return true;
        var explicitGit = args[0] == "--git";
        var paths = explicitGit ? args[1..] : args;
        if (explicitGit || (!args[0].StartsWith("--", StringComparison.Ordinal) && paths.Any(Directory.Exists)))
        {
            if (paths.Length == 0 || !paths.All(Directory.Exists)) return false;
            request = ["--git", .. paths.Select(path => Path.GetFullPath(path))];
            return true;
        }
        return DiffArguments.TryPrepareInteractive(args, out request);
    }

    private static int RunDesktop(string[] args) =>
        AppBuilder.Configure<App>().UsePlatformDetect()
            .With(new FontManagerOptions { DefaultFamilyName = DesktopFonts.DefaultFamily })
            .AfterPlatformServicesSetup(_ => FontManager.Current.AddFontCollection(new DesktopFonts()))
            .StartWithClassicDesktopLifetime(args);

    public override void Initialize()
    {
        L10n.Initialize();
        // Only the standalone executable owns the process formatting defaults.
        System.Globalization.CultureInfo.CurrentCulture = L10n.Catalog.FormatCulture;
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = L10n.Catalog.FormatCulture;
        Heron.ClientControls.Localization.ControlText.Use(L10n.Language);
        AvaloniaXamlLoader.Load(this);
        if (L10n.Language == Heron.ClientControls.Localization.TextCatalog.English)
            foreach (var style in Styles)
                if (style is Semi.Avalonia.SemiTheme theme) theme.Locale = new System.Globalization.CultureInfo("en-US");
        UI.ApplyTypography();
        ActualThemeVariantChanged += (_, _) => UI.Recolor();
        ApplyTheme();
    }

    internal void ApplyTheme()
    {
        RequestedThemeVariant = Settings.GetString("theme") switch
        {
            "light" => ThemeVariant.Light, "system" => ThemeVariant.Default, _ => ThemeVariant.Dark,
        };
        UI.Recolor();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            using var icon = AssetLoader.Open(new Uri("avares://HeronSourceControl/Assets/HeronSourceControl.ico"));
            using var logo = AssetLoader.Open(new Uri("avares://HeronSourceControl/Assets/HeronSourceControl.png"));
            var titleIcon = new Bitmap(logo);
            ShellBranding.Configure(new WindowIcon(icon), titleIcon);
            desktop.Exit += (_, _) => titleIcon.Dispose();
            var args = desktop.Args ?? [];
            if (Environment.GetEnvironmentVariable("GITDECK_ASKPASS") == "1")
                desktop.MainWindow = AskPass(string.Join(" ", args), desktop);
            else
            {
                _ = Task.Run(P4ChangelistSource.SweepStaleStagingRoots);
                GitSettings.Apply();
                if (Environment.ProcessPath is { } exe && !Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    CoreApi.SetAskpassProgram(exe);
                desktop.MainWindow = new MainWindow(args);
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    // Git reads this process's stdout directly. Do not route prompts or responses through the Git console.
    static Window AskPass(string prompt, IClassicDesktopStyleApplicationLifetime desktop)
    {
        var win = Forms.Dialog(Tr("askpass.title"));
        win.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        win.ShowInTaskbar = true;
        var yesNo = prompt.Contains("(yes/no", StringComparison.OrdinalIgnoreCase);
        var field = Input();
        field.IsVisible = !yesNo;
        if (!prompt.Contains("username", StringComparison.OrdinalIgnoreCase)) field.PasswordChar = '●';
        var exit = 1;
        void Respond(string answer)
        {
            using var stdout = Console.OpenStandardOutput();
            stdout.Write(System.Text.Encoding.UTF8.GetBytes(answer + "\n"));
            exit = 0;
            win.Close();
        }
        var ok = Btn(yesNo ? Tr("askpass.yes") : Tr("common.ok"), () => Respond(yesNo ? "yes" : field.Text ?? ""), true);
        ok.IsDefault = !yesNo;
        var cancel = Btn(yesNo ? Tr("askpass.no") : Tr("common.cancel"), () => { if (yesNo) Respond("no"); else win.Close(); });
        var buttons = Line(8, cancel, ok);
        buttons.HorizontalAlignment = H.Right;
        win.Content = Pad(Stack(12, Wrap(prompt), field, buttons), 18, 16);
        win.Opened += (_, _) => { if (yesNo) cancel.Focus(); else field.Focus(); };
        desktop.Exit += (_, e) => e.ApplicationExitCode = exit;
        return win;
    }
}
