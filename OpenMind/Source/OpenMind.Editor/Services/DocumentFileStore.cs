using System.Security.Cryptography;

namespace OpenMind.Services;

internal sealed class DocumentVersionConflictException(string path)
    : IOException($"文件已被其他窗口或程序修改、移动或删除，未覆盖：{Path.GetFileName(path)}");

internal static class DocumentFileStore
{
    internal const string MissingVersion = "missing";

    // 用内容哈希而非时间戳比对版本：同尺寸、同时间戳的覆盖也能发现。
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
            // 只在最终校验和提交期间串行化同机 OpenMind 写入，不在编辑期间占用原文件。
            var lockKey = OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
            var key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(lockKey)));
            using var mutex = new Mutex(false, "OpenMind.Document." + key);
            try
            {
                if (!mutex.WaitOne(TimeSpan.FromSeconds(3))) throw new IOException("该文件正在保存，请稍后重试");
            }
            catch (AbandonedMutexException) { /* 上一个保存进程意外退出，当前进程已取得互斥量。 */ }
            try
            {
                if (expectedVersion != null && GetVersion(path) != expectedVersion) throw new DocumentVersionConflictException(path);
                // 新文件用不覆盖模式，即使校验后恰好被其他程序创建，也不覆盖它。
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
