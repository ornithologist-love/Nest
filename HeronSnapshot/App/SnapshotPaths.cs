using System;
using System.IO;

namespace Snap;

internal static class SnapshotPaths
{
    internal const string StartupArgument = "--startup";
    internal static string Executable => Path.Combine(AppContext.BaseDirectory, "HeronSnapshot.exe");
    internal static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HeronSnapshot");
}
