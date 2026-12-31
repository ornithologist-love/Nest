using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Heron.Plugins.SessionArchive;

internal sealed partial class ArchiveLibrary
{
    private static void RequireLocal(string path)
    {
        if (IsLink(path)) throw InvalidBundle();
    }

    private FileStream LockMemory()
    {
        Directory.CreateDirectory(_memory);
        RequireLocal(_memory);
        var path = Path.Combine(_memory, "writing.lock");
        if (File.Exists(path)) RequireLocal(path);
        // The Python store opens the same file for writing before taking its byte-range lock.
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private sealed class Scratch(string root) : IDisposable
    {
        public string Folder { get; } = Directory.CreateDirectory(Path.Combine(root, ".transfer-" + Guid.NewGuid().ToString("N"))).FullName;
        public bool Retain { get; set; }
        public void Dispose()
        {
            if (!Retain) Directory.Delete(Folder, recursive: true);
        }
    }

    private static IEnumerable<string> VersionFiles(string root, CancellationToken token)
    {
        foreach (var provider in Providers.Keys)
        {
            var source = Path.Combine(root, provider);
            if (!Directory.Exists(source)) continue;
            RequireLocal(source);
            foreach (var folder in Directory.EnumerateDirectories(source))
            {
                token.ThrowIfCancellationRequested();
                var key = Path.GetFileName(folder);
                if (!Digest(key)) continue;
                RequireLocal(folder);
                foreach (var path in Directory.EnumerateFiles(folder))
                {
                    var name = Path.GetFileName(path);
                    if (VersionPath([provider, key, name])) yield return $"{provider}/{key}/{name}";
                }
            }
        }
    }

    private IEnumerable<string> AnalysisFiles(string relative, CancellationToken token)
    {
        var folder = Path.Combine(_memory, relative);
        if (!Directory.Exists(folder)) yield break;
        RequireLocal(folder);
        foreach (var path in Directory.EnumerateFileSystemEntries(folder))
        {
            token.ThrowIfCancellationRequested();
            RequireLocal(path);
            var name = relative + "/" + Path.GetFileName(path);
            if (Directory.Exists(path))
            {
                foreach (var file in AnalysisFiles(name, token)) yield return file;
            }
            else if (AnalysisPath(name)) yield return name;
        }
    }

    private void CheckDataRoots()
    {
        foreach (var root in new[] { "data", "data/logs" })
        {
            var folder = Path.Combine(_memory, root);
            if (Directory.Exists(folder)) RequireLocal(folder);
        }
    }

    private string EmbeddingKeyPath()
    {
        var configured = Text(Settings.LocalDocument(), "embedder_key_file");
        return Path.GetFullPath(configured.Length == 0 ? "embedder.key" : configured, _memory);
    }

    private static JsonObject ReadIndex(string root)
    {
        var index = Json(Path.Combine(root, "index.json"));
        if (Text(index, "schema") != "session-archive/index-v1" || index["sessions"] is not JsonObject)
            throw InvalidBundle();
        return index;
    }

    private static ArchiveTransferResult Describe(BundleManifest manifest, JsonObject index)
    {
        var files = manifest.Files.Select(x => x.Path).ToHashSet(StringComparer.Ordinal);
        int sessions = 0;
        foreach (var (key, row) in index["sessions"]!.AsObject())
        {
            if (!Digest(key) || row is not JsonObject || !Providers.ContainsKey(Text(row, "provider"))) throw InvalidBundle();
            var fingerprint = Text(row, "fingerprint");
            if (fingerprint.Length == 0) continue;
            if (!Digest(fingerprint) || !files.Contains($"archive/{Text(row, "provider")}/{key}/{fingerprint}.json"))
                throw InvalidBundle();
            sessions++;
        }
        return new(sessions, files.Count(p => p.StartsWith("archive/") && p.EndsWith(".json") && p.Count(c => c == '/') == 3),
            files.Count(p => p.StartsWith("memory/")), manifest.Incomplete);
    }

    internal ArchiveTransferResult ExportBundle(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".ksfarchive", StringComparison.OrdinalIgnoreCase))
            throw InvalidBundle();
        using var writer = _collector.LockArchive();
        using var overlay = new Scratch(_archive);
        var indexFile = Path.Combine(_archive, "index.json");
        if (File.Exists(indexFile)) RequireLocal(indexFile);
        var run = _collector.CollectForExport(overlay.Folder, token);
        token.ThrowIfCancellationRequested();
        if (run.Status == "failed") throw InvalidBundle();
        var index = ReadIndex(overlay.Folder);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            ArchiveTransferResult result;
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                var files = new List<BundleFile>();
                var buffer = new byte[128 * 1024];
                void Add(string name, string source)
                {
                    token.ThrowIfCancellationRequested();
                    if (!BundlePath(name)) throw InvalidBundle();
                    RequireLocal(source);
                    using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    using var output = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
                    files.Add(CopyPayload(name, input, output, input.Length, buffer, token));
                }

                Add("archive/index.json", Path.Combine(overlay.Folder, "index.json"));
                var latest = Path.Combine(_archive, "latest.json");
                Add("archive/latest.json", File.Exists(latest) ? latest : Path.Combine(overlay.Folder, "latest.json"));
                foreach (var relative in VersionFiles(_archive, token))
                    Add("archive/" + relative, Path.Combine(_archive, relative));
                foreach (var relative in VersionFiles(overlay.Folder, token))
                    if (!File.Exists(Path.Combine(_archive, relative)))
                        Add("archive/" + relative, Path.Combine(overlay.Folder, relative));

                using var memoryLock = LockMemory();
                CheckDataRoots();
                var secret = Directory.Exists(Path.Combine(_memory, "data")) ? EmbeddingKeyPath() : null;
                foreach (var relative in AnalysisDirectories.SelectMany(folder => AnalysisFiles(folder, token)))
                {
                    var file = Path.Combine(_memory, relative);
                    if (string.Equals(Path.GetFullPath(file), secret, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!Database(file)) Add("memory/" + relative, file);
                    else
                    {
                        var snapshot = Path.Combine(overlay.Folder, "snapshot.db");
                        SnapshotDatabase(file, snapshot);
                        Add("memory/" + relative, snapshot);
                        File.Delete(snapshot);
                    }
                }
                foreach (var doc in MemoryDocuments)
                {
                    var file = Path.Combine(_memory, doc);
                    if (doc != "hy-identity.json" && File.Exists(file) &&
                        !string.Equals(file, secret, StringComparison.OrdinalIgnoreCase)) Add("memory/" + doc, file);
                }
                if (files.Any(f => f.Path.StartsWith("memory/data/data/")))
                {
                    // A default HY namespace is derived from the source machine's username.
                    var owners = ReadHyIdentityOwners();
                    var identity = Path.Combine(overlay.Folder, "hy-identity.json");
                    File.WriteAllText(identity, JsonSerializer.Serialize(new { user_id = owners[0], legacy_user_ids = owners[1..] }));
                    Add("memory/hy-identity.json", identity);
                }
                VectorModel? model = null;
                if (Settings.HasVectorIndex)
                {
                    var settings = Settings.Load().Settings;
                    model = new(settings.EmbedderModel, settings.EmbeddingDims);
                }
                var manifest = new BundleManifest(BundleSchema, files, run.Failed + run.Partial, model);
                result = Describe(manifest, index);
                using var header = zip.CreateEntry("manifest.json", CompressionLevel.Fastest).Open();
                JsonSerializer.Serialize(header, manifest, ArchiveCollector.Format);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
            return result;
        }
        finally { File.Delete(temp); }
    }
}
