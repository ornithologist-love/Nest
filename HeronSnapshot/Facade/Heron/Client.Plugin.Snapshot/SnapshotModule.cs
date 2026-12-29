using Heron.ClientFramework.Abstractions;
using Heron.ClientFramework.PluginSupport;
using Microsoft.Extensions.DependencyInjection;
using Snap.Capture;

namespace Heron.Plugins.Snapshot;

public sealed class SnapshotModule : IClientPluginModule
{
    private readonly PluginApplication app = new("heron.snapshot", "HeronSnapshot");

    public void ConfigureServices(IServiceCollection services) { }

    public Task StartAsync(IClientPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows() && System.Runtime.InteropServices.RuntimeInformation.OSArchitecture ==
            System.Runtime.InteropServices.Architecture.X64)
            app.Register(context, "截图与录屏", "Camera", 66, RegisterActions, AddControls);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        app.Dispose();
        return Task.CompletedTask;
    }

    private ClientPluginCommand RegisterActions(IClientPluginContext context)
    {
        var capture = app.Command(context, "capture", "截取屏幕区域", "--capture");
        app.Command(context, "record", "录制屏幕区域", "--record");
        app.Command(context, "background", "启动截图托盘", "--background");
        app.Command(context, "settings", "截图与录屏设置");
        return capture;
    }

    private void AddControls(PluginActionPage page)
    {
        page.Row("截图", "框选区域后可标注、贴图或离线识别文字。", "开始截图", () => app.Run("--capture"));
        page.Row("录屏", "选定录制范围，结束后可预览或导出 GIF。", "开始录屏", () => app.Run("--record"));
        page.Row("全局快捷键", "启动托盘后，在其他应用里也能随时截图和录屏。", "启动托盘", () => app.Run("--background"));
        page.Row("设置", "修改快捷键，选择是否在登录 Windows 时启动。", "打开设置", () => app.Run());
        page.Row("我的截图", "在资源管理器中查看图片。", "截图目录", () => ShowOutput(false));
        page.Row("我的录屏", "在资源管理器中查看视频。", "录屏目录", () => ShowOutput(true));
    }

    private static Task ShowOutput(bool video)
    {
        using var folder = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            CaptureOutputPath.GetDirectory(video)) { UseShellExecute = true });
        return Task.CompletedTask;
    }
}
