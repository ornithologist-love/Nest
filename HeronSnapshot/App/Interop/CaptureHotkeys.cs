using System;
using System.Collections.Generic;
using System.Linq;
using Snap.Interop;

namespace Snap;

internal sealed class CaptureHotkeys : IDisposable
{
    private readonly nint window;
    private readonly Action<string> queue;
    private readonly List<Registration> registrations = new();
    private readonly object gate = new();
    private CaptureHotkey? captureHotkey;
    private bool disposed;

    internal CaptureHotkeys(nint window, Action<string> queue)
    {
        this.window = window;
        this.queue = queue;
    }

    internal string[] Apply(IReadOnlyDictionary<string, List<string>>? configured)
    {
        lock (gate)
        {
            if (disposed) return [];
            Unregister();
            var unavailable = new List<string>();
            int nextId = 1;
            foreach (var binding in SnapshotHotkeys.ResolveBindings(configured))
            {
                if (!Enabled(binding.Action)) continue;
                if (SnapshotHotkeys.IsLowLevelCaptureHotkey(binding.Hotkey))
                {
                    var hook = new CaptureHotkey(() => queue(SnapshotHotkeys.ActionCommand(binding.Action)));
                    if (hook.IsInstalled)
                    {
                        captureHotkey = hook;
                        registrations.Add(new Registration(binding, 0));
                        continue;
                    }
                    hook.Dispose();
                }
                int id = nextId++;
                if (RegisterHotKey(window, id, binding.Hotkey.RegisterModifiers, binding.Hotkey.VirtualKey))
                    registrations.Add(new Registration(binding, id));
                else unavailable.Add(SnapshotHotkeys.Format(binding.Hotkey));
            }
            return unavailable.ToArray();
        }
    }

    internal bool TryGetAction(int id, out SnapshotHotkeyAction action)
    {
        foreach (var registration in registrations)
        {
            if (registration.Id == id)
            {
                action = registration.Binding.Action;
                return true;
            }
        }
        action = default;
        return false;
    }

    internal string[] RegistrationsFor(SnapshotHotkeyAction action) =>
        registrations.Where(item => item.Binding.Action == action)
            .Select(item => SnapshotHotkeys.Format(item.Binding.Hotkey)).ToArray();

    private static bool Enabled(SnapshotHotkeyAction action) => action switch
    {
        SnapshotHotkeyAction.ToggleRecording => CaptureFeatures.Recording,
        SnapshotHotkeyAction.Capture or SnapshotHotkeyAction.Window or SnapshotHotkeyAction.Desktop or SnapshotHotkeyAction.ToggleCapture => CaptureFeatures.Screenshots,
        _ => false
    };

    private void Unregister()
    {
        foreach (var registration in registrations)
        {
            if (registration.Id != 0) UnregisterHotKey(window, registration.Id);
        }
        registrations.Clear();
        captureHotkey?.Dispose();
        captureHotkey = null;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            Unregister();
        }
    }

    private readonly record struct Registration(SnapshotHotkeyBinding Binding, int Id);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(nint hwnd, int id);
}
