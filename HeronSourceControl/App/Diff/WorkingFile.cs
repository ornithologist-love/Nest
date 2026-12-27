using System.Text;

namespace GitDeck.Desktop;

// Only a provider can grant write access. A materialized revision can also
// have a writable absolute filename, so the presence of a path isn't enough.
internal sealed record WorkingFile(string Path, Encoding Encoding)
{
    internal static WorkingFile? Open(string? path, Encoding? encoding = null)
    {
        if (path == null || !System.IO.Path.IsPathFullyQualified(path) || !Writable(path)) return null;
        return new(path, encoding ?? new UTF8Encoding(false, true));
    }

    static bool Writable(string path)
    {
        var file = new FileInfo(path);
        return file.Exists && (file.Attributes & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) == 0;
    }

    internal void Save(string expected, string text)
    {
        if (!Writable(Path)) throw new IOException(T("工作区文件已删除或不可写。", "The working file is missing or read-only."));
        var temp = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, $".heron-{Guid.NewGuid():N}.tmp");
        // Encode before replacing anything. Strict encodings reject characters
        // that cannot round-trip through the original code page.
        var bytes = Encoding.GetBytes(text);
        var previous = Encoding.GetBytes(expected);
        var preamble = Encoding.Preamble;
        var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
            {
                output.Write(preamble);
                output.Write(bytes);
            }
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, File.GetUnixFileMode(Path));
            using var input = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length != preamble.Length + previous.Length || !Matches(input, preamble) || !Matches(input, previous))
                throw new IOException(T("磁盘文件已被其他程序修改。未覆盖磁盘，请重新核对差异。",
                    "The file changed on disk. Nothing was overwritten. Review the changes again."));
            File.Replace(temp, Path, null);
        }
        finally { File.Delete(temp); }
    }

    static bool Matches(Stream input, ReadOnlySpan<byte> expected)
    {
        Span<byte> buffer = stackalloc byte[4096];
        while (!expected.IsEmpty)
        {
            var chunk = buffer[..Math.Min(expected.Length, buffer.Length)];
            input.ReadExactly(chunk);
            if (!chunk.SequenceEqual(expected[..chunk.Length])) return false;
            expected = expected[chunk.Length..];
        }
        return true;
    }
}
