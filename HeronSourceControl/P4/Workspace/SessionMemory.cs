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
[JsonSerializable(typeof(PendingPreferences))]
internal sealed partial class SessionJsonContext : JsonSerializerContext
{
}

internal sealed record PendingPreferences(bool FoldersVisible = false, bool List = false, bool Expanded = false,
    Dictionary<string, bool>? Overrides = null);

internal sealed class SessionMemory(string path) : SessionMemory<WindowSessionState>(path, SessionJsonContext.Default.WindowSessionState)
{
    protected override WindowSessionState? Normalize(WindowSessionState state)
    {
        if (state.Tabs == null || state.Tabs.Any(tab => tab == null)) return null;
        return state with { ActiveIndex = Math.Clamp(state.ActiveIndex, -1, state.Tabs.Length - 1) };
    }
}

internal class SessionMemory<T>(string path, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) where T : class
{
    private readonly object gate = new();
    private byte[]? lastSaved;

    protected virtual T? Normalize(T state) => state;

    internal T? Load()
    {
        lock (gate)
        {
            lastSaved = null;
            try
            {
                using var file = File.OpenRead(path);
                if (JsonSerializer.Deserialize(file, type) is not { } raw || Normalize(raw) is not { } state) return null;
                lastSaved = JsonSerializer.SerializeToUtf8Bytes(state, type);
                return state;
            }
            catch (Exception error) when (error is JsonException || IsStorageError(error))
            {
                return null;
            }
        }
    }

    internal void Save(T state)
    {
        lock (gate)
        {
            var content = JsonSerializer.SerializeToUtf8Bytes(state, type);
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
