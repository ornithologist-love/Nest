using System;
using System.Runtime.InteropServices;

namespace Snap.Interop;

internal sealed class WasapiCapture : IDisposable
{
    private const uint AutoConvertPcm = 0x80000000;
    private const uint DefaultResamplerQuality = 0x08000000;
    private const uint Loopback = 0x00020000;

    internal const int SampleRate = 48000;
    internal const int Channels = 2;
    internal const int BytesPerFrame = Channels * sizeof(short);
    private static readonly Guid DeviceEnumeratorClass = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid DeviceEnumeratorInterface = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid AudioClientInterface = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid CaptureClientInterface = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");

    private readonly string source;
    private nint audioClient;
    private nint captureClient;
    private bool started;

    internal WasapiCapture(bool loopback)
    {
        source = loopback ? Tr("audio.system") : Tr("audio.microphone");
        nint enumerator = 0, device = 0;
        try
        {
            MediaFoundation.Check(CoCreateInstance(in DeviceEnumeratorClass, 0, 1, in DeviceEnumeratorInterface, out enumerator),
                Tr("audio.openService"));
            MediaFoundation.Check(MediaFoundation.Method<GetDefaultEndpointMethod>(enumerator, 4)
                (enumerator, loopback ? 0 : 1, 1, out device), Tr("audio.noDefaultDevice", source));
            MediaFoundation.Check(MediaFoundation.Method<ActivateMethod>(device, 3)
                (device, in AudioClientInterface, 23, 0, out audioClient), Tr("audio.openDevice", source));
            var format = new WaveFormat
            {
                Tag = 1,
                Channels = Channels,
                SampleRate = SampleRate,
                BytesPerSecond = SampleRate * BytesPerFrame,
                BlockAlignment = BytesPerFrame,
                BitsPerSample = 16
            };
            uint flags = AutoConvertPcm | DefaultResamplerQuality | (loopback ? Loopback : 0);
            MediaFoundation.Check(MediaFoundation.Method<InitializeMethod>(audioClient, 3)
                (audioClient, 0, flags, TimeSpan.TicksPerSecond, 0, in format, 0), Tr("audio.init", source));
            MediaFoundation.Check(MediaFoundation.Method<GetServiceMethod>(audioClient, 14)
                (audioClient, in CaptureClientInterface, out captureClient), Tr("audio.prepareBuffer", source));
        }
        catch
        {
            Dispose();
            throw;
        }
        finally
        {
            MediaFoundation.Release(ref device);
            MediaFoundation.Release(ref enumerator);
        }
    }

    internal void Start()
    {
        MediaFoundation.Check(MediaFoundation.Method<MediaFoundation.SimpleMethod>(audioClient, 10)(audioClient), Tr("audio.start", source));
        started = true;
    }

    internal void StopAndReset()
    {
        if (!started) return;
        MediaFoundation.Check(MediaFoundation.Method<MediaFoundation.SimpleMethod>(audioClient, 11)(audioClient), Tr("audio.pause", source));
        started = false;
        MediaFoundation.Check(MediaFoundation.Method<MediaFoundation.SimpleMethod>(audioClient, 12)(audioClient), Tr("audio.clearBuffer", source));
    }

    internal bool TryRead(out Packet packet)
    {
        packet = default;
        if (!started) return false;
        MediaFoundation.Check(MediaFoundation.Method<NextPacketSizeMethod>(captureClient, 5)
            (captureClient, out uint available), Tr("audio.query", source));
        if (available == 0) return false;

        MediaFoundation.Check(MediaFoundation.Method<GetBufferMethod>(captureClient, 3)
            (captureClient, out nint data, out uint frames, out uint flags, out _, out ulong timestamp), Tr("audio.read", source));
        if (frames == 0) return false;

        packet = new Packet(data, checked((int)frames), (flags & 2) != 0, (flags & 4) != 0 ? null : (long)timestamp);
        return true;
    }

    internal void Release(Packet packet) => MediaFoundation.Check(
        MediaFoundation.Method<MediaFoundation.UInt32Method>(captureClient, 4)(captureClient, (uint)packet.Frames),
        Tr("audio.release", source));

    public void Dispose()
    {
        if (started)
        {
            MediaFoundation.Method<MediaFoundation.SimpleMethod>(audioClient, 11)(audioClient);
            started = false;
        }
        MediaFoundation.Release(ref captureClient);
        MediaFoundation.Release(ref audioClient);
    }

    internal readonly record struct Packet(nint Samples, int Frames, bool Silent, long? QpcTicks);

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        internal ushort Tag, Channels;
        internal uint SampleRate, BytesPerSecond;
        internal ushort BlockAlignment, BitsPerSample, ExtraSize;
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDefaultEndpointMethod(nint self, int flow, int role, out nint device);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ActivateMethod(nint self, in Guid iid, uint context, nint parameters, out nint instance);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int InitializeMethod(nint self, uint mode, uint flags, long duration, long period, in WaveFormat format, nint session);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetServiceMethod(nint self, in Guid iid, out nint service);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int NextPacketSizeMethod(nint self, out uint frames);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetBufferMethod(nint self, out nint data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpc);
}
