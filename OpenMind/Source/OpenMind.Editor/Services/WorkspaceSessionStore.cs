using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia;
using OpenMind.MindView;

namespace OpenMind.Services;

// Session metadata only: never contains document contents, edits, or recovery drafts.
internal sealed class WorkspaceSessionStore(string directory)
{
    internal static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly string _path = Path.GetFullPath(Path.Combine(directory, "workspace-session.json"));
    internal sealed record OpenTabs(string[] Paths, string? ActivePath, string? LastDirectory);
    internal sealed record Viewport(double Zoom, double X, double Y)
    {
        internal bool IsValid => double.IsFinite(Zoom) && Zoom > 0 && double.IsFinite(X) && double.IsFinite(Y);
        internal MindMapViewportState ToState() => new(Zoom, new Vector(X, Y));
    }
    internal sealed record Snapshot(OpenTabs? Tabs, Dictionary<string, Viewport>? Views);

    internal Snapshot Read()
    {
        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return stream.Length > 1024 * 1024 ? new(null, null) : JsonSerializer.Deserialize<Snapshot>(stream) ?? new(null, null);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return new(null, null); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Serilog.Log.Warning(error, "Unable to read OpenMind workspace session");
            return new(null, null);
        }
    }

    internal bool Save(OpenTabs? tabs, IReadOnlyDictionary<string, Viewport> changed)
    {
        var key = OperatingSystem.IsWindows() ? _path.ToUpperInvariant() : _path;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        using var mutex = new Mutex(false, "OpenMind.Workspace." + hash);
        try { if (!mutex.WaitOne(TimeSpan.FromMilliseconds(250))) return false; }
        catch (AbandonedMutexException) { }
        try
        {
            var previous = Read();
            var views = new Dictionary<string, Viewport>(PathComparer);
            // New entries win; keep enough view history to reopen recently closed documents as well.
            foreach (var pair in changed.Reverse().Take(128)) views[pair.Key] = pair.Value;
            foreach (var pair in previous.Views ?? [])
            {
                if (views.Count >= 128) break;
                if (pair.Value is { IsValid: true }) views.TryAdd(pair.Key, pair.Value);
            }
            var data = new Snapshot(tabs ?? previous.Tabs, views);
            var folder = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(folder);
            var staging = Path.Combine(folder, Path.GetRandomFileName());
            try
            {
                using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    JsonSerializer.Serialize(stream, data);
                File.Move(staging, _path, overwrite: true);
            }
            finally { File.Delete(staging); }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Serilog.Log.Warning(error, "Unable to save OpenMind workspace session");
            return false;
        }
        finally { mutex.ReleaseMutex(); }
    }
}
