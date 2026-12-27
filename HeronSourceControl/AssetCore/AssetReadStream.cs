namespace HeronUAssetDiff.Core;

/// <summary>Seekable package input that observes cancellation during the synchronous UAssetAPI read.</summary>
internal sealed class AssetReadStream(string path, CancellationToken token) : Stream
{
    private const int ReadChunkSize = 256 * 1024;
    private readonly FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    public override bool CanRead => file.CanRead;
    public override bool CanSeek => file.CanSeek;
    public override bool CanWrite => false;
    public override long Length => file.Length;
    public override long Position
    {
        get => file.Position;
        set
        {
            token.ThrowIfCancellationRequested();
            file.Position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        token.ThrowIfCancellationRequested();
        // UAssetAPI also reads strings straight from BaseStream. Fill the requested span up to EOF.
        var total = 0;
        while (!buffer.IsEmpty)
        {
            var read = file.Read(buffer[..Math.Min(ReadChunkSize, buffer.Length)]);
            token.ThrowIfCancellationRequested();
            if (read == 0) break;
            total += read;
            buffer = buffer[read..];
        }
        return total;
    }

    public override int ReadByte()
    {
        token.ThrowIfCancellationRequested();
        return file.ReadByte();
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        token.ThrowIfCancellationRequested();
        return file.Seek(offset, origin);
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) file.Dispose();
        base.Dispose(disposing);
    }
}
