using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace HeronUAssetDiff.Core;

public static class AssetDiffReport
{
    private static readonly AssetDiffReportJsonContext Json = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        Converters =
        {
            new JsonStringEnumConverter<ComparisonKind>(JsonNamingPolicy.SnakeCaseLower),
            new JsonStringEnumConverter<DiffImportance>(JsonNamingPolicy.SnakeCaseLower),
            new JsonStringEnumConverter<DiffSection>(JsonNamingPolicy.SnakeCaseLower),
            new JsonStringEnumConverter<AttachmentNodeKind>(JsonNamingPolicy.SnakeCaseLower),
            new JsonStringEnumConverter<AttachmentChangeKind>(JsonNamingPolicy.SnakeCaseLower),
            new JsonStringEnumConverter<AssetReferenceKind>(JsonNamingPolicy.SnakeCaseLower),
            new JsonStringEnumConverter<AssetReferenceEvidence>(JsonNamingPolicy.SnakeCaseLower),
            new JsonStringEnumConverter<AssetReferenceRisk>(JsonNamingPolicy.SnakeCaseLower),
        },
    });

    public static int Write(string leftPath, string rightPath, string reportPath, Action<string>? logError = null)
    {
        try
        {
            var left = AssetSnapshotReader.Read(leftPath);
            var right = AssetSnapshotReader.Read(rightPath);
            var analysis = AssetSnapshotComparer.Analyze(left, right);
            WriteNew(reportPath, new AssetDiffReportDocument(
                left.FilePath, right.FilePath,
                left.PackagePath, right.PackagePath,
                left.Actors, right.Actors,
                left.Issues, right.Issues,
                analysis.Objects,
                analysis.Summary,
                analysis.Attachments,
                analysis.ExternalReferences), Json.AssetDiffReportDocument);
            return left.Issues.Count != 0 || right.Issues.Count != 0 ||
                analysis.Objects.Any(item => item.Kind == ComparisonKind.Unavailable ||
                    item.Fields.Any(field => field.Kind == ComparisonKind.Unavailable)) ? 2 : 0;
        }
        catch (Exception error)
        {
            var message = error.GetBaseException().Message;
            try
            {
                WriteNew(reportPath, new AssetDiffReportError(message), Json.AssetDiffReportError);
            }
            catch (Exception writeError) when (writeError is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // The report path may be invalid or already belong to another run.
            }
            logError?.Invoke(message);
            return 1;
        }
    }

    private static void WriteNew<T>(string path, T report, JsonTypeInfo<T> jsonType)
    {
        var destination = Path.GetFullPath(path);
        var staging = Path.Combine(Path.GetDirectoryName(destination)!, $".heronuasset-report-{Guid.NewGuid():N}.tmp");
        var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write);
        try
        {
            using (stream)
                JsonSerializer.Serialize(stream, report, jsonType);
            File.Move(staging, destination);
        }
        finally
        {
            File.Delete(staging);
        }
    }
}

internal sealed record AssetDiffReportDocument(
    string Left,
    string Right,
    string? LeftPackagePath,
    string? RightPackagePath,
    IReadOnlyList<SnapshotActorContext> LeftActors,
    IReadOnlyList<SnapshotActorContext> RightActors,
    IReadOnlyList<string> LeftIssues,
    IReadOnlyList<string> RightIssues,
    IReadOnlyList<ObjectComparison> Objects,
    DiffSummary Summary,
    AttachmentComparison Attachments,
    IReadOnlyList<AssetReferenceChange> ExternalReferences);

internal sealed record AssetDiffReportError(string Error);

[JsonSerializable(typeof(AssetDiffReportDocument))]
[JsonSerializable(typeof(AssetDiffReportError))]
[JsonSerializable(typeof(string))]
internal sealed partial class AssetDiffReportJsonContext : JsonSerializerContext
{
}
