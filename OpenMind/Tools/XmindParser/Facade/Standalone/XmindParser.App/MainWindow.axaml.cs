using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;

namespace XmindParser.App;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    private void OnThemeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox combo && Application.Current != null)
        {
            Application.Current.RequestedThemeVariant = combo.SelectedIndex == 1
                ? ThemeVariant.Dark
                : ThemeVariant.Light;
        }
    }
}
