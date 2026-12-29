using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Snap;

internal sealed class SnapshotSettingsWindow : Window
{
    private readonly StackPanel body = new() { Margin = new Thickness(24), Spacing = 12 };
    private readonly StackPanel bindings = new() { Spacing = 12 };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly CheckBox capture = new() { Content = "启用截图" };
    private readonly CheckBox recording = new() { Content = "启用录屏" };
    private readonly CheckBox startup = new() { Content = "登录 Windows 后启动托盘，不打开窗口" };
    private CaptureSettings settings = CaptureFeatures.Current;
    private bool changing;

    internal SnapshotSettingsWindow()
    {
        Title = "HeronSnapshot 设置";
        Width = 560;
        Height = 680;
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
            Text = $"版本 {typeof(SnapshotSettingsWindow).Assembly.GetName().Version!.ToString(3)} · 平时只驻留托盘；没有窗口或录屏时，会退出工作进程以释放内存。",
            TextWrapping = TextWrapping.Wrap
        });
        body.Children.Add(capture);
        body.Children.Add(recording);
        body.Children.Add(startup);
        body.Children.Add(new TextBlock { Text = "全局快捷键", FontSize = 18, FontWeight = FontWeight.SemiBold });
        body.Children.Add(new TextBlock { Text = "每个动作可添加多个组合键。功能关闭时，对应动作不会注册。", TextWrapping = TextWrapping.Wrap });
        body.Children.Add(status);
        var reset = new Button { Content = "恢复默认快捷键", HorizontalAlignment = HorizontalAlignment.Left };
        reset.Click += async (_, _) => await SaveAsync(settings with { Hotkeys = SnapshotHotkeys.DefaultConfiguration() });
        body.Children.Add(reset);
        body.Children.Add(bindings);
        Content = new ScrollViewer { Content = body, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };

        capture.IsChecked = settings.Screenshots;
        recording.IsChecked = settings.Recording;
        capture.Click += async (_, _) => await SaveAsync(settings with { Screenshots = capture.IsChecked == true });
        recording.Click += async (_, _) => await SaveAsync(settings with { Recording = recording.IsChecked == true });
        try { startup.IsChecked = SnapshotStartup.IsRegistered(); }
        catch (Exception error) { ShowStatus("无法读取开机启动状态：" + error.Message); }
        startup.Click += (_, _) =>
        {
            var enabled = startup.IsChecked == true;
            try { SnapshotStartup.Set(enabled); ShowStatus(null); }
            catch (Exception error) { startup.IsChecked = !enabled; ShowStatus("设置开机启动失败：" + error.Message); }
        };
        RefreshBindings();
        Opened += async (_, _) => await UpdateTrayAsync();
    }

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
                Avalonia.Automation.AutomationProperties.SetName(remove, "移除 " + gesture);
                remove.Click += async (_, _) =>
                {
                    var updated = SnapshotHotkeys.ResolveConfiguration(settings.Hotkeys);
                    updated[id].Remove(gesture);
                    await SaveAsync(settings with { Hotkeys = updated });
                };
                keys.Children.Add(remove);
            }
            var add = new Button { Content = "添加快捷键…", Margin = new Thickness(0, 0, 6, 6) };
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
                if (updated[id].Contains(canonical)) return "该动作已使用此快捷键。";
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
        catch (Exception error) { ShowStatus("无法添加快捷键：" + error.Message); }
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
            ShowStatus("无法保存设置：" + error.Message);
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
        catch (Exception error) { ShowStatus("无法将设置应用到托盘：" + error.Message); }
    }

    private async Task RestoreHotkeysAsync()
    {
        try { if (await CaptureTray.SendSettingsCommandAsync("resume-hotkeys") is { } error) ShowStatus(error); }
        catch (Exception error) { ShowStatus("无法恢复托盘快捷键：" + error.Message); }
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
