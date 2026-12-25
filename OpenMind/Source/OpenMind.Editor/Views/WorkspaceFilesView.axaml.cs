using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenMind.ViewModels;

namespace OpenMind.Views;

public partial class WorkspaceFilesView : UserControl
{
    public WorkspaceFilesView()
    {
        InitializeComponent();
    }
    private async void OpenRecentClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: RecentFileItem file } && DataContext is MainWindowViewModel vm)
            await vm.OpenRecentFileAsync(file.FilePath);
    }
}
