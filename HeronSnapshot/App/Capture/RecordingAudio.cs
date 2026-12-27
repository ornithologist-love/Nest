using System;
using System.Diagnostics;
using Snap.Interop;

namespace Snap.Capture;

[Flags]
public enum RecordingAudioSources
{
    None = 0,
    System = 1,
    Microphone = 2
}

internal sealed class RecordingAudio : IDisposable
{
    // Leave time for both devices to deliver samples for the same QPC interval.
    private const int WriteDelayFrames = WasapiCapture.SampleRate / 10;
    private const int BufferFrames = WasapiCapture.SampleRate;
    private const int EncoderFrames = 1024;

    private readonly int[] mix = new int[BufferFrames * WasapiCapture.Channels];
    private readonly short[] pcm = new short[EncoderFrames * WasapiCapture.Channels];
    private readonly WasapiCapture? system;
    private readonly WasapiCapture? microphone;
    private long writtenFrames, segmentFrame, segmentQpc;
    private long? systemEnd, microphoneEnd;

    internal RecordingAudio(RecordingAudioSources sources)
    {
        try
        {
            if ((sources & RecordingAudioSources.System) != 0) system = new WasapiCapture(loopback: true);
            if ((sources & RecordingAudioSources.Microphone) != 0) microphone = new WasapiCapture(loopback: false);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal void StartSegment(long timestamp)
    {
        segmentFrame = ToFrames(timestamp);
        segmentQpc = (long)((Int128)Stopwatch.GetTimestamp() * TimeSpan.TicksPerSecond / Stopwatch.Frequency);
        systemEnd = microphoneEnd = null;
        system?.Start();
        microphone?.Start();
    }

    internal void Pause(MediaFoundationWriter writer, long timestamp)
    {
        WriteThrough(writer, timestamp, flush: true);
        system?.StopAndReset();
        microphone?.StopAndReset();
        // Samples acquired just past the pause boundary belong to neither segment.
        Array.Clear(mix);
    }

    internal void WriteThrough(MediaFoundationWriter writer, long timestamp, bool flush = false)
    {
        long end = ToFrames(timestamp);
        // If video capture fell behind longer than the WASAPI buffers, catch up
        // with silence before draining the newest packets into the bounded ring.
        if (end - writtenFrames > BufferFrames)
            WriteFrames(writer, end - BufferFrames, partial: true);
        if (system != null) ReadSource(system, end, ref systemEnd);
        if (microphone != null) ReadSource(microphone, end, ref microphoneEnd);
        WriteFrames(writer, flush ? end : end - WriteDelayFrames, partial: flush);
    }

    private unsafe void ReadSource(WasapiCapture source, long now, ref long? previousEnd)
    {
        while (source.TryRead(out var packet))
        {
            try
            {
                long position = packet.QpcTicks is long qpc
                    ? segmentFrame + ToFrames(qpc - segmentQpc)
                    : previousEnd ?? now - packet.Frames;

                // Retain contiguous samples through normal timestamp jitter. A
                // larger forward jump (common with loopback silence) stays a gap.
                long skip = 0;
                if (previousEnd is long previous)
                {
                    if (Math.Abs(position - previous) <= WasapiCapture.SampleRate / 500) position = previous;
                    skip = Math.Max(0, previous - position);
                }
                long start = Math.Max(position + skip, Math.Max(segmentFrame, writtenFrames));
                long end = Math.Min(position + packet.Frames, writtenFrames + BufferFrames);
                previousEnd = Math.Max(previousEnd ?? long.MinValue, position + packet.Frames);
                if (packet.Silent || start >= end) continue;

                var input = new ReadOnlySpan<short>((void*)packet.Samples, packet.Frames * WasapiCapture.Channels);
                for (long frame = start; frame < end; frame++)
                {
                    int target = (int)(frame % BufferFrames) * WasapiCapture.Channels;
                    int sample = (int)(frame - position) * WasapiCapture.Channels;
                    mix[target] += input[sample];
                    mix[target + 1] += input[sample + 1];
                }
            }
            finally { source.Release(packet); }
        }
    }

    private void WriteFrames(MediaFoundationWriter writer, long end, bool partial)
    {
        while (end > writtenFrames)
        {
            int count = (int)Math.Min(EncoderFrames, end - writtenFrames);
            if (count < EncoderFrames && !partial) return;

            for (int frame = 0; frame < count; frame++)
            {
                int read = (int)((writtenFrames + frame) % BufferFrames) * WasapiCapture.Channels;
                int write = frame * WasapiCapture.Channels;
                pcm[write] = (short)Math.Clamp(mix[read], short.MinValue, short.MaxValue);
                pcm[write + 1] = (short)Math.Clamp(mix[read + 1], short.MinValue, short.MaxValue);
                mix[read] = mix[read + 1] = 0;
            }

            writer.WriteAudio(pcm.AsSpan(0, count * WasapiCapture.Channels), writtenFrames, count);
            writtenFrames += count;
        }
    }

    private static long ToFrames(long ticks) => (long)((Int128)ticks * WasapiCapture.SampleRate / TimeSpan.TicksPerSecond);

    public void Dispose()
    {
        microphone?.Dispose();
        system?.Dispose();
    }
}
