using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Snap;

internal sealed record CaptureSettings
{
    public bool Screenshots { get; init; } = true;
    public bool Recording { get; init; } = true;
    public Dictionary<string, List<string>>? Hotkeys { get; init; }
    public string? Language { get; init; }
}

internal static class CaptureSettingsStore
{
    private static string SettingsFile => Path.Combine(SnapshotPaths.DataDirectory, "settings.json");

    internal static CaptureSettings Load()
    {
        try
        {
            using var input = new FileStream(SettingsFile, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize(input, CaptureSettingsJson.Default.CaptureSettings) ?? new();
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
        catch (JsonException) { return new(); }
    }

    internal static void Save(CaptureSettings settings) => Save(SettingsFile, settings);

    private static void Save(string path, CaptureSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Create(temp)) JsonSerializer.Serialize(stream, settings, CaptureSettingsJson.Default.CaptureSettings);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, PropertyNameCaseInsensitive = true, WriteIndented = true)]
[JsonSerializable(typeof(CaptureSettings))]
internal sealed partial class CaptureSettingsJson : JsonSerializerContext;
