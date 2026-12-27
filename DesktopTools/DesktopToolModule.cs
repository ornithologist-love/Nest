using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Heron.ClientFramework.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Heron.Plugins.DesktopTools;

/// <summary>Compiled into each plugin. The installed folder owns the app, the host only owns the page.</summary>
public abstract class DesktopToolModule(string id, string name, string title, string icon, int order) : IClientPluginModule
{
    private readonly List<IDisposable> registrations = [];
    private Bitmap? logo;
    private string DirectoryPath => Path.GetDirectoryName(GetType().Assembly.Location)!;
    private string Executable => Path.Combine(DirectoryPath, "App", name + ".exe");

    public void ConfigureServices(IServiceCollection services) { }

    public Task StartAsync(IClientPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || System.Runtime.InteropServices.RuntimeInformation.OSArchitecture !=
            System.Runtime.InteropServices.Architecture.X64) return Task.CompletedTask;
        if (!File.Exists(Executable)) throw new FileNotFoundException($"请重新导入完整的 {name} 插件包。", Executable);
        var primary = RegisterActions(context);
        registrations.Add(context.RegisterPage(new ClientPluginPage(id, title, icon, order, CreatePage)
        {
            SidebarAction = primary
        }));
        return Task.CompletedTask;
    }

    protected abstract ClientPluginCommand RegisterActions(IClientPluginContext context);
    protected abstract void AddControls(ToolPage page);

    protected ClientPluginCommand Command(IClientPluginContext context, string key, string title, params string[] args)
    {
        var command = new ClientPluginCommand(id + "." + key, title, token =>
        {
            token.ThrowIfCancellationRequested();
            return Run(args);
        });
        registrations.Add(context.RegisterCommand(command));
        return command;
    }

    protected Task Run(params string[] args)
    {
        Launch(args);
        return Task.CompletedTask;
    }

    protected void Launch(params string[] args)
    {
        var start = new ProcessStartInfo(Executable)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(Executable)!
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new InvalidOperationException($"无法启动 {name}。");
    }

    private Control CreatePage()
    {
        logo ??= new Bitmap(Path.Combine(DirectoryPath, "icon.png"));
        var page = new ToolPage(name, logo);
        AddControls(page);
        return page.View;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        for (var i = registrations.Count - 1; i >= 0; --i) registrations[i].Dispose();
        registrations.Clear();
        logo?.Dispose();
        logo = null;
        return Task.CompletedTask;
    }

    protected sealed class ToolPage
    {
        private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
        private readonly StackPanel rows = new() { Spacing = 12 };
        public ScrollViewer View { get; }

        public ToolPage(string name, Bitmap logo)
        {
            var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
            heading.Children.Add(new Image { Width = 48, Height = 48, Source = logo });
            heading.Children.Add(new TextBlock
            {
                Text = name, FontSize = 24, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center
            });
            var body = new StackPanel { Spacing = 24, MaxWidth = 620, Margin = new Thickness(32, 46) };
            body.Children.Add(heading);
            body.Children.Add(status);
            body.Children.Add(rows);
            View = new ScrollViewer { Content = body };
        }

        public void Row(string label, string description, string action, Func<Task> run, Control? input = null)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 18, RowSpacing = 10 };
            var info = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = label, FontWeight = FontWeight.SemiBold, FontSize = 15 });
            info.Children.Add(new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, Opacity = .73 });
            row.Children.Add(info);
            var button = new Button
            {
                Content = action, MinWidth = 106, MinHeight = 34,
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            button.Classes.Add("contentButton");
            button.Classes.Add(rows.Children.Count == 0 ? "buttonPrimary" : "buttonSecondary");
            button.Classes.Add("buttonMedium");
            async Task ExecuteAsync()
            {
                if (!button.IsEnabled) return;
                status.IsVisible = false;
                button.IsEnabled = false;
                try { await run(); }
                catch (OperationCanceledException) { }
                catch (Exception error)
                {
                    status.Text = error.Message;
                    status.IsVisible = true;
                    View.ScrollToHome();
                }
                finally { button.IsEnabled = true; }
            }
            button.Click += async (_, _) => await ExecuteAsync();
            if (input != null)
            {
                row.RowDefinitions = new RowDefinitions("Auto,Auto");
                Grid.SetColumnSpan(info, 2);
                Grid.SetRow(input, 1);
                Grid.SetRow(button, 1);
                row.Children.Add(input);
                input.KeyDown += async (_, args) =>
                {
                    if (args.Key != Avalonia.Input.Key.Enter) return;
                    args.Handled = true;
                    await ExecuteAsync();
                };
            }
            Grid.SetColumn(button, 1);
            row.Children.Add(button);
            rows.Children.Add(new Border
            {
                Child = row, Padding = new Thickness(18, 15), CornerRadius = new CornerRadius(10),
                BorderBrush = new SolidColorBrush(Color.FromArgb(66, 128, 132, 142)), BorderThickness = new Thickness(1)
            });
        }
    }
}
