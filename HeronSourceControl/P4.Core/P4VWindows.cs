using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace HeronUAssetDiff;

// P4VC runs its windows in a separate p4v.exe. The launcher can exit with code 0
// even when that process dies. Only inspect P4V windows on the current desktop.
internal readonly record struct P4VWindows(nint Pending, nint Submit)
{
    public static P4VWindows Find(P4WorkspaceConnection connection, int number)
    {
        var ids = new HashSet<int>();
        foreach (var process in Process.GetProcessesByName("p4v"))
        {
            using (process) ids.Add(process.Id);
        }
        if (ids.Count == 0) return default;

        var title = new StringBuilder(1024);
        nint pending = 0, submit = 0;
        var change = number == 0 ? "default" : number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        EnumWindows((handle, _) =>
        {
            GetWindowThreadProcessId(handle, out var id);
            if (!ids.Contains(id) || !IsWindowVisible(handle) || GetWindowText(handle, title, title.Capacity) == 0)
                return true;
            var text = title.ToString();
            // Pending Changelists - client,  port,  user
            // Submit Changelist: 42 (client,  port,  user)
            if (text.StartsWith("Pending Changelists", StringComparison.OrdinalIgnoreCase) || text.StartsWith("待处理"))
            {
                var split = text.IndexOf(" - ", StringComparison.Ordinal);
                if (split >= 0 && Matches(text[(split + 3)..], connection)) pending = handle;
            }
            else if (text.StartsWith("Submit Changelist", StringComparison.OrdinalIgnoreCase) || text.StartsWith("提交"))
            {
                var split = text.IndexOf(" (", StringComparison.Ordinal);
                if (split >= 0 && text.EndsWith(')') && text[..split].EndsWith(" " + change, StringComparison.Ordinal)
                    && Matches(text[(split + 2)..^1], connection)) submit = handle;
            }
            return pending == 0 || submit == 0;
        }, 0);
        return new(pending, submit);
    }

    static bool Matches(string caption, P4WorkspaceConnection connection)
    {
        var parts = caption.Split(',', StringSplitOptions.TrimEntries);
        return parts.Length == 3 && parts[0] == connection.Client &&
            (connection.Port == null || parts[1].Equals(connection.Port, StringComparison.OrdinalIgnoreCase)) &&
            (connection.User == null || parts[2] == connection.User);
    }

    public static bool HasActiveWindow(nint pending)
    {
        if (pending == 0 || !IsWindowVisible(pending) || IsIconic(pending)) return false;
        GetWindowThreadProcessId(pending, out var owner);
        GetWindowThreadProcessId(GetForegroundWindow(), out var active);
        return owner != 0 && active == owner;
    }

    public static void Activate(nint window)
    {
        if (IsIconic(window)) ShowWindowAsync(window, 9); // SW_RESTORE
        SetForegroundWindow(window);
    }

    delegate bool WindowCallback(nint handle, nint state);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool EnumWindows(WindowCallback callback, nint state);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out int process);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(nint window, StringBuilder text, int length);
    [DllImport("user32.dll")] static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(nint window, int command);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint window);
}
