using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Heron.ClientFramework.Shell;
using OpenMind.ViewModels;

namespace OpenMind.Views;

internal sealed class MainWindow : ShellWindow
{
    private bool _confirmedClose;
    private bool _confirmingClose;

    public MainWindow(string dataDirectory, IReadOnlyList<string>? paths, bool rememberWorkspace, bool showInspector)
    {
        Width = 1360;
        Height = 860;
        MinWidth = 980;
        MinHeight = 640;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowThemeButton = true;
        var workspace = new OpenMindWorkspace();
        workspace.InitializeSession(dataDirectory, () => Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
            { WorkingDirectory = AppContext.BaseDirectory, ArgumentList = { "--new-window" } }), Close, paths, rememberWorkspace);
        DataContext = workspace.DataContext;
        if (showInspector) _ = workspace.ShowTopicInspectorWhenReadyAsync();
        Bind(TitleProperty, new Avalonia.Data.Binding(nameof(MainWindowViewModel.WindowTitle)));
        TitleContent = workspace.Header;
        PageContent = workspace;
        SizeChanged += (_, _) => workspace.Header.MaxWidth = Math.Max(260, ClientSize.Width - 275);
        AddHandler(KeyDownEvent, workspace.RouteStandaloneHeaderKey, RoutingStrategies.Tunnel);
        Closing += async (_, args) =>
        {
            if (_confirmedClose) return;
            args.Cancel = true;
            if (_confirmingClose) return;
            _confirmingClose = true;
            try
            {
                if (!await workspace.ConfirmCloseAsync()) return;
                _confirmedClose = true;
                Dispatcher.UIThread.Post(Close);
            }
            finally { _confirmingClose = false; }
        };
    }

}
