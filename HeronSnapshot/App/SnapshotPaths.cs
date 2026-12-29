using System;
using System.IO;

namespace Snap;

internal static class SnapshotPaths
{
    internal const string TrayPipeName = "HeronSnapshot.Tray.Windows.v1";
    internal const string TrayExecutable = "HeronSnapshot.Tray.exe";
    internal const string StartupValueName = "HeronSnapshot";
    internal static System.Threading.Tasks.Task<string> OcrDirectoryAsync(System.Threading.CancellationToken token) =>
        System.Threading.Tasks.Task.FromResult(AppContext.BaseDirectory);
    internal const string StartupArgument = "--startup";
    internal static string Executable => Path.Combine(AppContext.BaseDirectory, "HeronSnapshot.exe");
    internal static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HeronSnapshot");
}
