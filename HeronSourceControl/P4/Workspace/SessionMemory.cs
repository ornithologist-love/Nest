using System.Text.Json;
using System.Text.Json.Serialization;

namespace HeronUAssetDiff;

internal sealed record WindowSessionState(
    int ActiveIndex,
    SessionTabState[] Tabs,
    string? TextFontName = null,
    string? PendingWorkspace = null,
    string? PendingViewMode = null,
    string? ChangelistFileViewMode = null,
    P4Bookmark[]? Bookmarks = null);

internal sealed record P4Bookmark(string Port, string User, string Workspace, string RelativePath, string Label, int Slot)
{
    internal bool Matches(P4WorkspaceRecord ws) => Port == ws.P4Port && Workspace == ws.Name &&
        User == (string.IsNullOrWhiteSpace(ws.P4User) ? ws.Owner : ws.P4User);
}

internal sealed record SessionTabState(int? Changelist = null, string? Workspace = null, string[]? DepotFiles = null,
    ChangelistSelectionState? FileSelection = null, P4WorkspaceConnection? Connection = null, string? SubmittedBy = null);

internal sealed record ChangelistSelectionState(string? SelectedPath, string? Category, string? Query, ComparisonFocus? Focus);

internal sealed record ComparisonFocus(string ObjectId, bool IsDiagnostic, string? RowKey);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(WindowSessionState))]
internal sealed partial class SessionJsonContext : JsonSerializerContext
{
}

internal sealed class SessionMemory(string path)
{
    private readonly object gate = new();
    private byte[]? lastSaved;

    internal WindowSessionState? Load()
    {
        lock (gate)
        {
            lastSaved = null;
            try
            {
                using var file = File.OpenRead(path);
                var state = JsonSerializer.Deserialize(file, SessionJsonContext.Default.WindowSessionState);
                if (state?.Tabs == null || state.Tabs.Any(tab => tab == null)) return null;

                var activeIndex = state.Tabs.Length == 0 || state.ActiveIndex < 0
                    ? -1
                    : Math.Clamp(state.ActiveIndex, 0, state.Tabs.Length - 1);
                state = state with { ActiveIndex = activeIndex };
                lastSaved = JsonSerializer.SerializeToUtf8Bytes(state, SessionJsonContext.Default.WindowSessionState);
                return state;
            }
            catch (Exception error) when (error is JsonException || IsStorageError(error))
            {
                return null;
            }
        }
    }

    internal void Save(WindowSessionState state)
    {
        lock (gate)
        {
            var content = JsonSerializer.SerializeToUtf8Bytes(state, SessionJsonContext.Default.WindowSessionState);
            if (lastSaved is { } previous && content.AsSpan().SequenceEqual(previous)) return;

            string? ownedTemporary = null;
            try
            {
                var target = Path.GetFullPath(path);
                var directory = Path.GetDirectoryName(target)!;
                Directory.CreateDirectory(directory);
                var temporary = Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    ownedTemporary = temporary;
                    file.Write(content);
                    file.Flush(flushToDisk: true);
                }

                File.Move(temporary, target, overwrite: true);
                ownedTemporary = null;
                lastSaved = content;
            }
            catch (Exception error) when (IsStorageError(error)) { }
            finally
            {
                if (ownedTemporary != null)
                {
                    try { File.Delete(ownedTemporary); }
                    catch (Exception error) when (IsStorageError(error)) { }
                }
            }
        }
    }

    private static bool IsStorageError(Exception error) => error is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or System.Security.SecurityException;
}
