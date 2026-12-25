using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text.Json;

namespace OpenMind.Thumbnail;

[GeneratedComInterface, Guid("00000001-0000-0000-C000-000000000046")]
internal partial interface IClassFactory
{
    [PreserveSig] int CreateInstance(nint outer, in Guid iid, out nint instance);
    [PreserveSig] int LockServer(int locked);
}

[GeneratedComInterface, Guid("B824B49D-22AC-4161-AC8A-9916E8FA3F7F")]
internal partial interface IInitializeWithStream
{
    [PreserveSig] int Initialize(nint stream, uint mode);
}

[GeneratedComInterface, Guid("E357FCCD-A995-4576-B01F-234630154E96")]
internal partial interface IThumbnailProvider
{
    [PreserveSig] int GetThumbnail(uint size, out nint bitmap, out int alpha);
}

internal static unsafe class Exports
{
    internal const int Failure = unchecked((int)0x80004005);
    private static readonly Guid ClassId = new("6B191725-D641-4E23-916B-716209834B67");

    [UnmanagedCallersOnly(EntryPoint = "DllGetClassObject")]
    private static int DllGetClassObject(Guid* clsid, Guid* iid, nint* result)
    {
        if (clsid == null || iid == null || result == null) return unchecked((int)0x80004003);
        *result = 0;
        if (*clsid != ClassId) return unchecked((int)0x80040111);
        try
        {
            var factory = ComInterfaceMarshaller<IClassFactory>.ConvertToUnmanaged(new Factory());
            try { return Marshal.QueryInterface((nint)factory, in *iid, out *result); }
            finally { ComInterfaceMarshaller<IClassFactory>.Free(factory); }
        }
        catch { return Failure; }
    }

    // NativeAOT does not support unloading its library while its runtime is live.
    [UnmanagedCallersOnly(EntryPoint = "DllCanUnloadNow")]
    private static int DllCanUnloadNow() => 1;
}

[GeneratedComClass]
internal sealed unsafe partial class Factory : IClassFactory
{
    public int CreateInstance(nint outer, in Guid iid, out nint instance)
    {
        instance = 0;
        if (outer != 0) return unchecked((int)0x80040110);
        try
        {
            var provider = ComInterfaceMarshaller<IThumbnailProvider>.ConvertToUnmanaged(new Provider());
            try { return Marshal.QueryInterface((nint)provider, in iid, out instance); }
            finally { ComInterfaceMarshaller<IThumbnailProvider>.Free(provider); }
        }
        catch { return Exports.Failure; }
    }

    public int LockServer(int locked) => 0;
}

[GeneratedComClass]
internal sealed partial class Provider : IInitializeWithStream, IThumbnailProvider
{
    private byte[]? _content;

    public int Initialize(nint stream, uint mode)
    {
        if (stream == 0) return unchecked((int)0x80004003);
        if (_content != null) return unchecked((int)0x800704DF);
        // Consume the Explorer-owned stream synchronously; never keep a COM pointer for finalization.
        try
        {
            using var input = new ShellStream(stream);
            if (input.Length is <= 0 or > 300L * 1024 * 1024) return Exports.Failure;
            using var zip = new ZipArchive(input, ZipArchiveMode.Read);
            var entry = zip.GetEntry("content.json");
            if (entry == null || entry.Length is <= 0 or > 4 * 1024 * 1024) return Exports.Failure;
            using var content = entry.Open();
            _content = new byte[(int)entry.Length];
            try { content.ReadExactly(_content); }
            catch { _content = null; throw; }
            return 0;
        }
        catch { return Exports.Failure; }
    }

    public int GetThumbnail(uint size, out nint bitmap, out int alpha)
    {
        bitmap = 0;
        alpha = 1; // WTSAT_RGB
        if (_content == null || size == 0) return Exports.Failure;
        try
        {
            using var json = JsonDocument.Parse(_content, new JsonDocumentOptions { MaxDepth = 128 });
            if (!json.RootElement.TryGetProperty("version", out var version) || version.GetInt32() != 1) return Exports.Failure;
            var root = ThumbnailTopic.Read(json.RootElement.GetProperty("root"));
            bitmap = ThumbnailDrawing.Create(root, (int)Math.Min(size, 512));
            return bitmap == 0 ? Exports.Failure : 0;
        }
        catch { return Exports.Failure; }
    }
}

internal sealed unsafe class ShellStream(nint stream) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length
    {
        get
        {
            var start = Position;
            try { return Seek(0, SeekOrigin.End); }
            finally { Position = start; }
        }
    }
    public override long Position { get => Seek(0, SeekOrigin.Current); set => Seek(value, SeekOrigin.Begin); }
    public override long Seek(long offset, SeekOrigin origin)
    {
        long position;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, long, uint, long*, int>)(*(nint**)stream)[5])(stream, offset, (uint)origin, &position));
        return position;
    }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer)
    {
        uint read;
        fixed (byte* data = buffer)
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, byte*, uint, uint*, int>)(*(nint**)stream)[3])(stream, data, (uint)buffer.Length, &read));
        return (int)read;
    }
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

internal sealed record ThumbnailTopic(string Title, ThumbnailTopic[] Children)
{
    internal static ThumbnailTopic Read(JsonElement topic, int depth = 0)
    {
        var title = (topic.GetProperty("title").GetString() ?? "").Split(['\r','\n'], 2)[0];
        var children = new List<ThumbnailTopic>();
        var collapsed = topic.TryGetProperty("layout", out var layout) && layout.TryGetProperty("collapsed", out var folded)
            && folded.ValueKind == JsonValueKind.True;
        if (!collapsed && depth < 2 && topic.TryGetProperty("children", out var array) && array.ValueKind == JsonValueKind.Array)
            foreach (var child in array.EnumerateArray().Take(depth == 0 ? 5 : 2)) children.Add(Read(child, depth + 1));
        return new(title.Length > 72 ? title[..72] : title, children.ToArray());
    }
}
