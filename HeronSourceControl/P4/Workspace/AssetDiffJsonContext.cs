using System.Text.Json.Serialization;

namespace HeronUAssetDiff;

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(List<P4WorkspaceRecord>))]
[JsonSerializable(typeof(LaunchRequest))]
[JsonSerializable(typeof(TextProfileEntry))]
internal sealed partial class AssetDiffJsonContext : JsonSerializerContext
{
}

internal sealed record LaunchRequest(Guid Id, string[] Arguments);

internal sealed record TextProfileEntry(
    [property: JsonPropertyName("pid")] int Pid,
    [property: JsonPropertyName("phase")] string Phase,
    [property: JsonPropertyName("elapsedMs")] double ElapsedMs,
    [property: JsonPropertyName("modelMs")] double? ModelMs);
