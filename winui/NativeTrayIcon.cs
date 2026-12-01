using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Ninja3Assistant;

internal sealed partial class NativeTrayIcon : IDisposable
{
    private const uint CallbackMessage = 0x8000 + 42;
    private const uint IconId = 1;
    private readonly nint _window;
    private readonly SubclassProc _callback;
    private readonly uint _taskbarCreated;
    private readonly bool _ownsTray;
    private nint _icon;
    private bool _ownsIcon;
    private bool _registered;
    private bool _disposed;

    internal event Action? RestoreRequested;
    internal event Action? ExitRequested;
    internal event Action? Unavailable;
    internal event Action? Registered;
    internal event Action? Minimized;

    internal NativeTrayIcon(nint window, string iconPath, bool ownsTray = true)
    {
        _window = window;
        _ownsTray = ownsTray;
        _callback = WindowProcedure;
        if (ownsTray)
        {
            _icon = LoadImage(0, iconPath, 1, 32, 32, 0x10);
            _ownsIcon = _icon != 0;
            if (_icon == 0) _icon = LoadIcon(0, new nint(32512));
            _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        }
        if (!SetWindowSubclass(window, _callback, 1, 0))
        {
            if (_ownsIcon) DestroyIcon(_icon);
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        EnsureRegistered();
    }

    internal bool EnsureRegistered()
    {
        if (_disposed || !_ownsTray) return false;
        if (_registered) return true;
        var data = Data();
        _registered = ShellNotifyIcon(0, ref data);
        if (_registered)
        {
            data.Version = 4;
            if (!ShellNotifyIcon(4, ref data))
            {
                ShellNotifyIcon(2, ref data);
                _registered = false;
            }
        }
        if (_registered) Registered?.Invoke();
        return _registered;
    }

    private NotifyIconData Data() => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(), Window = _window, Id = IconId,
        Flags = 1 | 2 | 4 | 0x80, Callback = CallbackMessage, Icon = _icon,
        Tip = "忍3助手", Info = "", InfoTitle = ""
    };

    private nint WindowProcedure(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        try
        {
            if (message == 0x05 && wParam == 1) // WM_SIZE, SIZE_MINIMIZED
                Minimized?.Invoke();
            if (!_ownsTray && message == 0x8000 + 43)
            {
                ExitRequested?.Invoke();
                return 0;
            }
            if (_taskbarCreated != 0 && message == _taskbarCreated)
            {
                _registered = false;
                if (!EnsureRegistered()) Unavailable?.Invoke();
            }
            else if (_ownsTray && message == CallbackMessage)
            {
                uint notification = (uint)(lParam.ToInt64() & 0xffff);
                if (notification is 0x400 or 0x401 or 0x203) RestoreRequested?.Invoke();
                else if (notification == 0x7b) ShowMenu(wParam);
                return 0;
            }
            else if (message == 0x82) Dispose();
        }
        catch (Exception) { Unavailable?.Invoke(); }
        return DefSubclassProc(window, message, wParam, lParam);
    }

    private void ShowMenu(nuint position)
    {
        nint menu = CreatePopupMenu();
        if (menu == 0) return;
        try
        {
            AppendMenu(menu, 0, 1, "显示主窗口");
            AppendMenu(menu, 0, 2, "退出");
            int x = (short)(position & 0xffff), y = (short)((position >> 16) & 0xffff);
            if (x == -1 && y == -1 && GetCursorPos(out var point)) { x = point.X; y = point.Y; }
            SetForegroundWindow(_window);
            uint selected = TrackPopupMenuEx(menu, 0x100 | 0x80 | 0x20 | 0x2, x, y, _window, 0);
            PostMessage(_window, 0, 0, 0);
            if (selected == 1) RestoreRequested?.Invoke();
            else if (selected == 2) ExitRequested?.Invoke();
        }
        finally { DestroyMenu(menu); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var data = Data();
        if (_registered) ShellNotifyIcon(2, ref data);
        RemoveWindowSubclass(_window, _callback, 1);
        if (_ownsIcon) DestroyIcon(_icon);
        _registered = false;
        _icon = 0;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, Callback;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint SubclassProc(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data);

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShellNotifyIcon(uint message, ref NotifyIconData data);
    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowSubclass(nint window, SubclassProc callback, nuint id, nuint data);
    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool RemoveWindowSubclass(nint window, SubclassProc callback, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string message);
    [DllImport("user32.dll", EntryPoint = "LoadImageW", CharSet = CharSet.Unicode)] private static extern nint LoadImage(nint instance, string path, uint type, int width, int height, uint flags);
    [DllImport("user32.dll", EntryPoint = "LoadIconW")] private static extern nint LoadIcon(nint instance, nint name);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AppendMenu(nint menu, uint flags, nuint id, string text);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint window, nint parameters);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PostMessage(nint window, uint message, nuint wParam, nint lParam);
}
