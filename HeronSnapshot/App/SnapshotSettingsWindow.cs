using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Heron.ClientControls.Localization;

namespace Snap;

internal sealed class SnapshotSettingsWindow : Window
{
    private readonly StackPanel body = new() { Margin = new Thickness(24), Spacing = 12 };
    private readonly StackPanel bindings = new() { Spacing = 12 };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly CheckBox capture = new() { Content = Tr("settings.enableCapture") };
    private readonly CheckBox recording = new() { Content = Tr("settings.enableRecording") };
    private readonly CheckBox startup = new() { Content = Tr("settings.startup") };
    private readonly ComboBox language = new() { MinWidth = 180, HorizontalAlignment = HorizontalAlignment.Left };
    private CaptureSettings settings = CaptureFeatures.Current;
    private bool changing;

    internal SnapshotSettingsWindow()
    {
        Title = Tr("settings.title");
        Width = 560;
        Height = 720;
        MinWidth = 420;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        using var stream = Avalonia.Platform.AssetLoader.Open(new Uri($"avares://{typeof(SnapshotSettingsWindow).Assembly.GetName().Name}/Assets/HeronSnapshot.png"));
        var logo = new Avalonia.Media.Imaging.Bitmap(stream);
        Icon = new WindowIcon(logo);
        Closed += (_, _) => logo.Dispose();
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        header.Children.Add(new Image { Source = logo, Width = 36, Height = 36 });
        header.Children.Add(new TextBlock { Text = "HeronSnapshot", FontSize = 24, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        body.Children.Add(header);
        body.Children.Add(new TextBlock
        {
            Text = Tr("settings.versionHint", typeof(SnapshotSettingsWindow).Assembly.GetName().Version!.ToString(3)),
            TextWrapping = TextWrapping.Wrap
        });
        body.Children.Add(capture);
        body.Children.Add(recording);
        body.Children.Add(startup);
        body.Children.Add(new TextBlock { Text = Tr("settings.language"), FontWeight = FontWeight.SemiBold });
        language.Items.Add(Tr("settings.language.system"));
        language.Items.Add("简体中文");
        language.Items.Add("English");
        language.SelectedIndex = LanguageIndex(settings.Language);
        language.SelectionChanged += async (_, _) =>
        {
            if (changing || language.SelectedIndex < 0) return;
            var next = LanguageValue(language.SelectedIndex);
            if (L10n.NormalizeSetting(settings.Language) == next) return;
            await SaveAsync(settings with { Language = next });
            if (!status.IsVisible) ShowStatus(Tr("settings.language.restart"));
        };
        body.Children.Add(language);
        body.Children.Add(new TextBlock { Text = Tr("settings.hotkeys"), FontSize = 18, FontWeight = FontWeight.SemiBold });
        body.Children.Add(new TextBlock { Text = Tr("settings.hotkeys.hint"), TextWrapping = TextWrapping.Wrap });
        body.Children.Add(status);
        var reset = new Button { Content = Tr("settings.hotkeys.reset"), HorizontalAlignment = HorizontalAlignment.Left };
        reset.Click += async (_, _) => await SaveAsync(settings with { Hotkeys = SnapshotHotkeys.DefaultConfiguration() });
        body.Children.Add(reset);
        body.Children.Add(bindings);
        Content = new ScrollViewer { Content = body, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };

        capture.IsChecked = settings.Screenshots;
        recording.IsChecked = settings.Recording;
        capture.Click += async (_, _) => await SaveAsync(settings with { Screenshots = capture.IsChecked == true });
        recording.Click += async (_, _) => await SaveAsync(settings with { Recording = recording.IsChecked == true });
        try { startup.IsChecked = SnapshotStartup.IsRegistered(); }
        catch (Exception error) { ShowStatus(Tr("settings.startup.readFailed", error.Message)); }
        startup.Click += (_, _) =>
        {
            var enabled = startup.IsChecked == true;
            try { SnapshotStartup.Set(enabled); ShowStatus(null); }
            catch (Exception error) { startup.IsChecked = !enabled; ShowStatus(Tr("settings.startup.writeFailed", error.Message)); }
        };
        RefreshBindings();
        Opened += async (_, _) => await UpdateTrayAsync();
    }

    private static int LanguageIndex(string? setting) => L10n.NormalizeSetting(setting) switch
    {
        TextCatalog.ChineseSimplified => 1,
        TextCatalog.English => 2,
        _ => 0
    };

    private static string LanguageValue(int index) => index switch
    {
        1 => TextCatalog.ChineseSimplified,
        2 => TextCatalog.English,
        _ => TextCatalog.SystemLanguage
    };

    private void RefreshBindings()
    {
        bindings.Children.Clear();
        var configured = SnapshotHotkeys.ResolveConfiguration(settings.Hotkeys);
        foreach (var action in SnapshotHotkeys.Actions)
        {
            var id = SnapshotHotkeys.ActionId(action);
            var row = new StackPanel { Spacing = 5 };
            row.Children.Add(new TextBlock { Text = SnapshotHotkeys.ActionTitle(action), FontWeight = FontWeight.SemiBold });
            row.Children.Add(new TextBlock { Text = SnapshotHotkeys.ActionDescription(action) });
            var keys = new WrapPanel();
            foreach (var gesture in configured[id])
            {
                var remove = new Button { Content = gesture + "  ×", Margin = new Thickness(0, 0, 6, 6) };
                Avalonia.Automation.AutomationProperties.SetName(remove, Tr("settings.hotkeys.remove", gesture));
                remove.Click += async (_, _) =>
                {
                    var updated = SnapshotHotkeys.ResolveConfiguration(settings.Hotkeys);
                    updated[id].Remove(gesture);
                    await SaveAsync(settings with { Hotkeys = updated });
                };
                keys.Children.Add(remove);
            }
            var add = new Button { Content = Tr("settings.hotkeys.add"), Margin = new Thickness(0, 0, 6, 6) };
            add.Click += async (_, _) => await AddHotkeyAsync(action);
            keys.Children.Add(add);
            row.Children.Add(keys);
            bindings.Children.Add(row);
        }
    }

    private async Task AddHotkeyAsync(SnapshotHotkeyAction action)
    {
        if (changing) return;
        SetChanging(true);
        var id = SnapshotHotkeys.ActionId(action);
        var updated = SnapshotHotkeys.ResolveConfiguration(settings.Hotkeys);
        try
        {
            // Release our registrations while capturing keys so the input reaches this window.
            var error = await CaptureTray.SendSettingsCommandAsync("pause-hotkeys");
            if (error != null) throw new InvalidOperationException(error);
            var dialog = new SnapshotHotkeyDialog(action, hotkey =>
            {
                var canonical = SnapshotHotkeys.Format(hotkey);
                if (updated[id].Contains(canonical)) return Tr("settings.hotkeys.duplicate");
                updated[id].Add(canonical);
                var valid = SnapshotHotkeys.TryValidate(updated, out var conflict);
                updated[id].Remove(canonical);
                return valid ? null : conflict;
            });
            var gesture = await dialog.ShowDialog<string?>(this);
            if (gesture != null)
            {
                updated[id].Add(gesture);
                Commit(settings with { Hotkeys = updated });
            }
            ShowStatus(null);
        }
        catch (Exception error) { ShowStatus(Tr("settings.hotkeys.addFailed", error.Message)); }
        finally
        {
            await RestoreHotkeysAsync();
            SetChanging(false);
        }
    }

    private async Task SaveAsync(CaptureSettings next)
    {
        if (changing) return;
        SetChanging(true);
        try
        {
            Commit(next);
            await UpdateTrayAsync();
        }
        catch (Exception error)
        {
            capture.IsChecked = settings.Screenshots;
            recording.IsChecked = settings.Recording;
            language.SelectedIndex = LanguageIndex(settings.Language);
            ShowStatus(Tr("settings.saveFailed", error.Message));
        }
        finally { SetChanging(false); }
    }

    private void Commit(CaptureSettings next)
    {
        CaptureSettingsStore.Save(next);
        settings = CaptureFeatures.Current = next;
        RefreshBindings();
    }

    private async Task UpdateTrayAsync()
    {
        try { ShowStatus(await CaptureTray.SendSettingsCommandAsync("reload-settings")); }
        catch (Exception error) { ShowStatus(Tr("settings.trayApplyFailed", error.Message)); }
    }

    private async Task RestoreHotkeysAsync()
    {
        try { if (await CaptureTray.SendSettingsCommandAsync("resume-hotkeys") is { } error) ShowStatus(error); }
        catch (Exception error) { ShowStatus(Tr("settings.trayResumeFailed", error.Message)); }
    }

    private void SetChanging(bool value)
    {
        changing = value;
        body.IsEnabled = !value;
    }

    private void ShowStatus(string? text)
    {
        status.Text = text;
        status.IsVisible = text != null;
    }
}
