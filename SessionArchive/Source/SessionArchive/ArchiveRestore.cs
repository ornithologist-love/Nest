using System.Text.Json;
using System.Text.Json.Nodes;

namespace Heron.Plugins.SessionArchive;

internal sealed partial class ArchiveLibrary
{
    internal ArchiveTransferResult ImportBundle(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var writer = _collector.LockArchive();
        using var memoryLock = LockMemory();
        using var archive = new Scratch(_archive);
        using var memory = new Scratch(_memory);
        var manifest = Unpack(path, archive.Folder, memory.Folder, token);
        var index = ReadIndex(archive.Folder);
        var result = Describe(manifest, index);
        var versions = VersionFiles(archive.Folder, token).ToList();
        foreach (var relative in versions)
        {
            token.ThrowIfCancellationRequested();
            if (relative.EndsWith(".json"))
            {
                var doc = Archived(Path.Combine(archive.Folder, relative));
                if (Text(doc, "source_id").Length == 0 || doc["messages"] is not JsonArray) throw InvalidBundle();
            }
        }

        // Resolve the latest pointer separately from version files. A repeated import never duplicates history.
        var local = Path.Combine(_archive, "index.json");
        if (File.Exists(local))
        {
            var merged = ReadIndex(_archive);
            var rows = merged["sessions"]!.AsObject();
            foreach (var (key, incoming) in index["sessions"]!.AsObject())
            {
                var previous = rows[key];
                if (previous == null || Text(previous, "fingerprint").Length == 0 ||
                    (Text(incoming, "fingerprint").Length != 0 && Newer(incoming, previous)))
                    rows[key] = incoming!.DeepClone();
            }
            File.WriteAllText(Path.Combine(archive.Folder, "index.json"), merged.ToJsonString(ArchiveCollector.Format));
        }

        var importedLatest = Path.Combine(archive.Folder, "latest.json");
        var currentLatest = Path.Combine(_archive, "latest.json");
        var importedTime = File.Exists(importedLatest) ? Date(Text(Json(importedLatest), "finished_at")) : default;
        var installReport = importedTime != default && (!File.Exists(currentLatest) ||
            importedTime > Date(Text(Json(currentLatest), "finished_at")));
        var hasData = Directory.Exists(Path.Combine(memory.Folder, "data", "data"));
        CheckDataRoots();
        if (hasData != File.Exists(Path.Combine(memory.Folder, "hy-identity.json"))) throw InvalidBundle();
        if (hasData) ReadHyIdentityOwners(memory.Folder);
        var keyPath = result.MemoryFiles > 0 ? EmbeddingKeyPath() : null;
        var updateSettings = PrepareVectorSettings(memory.Folder, manifest.Embedding);
        token.ThrowIfCancellationRequested();

        // Each scratch directory is on its destination volume. No cancellation point after publishing starts.
        var undo = new Stack<Action>();
        void Move(string from, string to)
        {
            var directory = Directory.Exists(from);
            void Rename(string source, string destination)
            {
                if (directory) Directory.Move(source, destination);
                else File.Move(source, destination);
            }
            Rename(from, to);
            undo.Push(() => Rename(to, from));
        }

        void Replace(string root, string staging, string relative)
        {
            var current = Path.Combine(root, relative);
            var incoming = Path.Combine(staging, relative);
            if (string.Equals(current, keyPath, StringComparison.OrdinalIgnoreCase)) throw InvalidBundle();
            if (keyPath != null && Directory.Exists(incoming))
            {
                var prefix = Path.GetFullPath(current) + Path.DirectorySeparatorChar;
                // A user may keep a custom key inside an HY data directory.
                if (keyPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    var preserved = Path.Combine(incoming, keyPath[prefix.Length..]);
                    if (Path.Exists(preserved)) throw InvalidBundle();
                    if (File.Exists(keyPath))
                    {
                        RequireLocal(keyPath);
                        Directory.CreateDirectory(Path.GetDirectoryName(preserved)!);
                        Move(keyPath, preserved);
                    }
                }
                if (Path.GetFullPath(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                    Path.GetFullPath(_archive).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    throw InvalidBundle();
            }
            if (Path.Exists(current))
            {
                RequireLocal(current);
                Move(current, Path.Combine(staging, ".previous-" + Path.GetFileName(relative)));
            }
            if (Path.Exists(incoming))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(current)!);
                Move(incoming, current);
            }
        }

        try
        {
            foreach (var version in versions)
            {
                var destination = Path.Combine(_archive, version);
                var folder = Path.GetDirectoryName(destination)!;
                RequireLocal(Directory.CreateDirectory(Path.GetDirectoryName(folder)!).FullName);
                RequireLocal(Directory.CreateDirectory(folder).FullName);
                if (File.Exists(destination)) RequireLocal(destination);
                else Move(Path.Combine(archive.Folder, version), destination);
            }
            foreach (var folder in AnalysisDirectories)
                if (Directory.Exists(Path.Combine(memory.Folder, folder))) Replace(_memory, memory.Folder, folder);
            foreach (var document in MemoryDocuments)
                if (hasData || File.Exists(Path.Combine(memory.Folder, document))) Replace(_memory, memory.Folder, document);
            if (updateSettings) Replace(_memory, memory.Folder, "settings.json");
            if (installReport) Replace(_archive, archive.Folder, "latest.json");
            Replace(_archive, archive.Folder, "index.json");
        }
        catch
        {
            // If an external process prevents rollback, keep the displaced files available for recovery.
            archive.Retain = memory.Retain = true;
            while (undo.TryPop(out var revert)) revert();
            archive.Retain = memory.Retain = false;
            throw;
        }
        return result;
    }

    private static bool Newer(JsonNode? incoming, JsonNode previous)
    {
        var updated = Date(Text(incoming, "updated_at")).CompareTo(Date(Text(previous, "updated_at")));
        return updated > 0 || updated == 0 && Date(Text(incoming, "archived_at")) > Date(Text(previous, "archived_at"));
    }

    private bool PrepareVectorSettings(string folder, VectorModel? model)
    {
        var hasVectors = File.Exists(Path.Combine(folder, "data", "data", "vector_db", "chroma.sqlite3"));
        if (hasVectors != (model != null)) throw InvalidBundle();
        if (model == null) return false;
        if (string.IsNullOrWhiteSpace(model.Name) || model.Dimensions <= 0) throw InvalidBundle();
        var current = Settings.Load().Settings;
        if (model.Name == current.EmbedderModel && model.Dimensions == current.EmbeddingDims) return false;
        // The index fixes these two fields. Never take endpoints, credentials or runtime options from a bundle.
        var document = Settings.LocalDocument();
        document["embedder_model"] = model.Name;
        document["embedding_dims"] = model.Dimensions;
        File.WriteAllText(Path.Combine(folder, "settings.json"), document.ToJsonString(ArchiveCollector.Format));
        return true;
    }
}
