using System.Collections.Specialized;
using global::Avalonia.Controls;
using global::Avalonia.Input;
using global::Avalonia.Interactivity;
using Heron.ClientControls.Localization;
using OpenMind.ViewModels;
using NativeMenuItem = global::Avalonia.Controls.MenuItem;
using OutlineToolTip = global::Avalonia.Controls.ToolTip;

namespace OpenMind.Views;

public partial class TitleBarLeftAddOn : UserControl
{
    private MainWindowViewModel? _viewModel;

    public event EventHandler? FindRequested;

    public event EventHandler? CenterRootRequested;

    public event EventHandler? ZoomOutRequested;

    public event EventHandler? ZoomInRequested;

    public event EventHandler? ResetZoomRequested;

    public Control FileMenuTourTarget => FileMenuItem;

    internal void UseHostTabs()
    {
        TabsBar.IsVisible = false;
        NewWindowItem.IsVisible = false;
        CloseItem.IsVisible = false;
    }

    internal event EventHandler? TopicInspectorRequested;
    private void TopicInspector_Click(object? sender, RoutedEventArgs e) => TopicInspectorRequested?.Invoke(this, EventArgs.Empty);

    public TitleBarLeftAddOn()
    {
        InitializeComponent();
        WireViewActions();
        ApplyPlatformInputGestures();
        RefreshLanguageChecks();
        DataContextChanged += (_, _) => WireViewModel(DataContext as MainWindowViewModel);
    }

    private void LanguageSystem_Click(object? sender, RoutedEventArgs e) => ChooseLanguage(TextCatalog.SystemLanguage);
    private void LanguageChinese_Click(object? sender, RoutedEventArgs e) => ChooseLanguage(TextCatalog.ChineseSimplified);
    private void LanguageEnglish_Click(object? sender, RoutedEventArgs e) => ChooseLanguage(TextCatalog.English);

    private void ChooseLanguage(string setting)
    {
        LanguageSettings.Write(L10n.DataDirectory ?? _viewModel?.DataDirectory, setting);
        RefreshLanguageChecks();
        _viewModel?.ShowMessage(Tr("settings.restart"));
    }

    private void RefreshLanguageChecks()
    {
        var setting = LanguageSettings.Read(L10n.DataDirectory ?? _viewModel?.DataDirectory);
        LanguageSystemItem.IsChecked = setting == TextCatalog.SystemLanguage;
        LanguageChineseItem.IsChecked = setting == TextCatalog.ChineseSimplified;
        LanguageEnglishItem.IsChecked = setting == TextCatalog.English;
    }

    private void WireViewActions()
    {
        FindItem.Click += (_, e) => RaiseViewAction(FindRequested, e);
        CenterRootItem.Click += (_, e) => RaiseViewAction(CenterRootRequested, e);
        ZoomOutItem.Click += (_, e) => RaiseViewAction(ZoomOutRequested, e);
        ZoomInItem.Click += (_, e) => RaiseViewAction(ZoomInRequested, e);
        ResetZoomItem.Click += (_, e) => RaiseViewAction(ResetZoomRequested, e);
    }

    private void RaiseViewAction(EventHandler? handler, RoutedEventArgs e)
    {
        handler?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }

    private void WireViewModel(MainWindowViewModel? viewModel)
    {
        if (_viewModel is not null)
        {
            _viewModel.RecentFiles.CollectionChanged -= HandleRecentFilesChanged;
        }

        _viewModel = viewModel;
        if (_viewModel is not null)
        {
            _viewModel.RecentFiles.CollectionChanged += HandleRecentFilesChanged;
        }

        RebuildRecentMenu();
    }

    private void HandleRecentFilesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RebuildRecentMenu();
    }

    private void RebuildRecentMenu()
    {
        RecentFilesMenu.Items.Clear();
        if (_viewModel is null || _viewModel.RecentFiles.Count == 0)
        {
            RecentFilesMenu.Items.Add(new NativeMenuItem
            {
                Header = Tr("files.noRecent"),
                IsEnabled = false
            });
            return;
        }

        foreach (var file in _viewModel.RecentFiles)
        {
            var item = new NativeMenuItem
            {
                Header = file.DisplayName,
                DataContext = file
            };
            item.Click += RecentFileClicked;
            OutlineToolTip.SetTip(item, file.FilePath);
            RecentFilesMenu.Items.Add(item);
        }
    }

    private void ApplyPlatformInputGestures()
    {
        NewDocumentItem.InputGesture = CreateCommandGesture(Key.N);
        NewWindowItem.InputGesture = CreateCommandGesture(Key.N, KeyModifiers.Shift);
        OpenDocumentItem.InputGesture = CreateCommandGesture(Key.O);
        ImportDocumentItem.InputGesture = CreateCommandGesture(Key.I, KeyModifiers.Shift);
        OpenFolderItem.InputGesture = CreateCommandGesture(Key.K);
        SaveItem.InputGesture = CreateCommandGesture(Key.S);
        SaveAsItem.InputGesture = CreateCommandGesture(Key.S, KeyModifiers.Shift);
        CloseTabItem.InputGesture = CreateCommandGesture(Key.W);
        CloseItem.InputGesture = OperatingSystem.IsMacOS()
            ? CreateCommandGesture(Key.W, KeyModifiers.Shift)
            : KeyGesture.Parse("Alt+F4");
        UndoItem.InputGesture = CreateCommandGesture(Key.Z);
        RedoItem.InputGesture = OperatingSystem.IsMacOS()
            ? CreateCommandGesture(Key.Z, KeyModifiers.Shift)
            : CreateCommandGesture(Key.Y);
        CopyMarkdownItem.InputGesture = CreateCommandGesture(Key.C, KeyModifiers.Shift);
        ToggleWorkspacePaneItem.InputGesture = CreateCommandGesture(Key.B);
        CenterRootItem.InputGesture = CreateCommandGesture(Key.L);
        ZoomOutItem.InputGesture = CreateCommandGesture(Key.OemMinus);
        ZoomInItem.InputGesture = CreateCommandGesture(Key.OemPlus);
        ResetZoomItem.InputGesture = CreateCommandGesture(Key.D0);
    }

    private static KeyGesture CreateCommandGesture(Key key, KeyModifiers extraModifiers = KeyModifiers.None)
    {
        var commandModifier = OperatingSystem.IsMacOS()
            ? KeyModifiers.Meta
            : KeyModifiers.Control;
        return new KeyGesture(key, commandModifier | extraModifiers);
    }

    private async void RecentFileClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not NativeMenuItem { DataContext: RecentFileItem recentFile }
            || _viewModel is null)
        {
            return;
        }

        await _viewModel.OpenRecentFileAsync(recentFile.FilePath);
        e.Handled = true;
    }
}
