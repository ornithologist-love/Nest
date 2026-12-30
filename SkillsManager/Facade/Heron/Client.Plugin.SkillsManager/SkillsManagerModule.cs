using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using FluentIcons.Common;
using Heron.ClientFramework.Abstractions;
using Heron.ClientFramework.Shell;
using Microsoft.Extensions.DependencyInjection;
using SkillsManager;
using Glyph = FluentIcons.Common.Icon;

namespace Heron.Plugins.SkillsManager;

public sealed class SkillsManagerModule : IClientPluginModule
{
    private static readonly string Version = ReadVersion();
    private readonly Dictionary<Window, SkillsWorkbench> _windows = [];
    private SkillsWorkbench? _pageWorkbench;
    private IDisposable? _page;
    private IDisposable? _openWindow;

    public void ConfigureServices(IServiceCollection services) { }

    public Task StartAsync(IClientPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) return Task.CompletedTask;

        var open = new ClientPluginCommand("heron.skills-manager.new-window", L10n.Tr("app.command.newWindow"), token =>
            Dispatcher.UIThread.InvokeAsync(ShowStandaloneWindow, DispatcherPriority.Normal, token).GetTask());
        _openWindow = context.RegisterCommand(open);
        _page = context.RegisterPage(new ClientPluginPage(
            "heron.skills-manager",
            "Skills",
            "PuzzlePiece",
            63,
            CreatePage)
        {
            SidebarAction = open,
            TryReleaseView = _ =>
            {
                if (_pageWorkbench is not { } workbench) return true;
                workbench.PersistState();
                if (workbench.IsBusy || workbench.HasUnsavedDrafts) return false;
                _pageWorkbench = null;
                return true;
            }
        });
        return Task.CompletedTask;
    }

    private static string ReadVersion()
    {
        using var stream = typeof(SkillsManagerModule).Assembly.GetManifestResourceStream("SkillsManager.PluginManifest.json")!;
        using var manifest = JsonDocument.Parse(stream);
        return manifest.RootElement.GetProperty("version").GetString()!;
    }

    private Control CreatePage()
    {
        var workbench = _pageWorkbench = new SkillsWorkbench(embeddedChrome: true, versionText: $"v{Version}", onOpenNewWindow: ShowStandaloneWindow);
        _ = workbench.RefreshAsync();
        return workbench;
    }

    private void ShowStandaloneWindow()
    {
        var workbench = new SkillsWorkbench(embeddedChrome: false);
        var window = new ShellWindow
        {
            Title = L10n.Tr("app.windowTitleVersion", Version),
            Width = 1180,
            Height = 780,
            MinWidth = 780,
            MinHeight = 500,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ShowThemeButton = false,
            TitleContent = workbench.CreateStandaloneTitleContent(),
            TitleBarActions = workbench.CreateStandaloneTitleActions(),
            FooterContent = workbench.FooterLeading,
            FooterTrailingContent = workbench.FooterTrailing,
            OverlayContent = workbench.ToastOverlay,
            PageContent = workbench
        };
        window.Styles.Add(SkillsWorkbench.CreateWorkbenchStyle());
        using var icon = File.OpenRead(Path.Combine(Path.GetDirectoryName(typeof(SkillsManagerModule).Assembly.Location)!, "icon.png"));
        var logo = new Avalonia.Media.Imaging.Bitmap(icon);
        window.Icon = new WindowIcon(logo);
        window.TitleIcon = logo;

        var confirmed = false;
        var confirming = false;
        window.Closing += async (_, args) =>
        {
            workbench.PersistState();
            if (confirmed || _page is null || (!workbench.IsBusy && !workbench.HasUnsavedDrafts)) return;
            args.Cancel = true;
            if (confirming || workbench.IsBusy) return;
            confirming = true;
            try
            {
                if (await workbench.ConfirmCloseAsync())
                {
                    confirmed = true;
                    Dispatcher.UIThread.Post(window.Close);
                }
            }
            finally { confirming = false; }
        };
        window.Opened += async (_, _) => await workbench.RefreshAsync();
        window.Closed += (_, _) =>
        {
            _windows.Remove(window);
            logo.Dispose();
        };
        _windows.Add(window, workbench);
        window.Show();
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _pageWorkbench?.PersistState();
            _pageWorkbench = null;
            _page?.Dispose();
            _page = null;
            _openWindow?.Dispose();
            _openWindow = null;
            foreach (var (window, workbench) in _windows.ToArray())
            {
                workbench.PersistState();
                window.Close();
            }
        });
    }
}
