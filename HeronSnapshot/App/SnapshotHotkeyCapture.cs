using System.Collections.Generic;
using Avalonia.Input;

namespace Snap;

internal static class SnapshotHotkeyCapture
{
    public static string? FromKeyEvent(KeyEventArgs keyEvent)
    {
        if (keyEvent.Key is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
            return null;

        var name = keyEvent.Key switch
        {
            Key.Return => "Enter",
            Key.Back => "Backspace",
            Key.Escape => "Esc",
            Key.Snapshot => "PrintScreen",
            _ => keyEvent.Key.ToString()
        };
        var parts = new List<string>(5);
        if (keyEvent.KeyModifiers.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
        if (keyEvent.KeyModifiers.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (keyEvent.KeyModifiers.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (keyEvent.KeyModifiers.HasFlag(KeyModifiers.Meta)) parts.Add("Win");
        parts.Add(name);
        return string.Join("+", parts);
    }
}
