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
        Title = Tr("hotkeys.addTitle", SnapshotHotkeys.ActionTitle(action));
        Width = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _hint = new TextBlock { Text = Tr("hotkeys.addHint"), TextWrapping = TextWrapping.Wrap };
        _error = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false };
        _error.Foreground = Brushes.Salmon;
        var cancel = new Button { Content = Tr("hotkeys.cancel"), IsCancel = true };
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
        AutomationProperties.SetName(this, Tr("hotkeys.addAutomation"));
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
        var error = SnapshotHotkeys.TryParse(gesture, out var hotkey, out var invalid) ? validate(hotkey) : invalid ?? Tr("hotkeys.invalid");
        if (error == null)
        {
            Close(SnapshotHotkeys.Format(hotkey));
            return;
        }
        _error.Text = error;
        _error.IsVisible = true;
    }
}
