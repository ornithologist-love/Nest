using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Heron.ClientFramework.Abstractions;
using Heron.ClientFramework.Shell;
using Microsoft.Extensions.DependencyInjection;
using OpenMind.Views;

namespace Heron.Plugins.OpenMind;

public sealed class OpenMindTabModule : OpenMindModule
{
    protected override void Register(IClientPluginContext context) =>
        context.Export(new ClientPluginTab("脑图", "OrganizationHorizontal", CreateTab));

    private ClientPluginTabView CreateTab(Action close)
    {
        var workspace = new OpenMindWorkspace();
        var view = CreateWorkbench(workspace);
        workspace.InitializeSession(DataDirectory, ShowEditorWindow, close, rememberWorkspace: false, restoreWorkspace: false);
        return new ClientPluginTabView(view, workspace.ConfirmCloseAsync);
    }
}

public sealed class OpenMindSidebarModule : OpenMindModule
{
    private OpenMindWorkspace? _workspace;
    private IDisposable? _page;
    private IDisposable? _openEditor;

    protected override void Register(IClientPluginContext context)
    {
        var open = new ClientPluginCommand("heron.openmind.new-window", "新建脑图窗口", token =>
            Dispatcher.UIThread.InvokeAsync(() => ShowEditorWindow(), DispatcherPriority.Normal, token).GetTask());
        _openEditor = context.RegisterCommand(open);
        _page = context.RegisterPage(new ClientPluginPage("heron.openmind", "脑图", "OrganizationHorizontal", 62,
            CreatePage)
        {
            SidebarAction = open,
            TryReleaseView = _ =>
            {
                if (_workspace is not { } workspace) return true;
                if (!workspace.TryPrepareRelease()) return false;
                _workspace = null;
                return true;
            }
        });
    }

    private Control CreatePage()
    {
        var workspace = _workspace = new OpenMindWorkspace();
        var view = CreateWorkbench(workspace);
        workspace.InitializeSession(DataDirectory, ShowEditorWindow, () => _ = ResetPageAsync(workspace));
        return view;
    }

    private async Task ResetPageAsync(OpenMindWorkspace workspace)
    {
        if (!await workspace.ConfirmCloseAsync()) return;
        workspace.InitializeSession(DataDirectory, ShowEditorWindow, () => _ = ResetPageAsync(workspace), restoreWorkspace: false);
        workspace.SaveWorkspaceState();
    }

    protected override void OnStopping()
    {
        _workspace?.SaveWorkspaceState();
        _workspace = null;
        _page?.Dispose();
        _page = null;
        _openEditor?.Dispose();
        _openEditor = null;
    }
}

public abstract class OpenMindModule : IClientPluginModule
{
    private static readonly string Version = ReadVersion();
    protected static readonly string DataDirectory = Environment.GetEnvironmentVariable("HERON_OPENMIND_DATA_DIR") is { } root && Path.IsPathFullyQualified(root)
        ? Path.GetFullPath(root)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenMind", "Plugin");
    private readonly Dictionary<Window, OpenMindWorkspace> _windows = [];
    private bool _stopping;

    public void ConfigureServices(IServiceCollection services) { }

    public Task StartAsync(IClientPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows()) Register(context);
        return Task.CompletedTask;
    }

    protected abstract void Register(IClientPluginContext context);
    protected virtual void OnStopping() { }

    private static string ReadVersion()
    {
        using var stream = typeof(OpenMindModule).Assembly.GetManifestResourceStream("OpenMind.PluginManifest.json")!;
        using var manifest = JsonDocument.Parse(stream);
        return manifest.RootElement.GetProperty("version").GetString()!;
    }

    protected static Control CreateWorkbench(OpenMindWorkspace workspace)
    {
        var openFile = new Button
        {
            Content = "打开文件", Classes = { "contentButton", "buttonSecondary", "buttonSmall" },
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        ToolTip.SetTip(openFile, "打开脑图文件（Ctrl+O）");
        openFile.Click += async (_, _) => await workspace.OpenDocumentAsync();
        var version = new TextBlock
        {
            Text = $"v{Version}", Classes = { "textMeta" }, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        ToolTip.SetTip(version, $"OpenMind 插件 {Version}");
        var toolbar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8,
            Children = { openFile, workspace.Header, version } };
        Grid.SetColumn(workspace.Header, 1);
        Grid.SetColumn(version, 2);
        var header = new Border { Child = toolbar, Padding = new Thickness(8, 2), BorderThickness = new Thickness(0, 0, 0, 1) };
        header[!Border.BorderBrushProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("BorderDefaultBrush");
        var page = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Children = { header, workspace } };
        Grid.SetRow(workspace, 1);
        page.AddHandler(InputElement.KeyDownEvent, workspace.RouteStandaloneHeaderKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        return page;
    }

    protected void ShowEditorWindow()
    {
        var workspace = new OpenMindWorkspace();
        var window = new ShellWindow
        {
            Title = $"OpenMind · v{Version}", Width = 1360, Height = 860, MinWidth = 980, MinHeight = 640,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, TitleContent = workspace.Header,
            PageContent = workspace, ShowThemeButton = false
        };
        using var icon = File.OpenRead(Path.Combine(Path.GetDirectoryName(typeof(OpenMindModule).Assembly.Location)!, "icon.png"));
        var logo = new Bitmap(icon);
        window.Icon = new WindowIcon(logo);
        window.TitleIcon = logo;
        workspace.InitializeSession(DataDirectory, ShowEditorWindow, window.Close, rememberWorkspace: false);
        window.SizeChanged += (_, _) => workspace.Header.MaxWidth = Math.Max(260, window.ClientSize.Width - 190);
        window.AddHandler(InputElement.KeyDownEvent, workspace.RouteStandaloneHeaderKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        var confirmed = false;
        var confirming = false;
        window.Closing += async (_, args) =>
        {
            if (confirmed || _stopping) return;
            args.Cancel = true;
            if (confirming) return;
            confirming = true;
            try
            {
                if (!await workspace.ConfirmCloseAsync()) return;
                confirmed = true;
                Dispatcher.UIThread.Post(window.Close);
            }
            finally { confirming = false; }
        };
        window.Closed += (_, _) =>
        {
            _windows.Remove(window);
            logo.Dispose();
        };
        _windows.Add(window, workspace);
        window.Show();
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _stopping = true;
            OnStopping();
            foreach (var (window, workspace) in _windows.ToArray())
            {
                workspace.SaveWorkspaceState();
                window.Close();
            }
        });
    }
}
