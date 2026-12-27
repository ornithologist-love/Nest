using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;

namespace Snap.Interop;

/// <summary>Owns the Media Foundation player and its native video surface.</summary>
internal sealed class VideoPreviewHost(string path) : NativeControlHost
{
    private static readonly Guid PositionInTicks = Guid.Empty;
    private const int UpdateVideoSlot = 32;
    private const uint WmPaint = 0x000f, WmEraseBackground = 0x0014, WmSize = 0x0005, WmShowWindow = 0x0018;
    private WindowSubclass? subclass;
    private nint player;
    internal bool Failed { get; private set; }
    internal TimeSpan Duration => ReadTime(9);
    internal TimeSpan Position => ReadTime(8);
    internal bool IsPlaying => player != 0 && MediaFoundation.Method<GetStateMethod>(player, 13)(player, out var state) >= 0 && state == 2;

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        const uint windowStyle = 0x50000000; // WS_CHILD | WS_VISIBLE. The player owns the pixels.
        var window = CreateWindowEx(0, "STATIC", null, windowStyle, 0, 0, 1, 1, parent.Handle, 0, 0, 0);
        if (window == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        subclass = VideoWindowProcedure;
        try
        {
            if (!SetWindowSubclass(window, subclass, 1, 0))
                throw new InvalidOperationException("Unable to install the video surface paint handler.");
            var hr = MFPCreateMediaPlayer(path, false, 0, 0, window, out player);
            CheckPlaybackResult(hr, "Open recording preview");
        }
        catch (Exception error)
        {
            Failed = true;
            CaptureTray.Log(error.ToString());
        }
        return new PlatformHandle(window, "HWND");
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        if (subclass != null) RemoveWindowSubclass(control.Handle, subclass, 1);
        Close();
        DestroyWindow(control.Handle);
        subclass = null;
    }

    private nint VideoWindowProcedure(nint window, uint message, nint wParam, nint lParam, nuint id, nuint data)
    {
        switch (message)
        {
            case WmEraseBackground:
                return 1; // Do not cover the video with the STATIC control's background.
            case WmPaint:
                // See IMFPMediaPlayer::UpdateVideo: repaint on the actual HWND, not during Avalonia layout.
                if (BeginPaint(window, out var paint) == 0) return 0;
                try { UpdateVideo(); }
                finally { EndPaint(window, in paint); }
                return 0;
            case WmSize:
            case WmShowWindow:
                // Paint after the native host has finished positioning or showing its holder window.
                InvalidateRect(window, 0, false);
                break;
        }
        return DefSubclassProc(window, message, wParam, lParam);
    }

    private void UpdateVideo()
    {
        if (player != 0 && !Failed)
            _ = MediaFoundation.Method<MediaFoundation.SimpleMethod>(player, UpdateVideoSlot)(player);
    }

    internal void Play()
    {
        if (player != 0 && !Failed) CheckPlaybackResult(MediaFoundation.Method<MediaFoundation.SimpleMethod>(player, 3)(player), "Play recording preview");
    }

    internal void Pause()
    {
        if (player != 0 && !Failed) CheckPlaybackResult(MediaFoundation.Method<MediaFoundation.SimpleMethod>(player, 4)(player), "Pause recording preview");
    }

    internal void Seek(TimeSpan position)
    {
        if (player == 0 || Failed) return;
        var value = new TimeVariant { Type = 20, Ticks = position.Ticks }; // VT_I8.
        CheckPlaybackResult(MediaFoundation.Method<SeekMethod>(player, 7)(player, in PositionInTicks, in value), "Seek recording preview");
    }

    private void CheckPlaybackResult(int hr, string operation)
    {
        if (hr >= 0 || Failed) return;
        Failed = true;
        CaptureTray.Log($"{operation} failed (0x{hr:X8}).");
    }

    internal void Close()
    {
        if (player == 0) return;
        MediaFoundation.Method<MediaFoundation.SimpleMethod>(player, 38)(player);
        MediaFoundation.Release(ref player);
    }

    private TimeSpan ReadTime(int slot)
    {
        if (player == 0 || MediaFoundation.Method<ReadTimeMethod>(player, slot)(player, in PositionInTicks, out var time) < 0)
            return TimeSpan.Zero;
        return TimeSpan.FromTicks(Math.Max(0, time.Ticks));
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct TimeVariant
    {
        [FieldOffset(0)] internal ushort Type;
        [FieldOffset(8)] internal long Ticks;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ReadTimeMethod(nint self, in Guid unit, out TimeVariant time);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SeekMethod(nint self, in Guid unit, in TimeVariant time);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetStateMethod(nint self, out int state);

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct PaintState
    {
        private nint dc;
        private int erase;
        private NativeMethods.Rect area;
        private int restore, update;
        private fixed byte reserved[32];
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WindowSubclass(nint window, uint message, nint wParam, nint lParam, nuint id, nuint data);

    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(nint window, WindowSubclass procedure, nuint id, nuint data);
    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(nint window, WindowSubclass procedure, nuint id);
    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")]
    private static extern nint BeginPaint(nint window, out PaintState paint);
    [DllImport("user32.dll")]
    private static extern bool EndPaint(nint window, in PaintState paint);
    [DllImport("user32.dll")]
    private static extern bool InvalidateRect(nint window, nint bounds, bool erase);

    [DllImport("mfplay.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MFPCreateMediaPlayer(string source, [MarshalAs(UnmanagedType.Bool)] bool autoplay,
        uint options, nint callback, nint window, out nint mediaPlayer);
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint extendedStyle, string className, string? title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint module, nint parameter);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);
}