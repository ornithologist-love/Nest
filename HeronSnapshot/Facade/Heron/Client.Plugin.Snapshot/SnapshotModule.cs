using Heron.ClientFramework.Abstractions;
using Heron.ClientFramework.PluginSupport;
using Microsoft.Extensions.DependencyInjection;
using Snap.Capture;

namespace Heron.Plugins.Snapshot;

public sealed class SnapshotModule : IClientPluginModule
{
    private PluginApplication? app;

    public void ConfigureServices(IServiceCollection services) { }

    public Task StartAsync(IClientPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Snap.L10n.Reload();
        if (OperatingSystem.IsWindows() && System.Runtime.InteropServices.RuntimeInformation.OSArchitecture ==
            System.Runtime.InteropServices.Architecture.X64)
        {
            app = new PluginApplication("heron.snapshot", "HeronSnapshot")
            {
                MissingPackageMessage = Tr("plugin.missingPackage"),
                LaunchFailedMessage = Tr("plugin.launchFailed")
            };
            app.Register(context, Tr("plugin.pageTitle"), "Camera", 66, RegisterActions, AddControls);
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        app?.Dispose();
        app = null;
        return Task.CompletedTask;
    }

    private ClientPluginCommand RegisterActions(IClientPluginContext context)
    {
        var capture = app!.Command(context, "capture", Tr("plugin.cmd.capture"), "--capture");
        app.Command(context, "record", Tr("plugin.cmd.record"), "--record");
        app.Command(context, "background", Tr("plugin.cmd.background"), "--background");
        app.Command(context, "settings", Tr("plugin.cmd.settings"));
        return capture;
    }

    private void AddControls(PluginActionPage page)
    {
        Snap.L10n.Reload();
        page.Row(Tr("plugin.row.capture"), Tr("plugin.row.captureDesc"), Tr("plugin.row.captureAction"), () => app!.Run("--capture"));
        page.Row(Tr("plugin.row.record"), Tr("plugin.row.recordDesc"), Tr("plugin.row.recordAction"), () => app!.Run("--record"));
        page.Row(Tr("plugin.row.hotkeys"), Tr("plugin.row.hotkeysDesc"), Tr("plugin.row.hotkeysAction"), () => app!.Run("--background"));
        page.Row(Tr("plugin.row.settings"), Tr("plugin.row.settingsDesc"), Tr("plugin.row.settingsAction"), () => app!.Run());
        page.Row(Tr("plugin.row.screenshots"), Tr("plugin.row.screenshotsDesc"), Tr("plugin.row.screenshotsAction"), () => ShowOutput(false));
        page.Row(Tr("plugin.row.recordings"), Tr("plugin.row.recordingsDesc"), Tr("plugin.row.recordingsAction"), () => ShowOutput(true));
    }

    private static Task ShowOutput(bool video)
    {
        using var folder = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            CaptureOutputPath.GetDirectory(video)) { UseShellExecute = true });
        return Task.CompletedTask;
    }
}
