using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Snap;

internal sealed class SnapshotHotkeyDialog : Window
{
    private readonly Func<SnapshotHotkey, string?> validate;
    private readonly TextBlock _hint;
    private readonly TextBlock _error;

    internal SnapshotHotkeyDialog(SnapshotHotkeyAction action, Func<SnapshotHotkey, string?> validate)
    {
        this.validate = validate;
        Title = $"添加快捷键 · {SnapshotHotkeys.ActionTitle(action)}";
        Width = 380;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _hint = new TextBlock { Text = "按下要绑定的快捷键，例如 Ctrl+Alt+S。Esc 取消。", TextWrapping = TextWrapping.Wrap };
        _error = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false };
        _error.Foreground = Brushes.Salmon;
        var cancel = new Button { Content = "取消", IsCancel = true };
        cancel.Click += (_, _) => Close(null);
        var body = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 12,
            Children =
            {
                _hint,
                _error,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { cancel }
                }
            }
        };
        Content = body;
        AutomationProperties.SetName(this, "添加快捷键");
        AddHandler(KeyDownEvent, OnKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Opened += (_, _) => cancel.Focus();
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close(null);
            return;
        }
        if (e.Key is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
            return;
        var gesture = SnapshotHotkeyCapture.FromKeyEvent(e);
        if (gesture == null) return;
        e.Handled = true;
        var error = SnapshotHotkeys.TryParse(gesture, out var hotkey, out var invalid) ? validate(hotkey) : invalid ?? "快捷键无效。";
        if (error == null)
        {
            Close(SnapshotHotkeys.Format(hotkey));
            return;
        }
        _error.Text = error;
        _error.IsVisible = true;
    }
}
