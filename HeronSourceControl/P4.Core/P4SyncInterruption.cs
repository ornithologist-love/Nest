using System.Security.Cryptography;

namespace HeronUAssetDiff;

internal sealed record P4InterruptedSync(P4SyncEntry[] Confirmed, P4SyncFile[] Remaining, P4SyncFile[] Unconfirmed);

// Written by the sync executor; read only after the executor returns or throws.
internal sealed class P4SyncJournal
{
    private readonly Dictionary<string, P4SyncEntry> confirmed = new(P4ChangelistSource.LocalPaths);
    private readonly Dictionary<string, P4SyncEntry> observed = new(P4ChangelistSource.LocalPaths);
    internal P4SyncFile[] Active { get; private set; } = [];
    internal IReadOnlyDictionary<string, P4SyncEntry> Observed => observed;

    internal void ConfirmProtection(P4SyncEntry entry) => confirmed[entry.Path] = entry;
    internal void StartBatch(P4SyncFile[] files) => Active = files;
    internal void Observe(P4SyncEntry entry) => P4ChangelistSource.RecordSyncOutcome(observed, entry);

    internal void CompleteBatch(IEnumerable<P4SyncEntry> entries)
    {
        foreach (var entry in entries) confirmed[entry.Path] = entry;
        observed.Clear();
        Active = [];
    }

    internal P4InterruptedSync Report(P4SyncPreview plan, IEnumerable<P4SyncEntry> rechecked)
    {
        var results = plan.Protected.ToDictionary(f => f.Path, P4ChangelistSource.LocalPaths);
        foreach (var entry in confirmed.Values) results[entry.Path] = entry;
        var active = Active.Select(f => f.Path).ToHashSet(P4ChangelistSource.LocalPaths);
        foreach (var entry in rechecked)
            if (active.Contains(entry.Path) && !results.ContainsKey(entry.Path)) results[entry.Path] = entry;
        return new(results.Values.ToArray(),
            plan.Files.Where(f => !active.Contains(f.Path) && !results.ContainsKey(f.Path)).ToArray(),
            plan.Files.Where(f => active.Contains(f.Path) && !results.ContainsKey(f.Path)).ToArray());
    }
}

public sealed partial class P4ChangelistSource
{
    internal static async Task VerifyInterruptedSyncAsync(P4WorkspaceRecord ws, P4SyncJournal journal,
        ICollection<P4SyncEntry> verified, CancellationToken token)
    {
        if (journal.Active.Length == 0) return;
        await CheckSyncMappingsAsync(ws, journal.Active, token).ConfigureAwait(false);
        var states = (await FileStatusAsync(ws, journal.Active.Select(f => f.Depot).ToArray(), token).ConfigureAwait(false))
            .ToLookup(f => f.Depot, StringComparer.Ordinal);
        using var source = new P4ChangelistSource();
        foreach (var file in journal.Active)
        {
            token.ThrowIfCancellationRequested();
            if (journal.Observed.GetValueOrDefault(file.Path) is { Outcome: P4SyncOutcome.Protected } blocked)
            { verified.Add(blocked); continue; }
            if (states[file.Depot].Take(2).ToArray() is not [var state] || !LocalPaths.Equals(state.Path, file.Path)) continue;
            if (file.Action == "deleted")
            {
                if (state is { Have: 0, Open: false } && !Path.Exists(file.Path))
                    verified.Add(new(file.Path, P4SyncOutcome.Updated, "deleted"));
                continue;
            }
            if (!state.Exists || state.Have != file.Revision) continue;
            if (file.Opened is { } prior)
            {
                // The local draft intentionally differs from the depot. Only confirm the resolve state,
                // not an ordinary update inferred from Have; don't read/write the user's checked-out draft.
                if (state.Open && state.Change == prior.Change && state.Action == prior.Action && state.Unresolved)
                    verified.Add(new(file.Path, P4SyncOutcome.Resolve, file.Action));
                continue;
            }
            if (state.Open || state.Unresolved || BaseFileType(state.FileType) == "symlink") continue;
            try
            {
                var revision = new P4AssetRevision(file.Depot, file.Revision);
                using var staged = await source.StageVersionsCoreAsync(
                    pair => PrintAsync(revision, ws.Root, pair, "sync-verify", true, token, ws.ToConnection()),
                    _ => Task.FromResult<string?>(null), token).ConfigureAwait(false);
                _ = WritableSpec(ws, file.Path);
                await using var local = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
                await using var expected = File.OpenRead(staged.LeftPath!);
                if (await SyncContentsMatchAsync(local, expected, token).ConfigureAwait(false))
                    verified.Add(new(file.Path, P4SyncOutcome.Updated, file.Action));
            }
            catch (Exception error) when ((error is IOException or UnauthorizedAccessException) && error is not P4ConnectionException)
            { /* Unreadable or changed local copies stay unconfirmed. */ }
        }
    }

    internal static async Task<bool> SyncContentsMatchAsync(Stream local, Stream expected, CancellationToken token) =>
        local.Length == expected.Length &&
        (await SHA256.HashDataAsync(local, token).ConfigureAwait(false))
            .SequenceEqual(await SHA256.HashDataAsync(expected, token).ConfigureAwait(false));
}
