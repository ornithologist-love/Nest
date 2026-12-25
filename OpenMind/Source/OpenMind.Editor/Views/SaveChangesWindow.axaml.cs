using OpenMind.MindView;
using OpenMind.ViewModels;
using AppWindow = Heron.ClientFramework.Shell.ShellWindow;

namespace OpenMind.Views;

public partial class SaveChangesWindow : AppWindow
{
    public SaveChangesWindow()
        : this(null)
    {
    }

    public SaveChangesWindow(string? documentName)
    {
        InitializeComponent();
        DataContext = new SaveChangesWindowViewModel(documentName);
    }

    private void SaveClicked(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e)
    {
        Close(MindMapSaveChangesDecision.Save);
    }

    private void DiscardClicked(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e)
    {
        Close(MindMapSaveChangesDecision.Discard);
    }

    private void CancelClicked(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e)
    {
        Close(MindMapSaveChangesDecision.Cancel);
    }
}
