using System;
using System.IO;
using Microsoft.Win32;

namespace Snap;

internal static class SnapshotStartup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = SnapshotPaths.StartupValueName;

    internal static bool IsRegistered()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string;
    }

    internal static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (!enabled) { key.DeleteValue(ValueName, throwOnMissingValue: false); return; }
        var executable = SnapshotPaths.Executable;
        if (!File.Exists(executable)) throw new FileNotFoundException(Tr("settings.startup.missingApp"), executable);
        key.SetValue(ValueName, $"\"{executable}\" {SnapshotPaths.StartupArgument}", RegistryValueKind.String);
    }
}
