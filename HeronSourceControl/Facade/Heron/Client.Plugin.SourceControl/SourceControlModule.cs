using System.Globalization;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Heron.ClientFramework.Abstractions;
using Heron.ClientFramework.PluginSupport;
using Microsoft.Extensions.DependencyInjection;

namespace Heron.Plugins.SourceControl;

public sealed class SourceControlModule : IClientPluginModule
{
    private readonly PluginApplication app = new("heron.source-control", "HeronSourceControl");

    public void ConfigureServices(IServiceCollection services) { }

    public Task StartAsync(IClientPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows() && System.Runtime.InteropServices.RuntimeInformation.OSArchitecture ==
            System.Runtime.InteropServices.Architecture.X64)
            app.Register(context, "版本管理", "Branch", 67, RegisterActions, AddControls);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        app.Dispose();
        return Task.CompletedTask;
    }

    private ClientPluginCommand RegisterActions(IClientPluginContext context)
    {
        var open = app.Command(context, "open", "打开 HeronSourceControl");
        app.Command(context, "p4", "打开 P4 工作区", "--p4");
        return open;
    }

    private void AddControls(PluginActionPage page)
    {
        page.Row("继续工作", "打开上次使用的仓库和工作区。", "打开应用", () => app.Run());
        page.Row("P4 工作区", "同步文件、签出、提交或查看文件历史。", "打开 P4", () => app.Run("--p4"));
        var number = new TextBox { PlaceholderText = "输入 CL 编号" };
        page.Row("查看变更单", "按编号打开变更单，逐个对比文件。", "查看变更", () =>
        {
            if (!int.TryParse(number.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var change) || change < 1)
                throw new ArgumentException("请输入正整数形式的 CL 编号。");
            return app.Run("--cl", change.ToString(CultureInfo.InvariantCulture));
        }, number);
        page.Row("Git 仓库", "选择本地仓库，查看修改和提交历史。", "选择目录…", async () =>
        {
            var folders = await Storage(page).OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "选择 Git 仓库" });
            if (folders.Count == 0) return;
            using var folder = folders[0];
            app.Launch("--git", LocalPath(folder));
        });
        page.Row("文件对比", "选一个文件查看，选两个文件对比。支持文本和 Unreal 资产。", "选择文件…", async () =>
        {
            var files = await Storage(page).OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "查看文件或对比两个版本", AllowMultiple = true
            });
            try
            {
                if (files.Count == 1) app.Launch("--view", LocalPath(files[0]));
                else if (files.Count == 2) app.Launch("--diff", LocalPath(files[0]), LocalPath(files[1]));
                else if (files.Count > 2) throw new ArgumentException("对比时请选择两个文件。");
            }
            finally { foreach (var file in files) file.Dispose(); }
        });
    }

    private static IStorageProvider Storage(PluginActionPage page) =>
        TopLevel.GetTopLevel(page.View)?.StorageProvider ?? throw new InvalidOperationException("请重新打开此页。");

    private static string LocalPath(IStorageItem item) =>
        item.TryGetLocalPath() ?? throw new InvalidOperationException("请选择本地磁盘上的文件或目录。");
}
