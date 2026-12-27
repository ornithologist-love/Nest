using System;
using System.Runtime.InteropServices;

namespace Snap.Interop;

internal sealed class CaptureHotkey : IDisposable
{
    private const int KeyboardLowLevel = 13;
    private const int KeyA = 0x41;
    private readonly HookCallback callback;
    private readonly Action queueCapture;
    private readonly nint hook;
    private bool suppressA;

    internal CaptureHotkey(Action queueCapture)
    {
        this.queueCapture = queueCapture;
        callback = OnKeyboard;
        hook = SetWindowsHookEx(KeyboardLowLevel, callback, GetModuleHandle(null), 0);
    }

    internal bool IsInstalled => hook != 0;

    private nint OnKeyboard(int code, nint message, nint data)
    {
        if (code >= 0 && Marshal.ReadInt32(data) == KeyA)
        {
            if (message == 0x101 || message == 0x105)
            {
                if (suppressA)
                {
                    suppressA = false;
                    return 1;
                }
            }
            else if (message == 0x100 || message == 0x104)
            {
                if (suppressA) return 1;
                if (Down(0x10) && Down(0x12) && !Down(0x11) && !Down(0x5B) && !Down(0x5C))
                {
                    suppressA = true;
                    queueCapture();
                    return 1;
                }
            }
        }
        return CallNextHookEx(hook, code, message, data);
    }

    private static bool Down(int key) => GetAsyncKeyState(key) < 0;

    public void Dispose()
    {
        if (hook != 0) UnhookWindowsHookEx(hook);
    }

    private delegate nint HookCallback(int code, nint message, nint data);

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW")]
    private static extern nint SetWindowsHookEx(int type, HookCallback callback, nint module, uint threadId);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW")]
    private static extern nint GetModuleHandle(string? module);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
}
