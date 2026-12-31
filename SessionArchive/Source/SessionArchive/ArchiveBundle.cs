using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Heron.Plugins.SessionArchive;

internal sealed record ArchiveTransferResult(int Sessions, int Versions, int MemoryFiles, int Incomplete);

internal sealed partial class ArchiveLibrary
{
    private const string BundleSchema = "heron.session-archive/v1";
    private sealed record BundleFile(string Path, long Size, string Sha256);
    private sealed record VectorModel(string Name, int Dimensions);
    private sealed record BundleManifest(string Schema, List<BundleFile> Files, int Incomplete, VectorModel? Embedding);
    private static readonly string[] MemoryDocuments =
    [
        "card-metadata.json", "recall-stats.json", "card-edits.jsonl", "workspace-aliases.json",
        "hy-identity.json", "state.json", "realtime-state.json"
    ];

    private static InvalidDataException InvalidBundle() => new(ArchiveText.Resolve("library.transfer.invalid",
        "The archive is incomplete, damaged or unsupported."));

    private static bool VersionPath(string[] parts) =>
        parts is [var provider, var key, var name] && Providers.ContainsKey(provider) && Digest(key)
        && Path.GetExtension(name) is ".json" or ".md" && Digest(Path.GetFileNameWithoutExtension(name));

    private static readonly string[] AnalysisDirectories = ["data/data", "data/logs/pipeline", "data/logs/traces"];

    private static bool Database(string path)
    {
        if (Path.GetFileName(path) is "coding_memory_cv.db" or "coding_memory.db" or "cache.db" or "history.db"
            or "hy_code.db" or "chroma.sqlite3") return true;
        if (Path.GetExtension(path).ToLowerInvariant() is not (".db" or ".sqlite" or ".sqlite3")) return false;
        Span<byte> header = stackalloc byte[16];
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return input.ReadAtLeast(header, header.Length, false) == header.Length && header.SequenceEqual("SQLite format 3\0"u8);
    }

    private static bool AnalysisPath(string path)
    {
        // HY owns this subtree. Keep SQLite, Chroma segments, graph data and edit chains together.
        if (!path.StartsWith("data/data/", StringComparison.Ordinal))
            return (path.StartsWith("data/logs/pipeline/", StringComparison.Ordinal) ||
                path.StartsWith("data/logs/traces/", StringComparison.Ordinal)) && path.EndsWith(".log", StringComparison.Ordinal);
        var file = Path.GetFileName(path).ToLowerInvariant();
        if (file.EndsWith("-wal") || file.EndsWith("-shm") || file.EndsWith("-journal") ||
            file is "settings.json" or "input.json" or "lock" or "writing.lock") return false;
        return Path.GetExtension(file) is not (".tmp" or ".lock" or ".key" or ".pem" or ".exe" or ".dll" or
            ".cmd" or ".bat" or ".ps1" or ".py" or ".pyc" or ".pyd" or ".js" or ".lnk" or ".ksfarchive");
    }

    private static bool BundlePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Contains('\\') || path.Contains(':')) return false;
        var parts = path.Split('/');
        if (parts.Length > 32 || parts.Any(p => p.Length is 0 or > 255 || p.EndsWith('.') || p.EndsWith(' ') ||
            p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)) return false;
        return parts switch
        {
            ["archive", "index.json" or "latest.json"] => true,
            ["archive", .. var version] => VersionPath(version),
            ["memory", var document] => MemoryDocuments.Contains(document),
            ["memory", ..] => AnalysisPath(path["memory/".Length..]),
            _ => false
        };
    }

    private static BundleFile CopyPayload(string name, Stream input, Stream output, long size,
        byte[] buffer, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var read = input.Read(buffer);
            if (read == 0) break;
            total = checked(total + read);
            if (total > size) throw InvalidBundle();
            hash.AppendData(buffer, 0, read);
            output.Write(buffer, 0, read);
        }
        if (total != size) throw InvalidBundle();
        return new(name, total, Convert.ToHexString(hash.GetHashAndReset()));
    }

    private static SqliteConnection OpenDatabase(string file, SqliteOpenMode mode) => new(
        new SqliteConnectionStringBuilder { DataSource = file, Mode = mode, Pooling = false, DefaultTimeout = 5 }.ToString());

    private static void SnapshotDatabase(string source, string destination)
    {
        // The backup API includes committed WAL pages without changing the source journal mode.
        using var db = OpenDatabase(source, SqliteOpenMode.ReadOnly);
        using var copy = OpenDatabase(destination, SqliteOpenMode.ReadWriteCreate);
        db.Open();
        copy.Open();
        db.BackupDatabase(copy);
    }

    private static void ValidateDatabase(string file)
    {
        using var db = OpenDatabase(file, SqliteOpenMode.ReadOnly);
        db.Open();
        using var check = db.CreateCommand();
        check.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA quick_check(1)";
        if (check.ExecuteScalar() as string != "ok") throw InvalidBundle();
    }

    private static BundleManifest Unpack(string path, string archive, string memory, CancellationToken token)
    {
        using var zip = ZipFile.OpenRead(path);
        var header = zip.GetEntry("manifest.json") ?? throw InvalidBundle();
        if (header.Length is < 1 or > 256 * 1024 * 1024) throw InvalidBundle();
        using var stream = header.Open();
        var manifest = JsonSerializer.Deserialize<BundleManifest>(stream, ArchiveCollector.Format) ?? throw InvalidBundle();
        if (manifest.Schema != BundleSchema || manifest.Files == null || manifest.Incomplete < 0 ||
            manifest.Files.Count != zip.Entries.Count - 1) throw InvalidBundle();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var buffer = new byte[128 * 1024];
        foreach (var file in manifest.Files)
        {
            token.ThrowIfCancellationRequested();
            if (file == null || !BundlePath(file.Path) || !names.Add(file.Path)) throw InvalidBundle();
            var entry = zip.GetEntry(file.Path) ?? throw InvalidBundle();
            if (entry.Length != file.Size) throw InvalidBundle();
            var isArchive = file.Path.StartsWith("archive/", StringComparison.Ordinal);
            var relative = file.Path[(isArchive ? "archive/".Length : "memory/".Length)..];
            var destination = Path.Combine(isArchive ? archive : memory, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using (var input = entry.Open())
            using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                if (CopyPayload(file.Path, input, output, file.Size, buffer, token) != file) throw InvalidBundle();
            if (!isArchive && Database(destination)) ValidateDatabase(destination);
            if (!isArchive && MemoryDocuments.Contains(relative) && relative.EndsWith(".json")) Json(destination);
        }
        if (!names.Contains("archive/index.json")) throw InvalidBundle();
        return manifest;
    }
}
