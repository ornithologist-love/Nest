using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;

namespace Snap.Interop;

internal sealed class NativeTray : SynchronizationContext, IDisposable
{
    private const uint DispatchMessageId = 0x8001;
    private const uint TrayMessageId = 0x8002;
    private const uint IdleTimerId = 1;
    private const int ApplicationIconResource = 32512;
    private const uint ImageIcon = 1;
    private const int SmallIconWidth = 49, SmallIconHeight = 50;
    private const string WindowClassName = "HeronSnapshot.Tray";
    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> callbacks = new();
    private readonly WindowProcedure procedure;
    private readonly nint instance = GetModuleHandle(null);
    private readonly nint menu;
    private readonly nint icon;
    private readonly uint taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly Action<int> command;
    private readonly Action<int> hotkey;
    private readonly Action checkIdle;
    private readonly Action? openingMenu;
    private bool menuOpen;

    internal NativeTray(Action<int> command, Action<int> hotkey, Action checkIdle, Action? openingMenu = null)
    {
        this.command = command;
        this.hotkey = hotkey;
        this.checkIdle = checkIdle;
        this.openingMenu = openingMenu;
        procedure = HandleMessage;
        var windowClass = new WindowClass { Instance = instance, Procedure = Marshal.GetFunctionPointerForDelegate(procedure), ClassName = WindowClassName };
        if (RegisterClass(in windowClass) == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        Handle = CreateWindowEx(0x80, WindowClassName, "HeronSnapshot", 0, 0, 0, 0, 0, 0, 0, instance, 0);
        if (Handle == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        menu = CreatePopupMenu();
        icon = LoadImage(instance, ApplicationIconResource, ImageIcon,
            GetSystemMetrics(SmallIconWidth), GetSystemMetrics(SmallIconHeight), 0);
        SetIcon(0);
    }

    internal nint Handle { get; }

    internal bool StartIdleChecks(uint intervalMilliseconds) => SetTimer(Handle, IdleTimerId, intervalMilliseconds, 0) != 0;

    public override void Post(SendOrPostCallback callback, object? state)
    {
        callbacks.Enqueue((callback, state));
        PostMessage(Handle, DispatchMessageId, 0, 0);
    }

    internal void AddItem(int id, string label) => AppendMenu(menu, 0, (nuint)id, label);
    internal void AddSeparator() => AppendMenu(menu, 0x800, 0, null);
    internal void ClearItems()
    {
        while (GetMenuItemCount(menu) > 0)
            DeleteMenu(menu, 0, 0x400);
    }
    internal void Exit() => PostQuitMessage(0);

    internal int Run()
    {
        int result;
        while ((result = GetMessage(out var message, 0, 0, 0)) > 0)
        {
            TranslateMessage(in message);
            DispatchMessage(in message);
        }
        if (result < 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        return 0;
    }

    private nint HandleMessage(nint window, uint message, nint wParam, nint lParam)
    {
        switch (message)
        {
            case DispatchMessageId:
                while (callbacks.TryDequeue(out var item)) item.Callback(item.State);
                return 0;
            case 0x312: // WM_HOTKEY
                hotkey((int)wParam);
                return 0;
            case 0x113 when wParam == IdleTimerId: // WM_TIMER is low priority; let queued commands run first.
                if (!menuOpen) checkIdle();
                return 0;
            case TrayMessageId:
                if (lParam == 0x203) command(10); // WM_LBUTTONDBLCLK
                else if (lParam == 0x205) // WM_RBUTTONUP
                {
                    NativeMethods.GetCursorPos(out var cursor);
                    SetForegroundWindow(window);
                    openingMenu?.Invoke();
                    int selected;
                    menuOpen = true;
                    try { selected = TrackPopupMenu(menu, 0x182, cursor.X, cursor.Y, 0, window, 0); }
                    finally { menuOpen = false; }
                    command(selected); // Even dismissing the menu restarts the idle interval.
                    PostMessage(window, 0, 0, 0);
                }
                return 0;
        }
        if (message == taskbarCreated) SetIcon(0);
        return DefWindowProc(window, message, wParam, lParam);
    }

    private void SetIcon(uint operation)
    {
        // NOTIFYICONDATAW version 1 ends at the original 64-character tooltip.
        var data = new NotifyIconData
        {
            Size = (uint)Marshal.SizeOf<NotifyIconData>(), Window = Handle, Id = 1,
            Flags = icon == 0 ? 5u : 7u, CallbackMessage = TrayMessageId, Icon = icon, Tip = "HeronSnapshot"
        };
        ShellNotifyIcon(operation, in data);
    }

    public void Dispose()
    {
        KillTimer(Handle, IdleTimerId);
        SetIcon(2);
        DestroyMenu(menu);
        if (icon != 0) NativeMethods.DestroyIcon(icon);
        DestroyWindow(Handle);
        UnregisterClass(WindowClassName, instance);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WindowProcedure(nint window, uint message, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        internal uint Style;
        internal nint Procedure;
        internal int ClassExtra, WindowExtra;
        internal nint Instance, Icon, Cursor, Background;
        internal string? MenuName;
        internal string ClassName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        internal uint Size;
        internal nint Window;
        internal uint Id, Flags, CallbackMessage;
        internal nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string Tip;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        internal nint Window;
        internal uint Id;
        internal nint WParam, LParam;
        internal uint Time;
        internal NativeMethods.Point Cursor;
        internal uint Private;
    }

    [DllImport("user32.dll", EntryPoint = "RegisterClassW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClass(in WindowClass windowClass);
    [DllImport("user32.dll", EntryPoint = "UnregisterClassW", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClass(string className, nint instance);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint extendedStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DefWindowProc(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetMessage(out Message message, nint window, uint first, uint last);
    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(in Message message);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DispatchMessage(in Message message);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")]
    private static extern nuint SetTimer(nint window, nuint id, uint interval, nint callback);
    [DllImport("user32.dll")]
    private static extern bool KillTimer(nint window, nuint id);
    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int exitCode);
    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(nint menu, uint flags, nuint id, string? label);
    [DllImport("user32.dll")]
    private static extern int GetMenuItemCount(nint menu);
    [DllImport("user32.dll")]
    private static extern bool DeleteMenu(nint menu, uint position, uint flags);
    [DllImport("user32.dll")]
    private static extern int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint window, nint rect);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);
    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode)]
    private static extern bool ShellNotifyIcon(uint operation, in NotifyIconData data);
    [DllImport("user32.dll", EntryPoint = "LoadImageW")]
    private static extern nint LoadImage(nint instance, nint resource, uint type, int width, int height, uint flags);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
