using Heron.ClientFramework.Abstractions;
using Heron.Plugins.DesktopTools;
using Snap.Capture;

namespace Heron.Plugins.Snapshot;

public sealed class SnapshotModule() : DesktopToolModule("heron.snapshot", "HeronSnapshot", "截图与录屏", "Camera", 66)
{
    protected override ClientPluginCommand RegisterActions(IClientPluginContext context)
    {
        var capture = Command(context, "capture", "截取屏幕区域", "--capture");
        Command(context, "record", "录制屏幕区域", "--record");
        Command(context, "background", "启动截图托盘", "--background");
        Command(context, "settings", "截图与录屏设置");
        return capture;
    }

    protected override void AddControls(ToolPage page)
    {
        page.Row("截图", "框选区域后可标注、贴图或离线识别文字。", "开始截图", () => Run("--capture"));
        page.Row("录屏", "选定录制范围，结束后可预览或导出 GIF。", "开始录屏", () => Run("--record"));
        page.Row("全局快捷键", "启动托盘后，在其他应用里也能随时截图和录屏。", "启动托盘", () => Run("--background"));
        page.Row("设置", "修改快捷键，选择是否在登录 Windows 时启动。", "打开设置", () => Run());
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
