using System.Globalization;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Heron.ClientFramework.Abstractions;
using Heron.ClientFramework.PluginSupport;
using Microsoft.Extensions.DependencyInjection;

namespace Heron.Plugins.SourceControl;

public sealed class SourceControlModule : IClientPluginModule
{
    private readonly PluginApplication app = new("heron.source-control", "HeronSourceControl")
    {
        MissingPackageMessage = Tr("launcher.missingPackage"),
        LaunchFailedMessage = Tr("launcher.launchFailed"),
    };

    public void ConfigureServices(IServiceCollection services) { }

    public Task StartAsync(IClientPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        L10n.Reload();
        if (OperatingSystem.IsWindows() && System.Runtime.InteropServices.RuntimeInformation.OSArchitecture ==
            System.Runtime.InteropServices.Architecture.X64)
            app.Register(context, Tr("launcher.title"), "Branch", 67, RegisterActions, AddControls);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        app.Dispose();
        return Task.CompletedTask;
    }

    private ClientPluginCommand RegisterActions(IClientPluginContext context)
    {
        var open = app.Command(context, "open", Tr("launcher.command.open"));
        app.Command(context, "p4", Tr("launcher.command.p4"), "--p4");
        return open;
    }

    private void AddControls(PluginActionPage page)
    {
        L10n.Reload();
        page.Row(Tr("launcher.resume.title"), Tr("launcher.resume.description"), Tr("launcher.resume.action"), () => app.Run());
        page.Row(Tr("launcher.p4.title"), Tr("launcher.p4.description"), Tr("launcher.p4.action"), () => app.Run("--p4"));
        var number = new TextBox { PlaceholderText = Tr("launcher.change.placeholder") };
        page.Row(Tr("launcher.change.title"), Tr("launcher.change.description"), Tr("launcher.change.action"), () =>
        {
            if (!int.TryParse(number.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var change) || change < 1)
                throw new ArgumentException(Tr("launcher.change.invalid"));
            return app.Run("--cl", change.ToString(CultureInfo.InvariantCulture));
        }, number);
        page.Row(Tr("launcher.git.title"), Tr("launcher.git.description"), Tr("launcher.git.action"), async () =>
        {
            var folders = await Storage(page).OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = Tr("launcher.git.picker") });
            if (folders.Count == 0) return;
            using var folder = folders[0];
            app.Launch("--git", LocalPath(folder));
        });
        page.Row(Tr("launcher.diff.title"), Tr("launcher.diff.description"), Tr("launcher.diff.action"), async () =>
        {
            var files = await Storage(page).OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Tr("launcher.diff.picker"), AllowMultiple = true
            });
            try
            {
                if (files.Count == 1) app.Launch("--view", LocalPath(files[0]));
                else if (files.Count == 2) app.Launch("--diff", LocalPath(files[0]), LocalPath(files[1]));
                else if (files.Count > 2) throw new ArgumentException(Tr("launcher.diff.tooMany"));
            }
            finally { foreach (var file in files) file.Dispose(); }
        });
    }

    private static IStorageProvider Storage(PluginActionPage page) =>
        TopLevel.GetTopLevel(page.View)?.StorageProvider ?? throw new InvalidOperationException(Tr("launcher.reopenPage"));

    private static string LocalPath(IStorageItem item) =>
        item.TryGetLocalPath() ?? throw new InvalidOperationException(Tr("launcher.localPathRequired"));
}
