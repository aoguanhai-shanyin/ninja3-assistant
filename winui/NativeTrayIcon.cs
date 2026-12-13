using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Ninja3Assistant;

internal sealed partial class NativeTrayIcon : IDisposable
{
    private const uint CallbackMessage = 0x8000 + 42;
    private const uint IconId = 1;
    private const uint ContextMenu = 0x7b;
    private const uint RightButtonUp = 0x205;
    private const nuint MenuFallbackTimer = 0x4e33;
    private readonly nint _window;
    private readonly SubclassProc _callback;
    private readonly uint _taskbarCreated;
    private readonly bool _ownsTray;
    private nint _icon;
    private bool _ownsIcon;
    private bool _registered;
    private bool _version4;
    private bool _menuOpen;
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
        data.Version = 4;
        _version4 = _registered && ShellNotifyIcon(4, ref data);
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
            if (message == 0x113 && wParam == MenuFallbackTimer)
            {
                KillTimer(_window, MenuFallbackTimer);
                ShowMenu();
                return 0;
            }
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
                if ((_version4 ? (uint)(lParam.ToInt64() >> 16) & 0xffff : (uint)wParam) != IconId) return 0;
                if (notification is 0x400 or 0x401 or 0x203) RestoreRequested?.Invoke();
                else if (notification == ContextMenu)
                {
                    KillTimer(_window, MenuFallbackTimer);
                    ShowMenu();
                }
                else if (notification == RightButtonUp && !_menuOpen)
                {
                    // Prefer the Shell's context-menu event; some hosts only send mouse-up.
                    if (!_version4 || SetTimer(_window, MenuFallbackTimer, 150, 0) == 0)
                        ShowMenu();
                }
                return 0;
            }
            else if (message == 0x82) Dispose();
        }
        catch (Exception) { Unavailable?.Invoke(); }
        return DefSubclassProc(window, message, wParam, lParam);
    }

    private void ShowMenu()
    {
        if (_menuOpen) return;
        nint menu = CreatePopupMenu();
        if (menu == 0) { Unavailable?.Invoke(); return; }
        _menuOpen = true;
        uint selected = 0;
        try
        {
            if (!AppendMenu(menu, 0, 1, "显示主窗口") || !AppendMenu(menu, 0, 2, "退出助手"))
            {
                Unavailable?.Invoke();
                return;
            }
            // WM_CONTEXTMENU does not guarantee a packed position in a tray callback.
            // Anchor to Explorer's actual icon in the per-monitor-aware screen space.
            var icon = new NotifyIconIdentifier { Size = (uint)Marshal.SizeOf<NotifyIconIdentifier>(), Window = _window, Id = IconId };
            int x, y;
            if (GetNotifyIconRect(ref icon, out var bounds) == 0 && bounds.Right > bounds.Left && bounds.Bottom > bounds.Top)
            {
                x = bounds.Left + (bounds.Right - bounds.Left) / 2;
                y = bounds.Top;
            }
            else if (GetCursorPos(out var point)) { x = point.X; y = point.Y; }
            else { Unavailable?.Invoke(); return; }
            SetForegroundWindow(_window);
            selected = TrackPopupMenuEx(menu, 0x100 | 0x80 | 0x20 | 0x2, x, y, _window, 0);
            PostMessage(_window, 0, 0, 0);
        }
        finally
        {
            DestroyMenu(menu);
            _menuOpen = false;
        }
        if (selected == 1) RestoreRequested?.Invoke();
        else if (selected == 2) ExitRequested?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        KillTimer(_window, MenuFallbackTimer);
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

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconIdentifier { public uint Size; public nint Window; public uint Id; public Guid Guid; }
    [StructLayout(LayoutKind.Sequential)]
    private struct IconRect { public int Left, Top, Right, Bottom; }
    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconGetRect")]
    private static extern int GetNotifyIconRect(ref NotifyIconIdentifier icon, out IconRect bounds);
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
    [DllImport("user32.dll")] private static extern nuint SetTimer(nint window, nuint id, uint elapsed, nint callback);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool KillTimer(nint window, nuint id);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AppendMenu(nint menu, uint flags, nuint id, string text);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint window, nint parameters);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PostMessage(nint window, uint message, nuint wParam, nint lParam);
}
