using System.Security.Cryptography;

namespace OpenMind.Services;

internal sealed class DocumentVersionConflictException(string path)
    : IOException(Tr("error.conflict", Path.GetFileName(path)));

internal static class DocumentFileStore
{
    internal const string MissingVersion = "missing";

    // Compare versions by content hash instead of timestamp to detect overwrites even when the size and timestamp stay the same.
    internal static string GetVersion(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, FileOptions.SequentialScan);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (FileNotFoundException) { return MissingVersion; }
        catch (DirectoryNotFoundException) { return MissingVersion; }
    }

    internal static (T Content, string Version) Read<T>(string path, Func<Stream, T> read)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var version = Convert.ToHexString(SHA256.HashData(stream));
        stream.Position = 0;
        return (read(stream), version);
    }

    internal static string Save(string path, string? expectedVersion, Action<Stream> write)
    {
        path = Path.GetFullPath(path);
        var folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        var temporary = Path.Combine(folder, Path.GetRandomFileName());
        try
        {
            string version;
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                write(output);
                output.Flush(flushToDisk: true);
                output.Position = 0;
                version = Convert.ToHexString(SHA256.HashData(output));
            }
            // Serialize OpenMind writes on the same machine only during final validation and commit. Leave the original file unlocked during editing.
            var lockKey = OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
            var key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(lockKey)));
            using var mutex = new Mutex(false, "OpenMind.Document." + key);
            try
            {
                if (!mutex.WaitOne(TimeSpan.FromSeconds(3))) throw new IOException(Tr("error.saving"));
            }
            catch (AbandonedMutexException) { /* The previous save process exited unexpectedly. The current process has acquired the mutex. */ }
            try
            {
                if (expectedVersion != null && GetVersion(path) != expectedVersion) throw new DocumentVersionConflictException(path);
                // Create new files without overwriting, even if another program creates the file just after validation.
                File.Move(temporary, path, overwrite: expectedVersion != MissingVersion);
            }
            finally { mutex.ReleaseMutex(); }
            return version;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { Serilog.Log.Warning(ex, "Could not clean temporary OpenMind file {FilePath}", temporary); }
        }
    }
}
