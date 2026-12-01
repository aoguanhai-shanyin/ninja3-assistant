using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Ninja3Assistant;

internal sealed partial class TrayHost
{
    private readonly WorkerSupervisor _workers = new(
        Path.Combine(AppContext.BaseDirectory, "worker", "Ninja3Worker.exe"), AppContext.BaseDirectory);
    private readonly object _gate = new();
    private readonly uint _thread = GetCurrentThreadId();
    private readonly CancellationTokenSource _shutdown = new();
    private NativeTrayIcon? _icon;
    private Process? _ui;
    private nint _uiWindow;
    private bool _wantUi, _closing;
    private string? _viewDraft;

    private static int Main()
    {
        using var instance = new Mutex(true, @"Local\" + AssistantHostPipe.Name, out bool owner);
        if (!owner)
        {
            try { AssistantHostPipe.CallAsync(new("show")).GetAwaiter().GetResult(); return 0; }
            catch (Exception e) when (e is IOException or OperationCanceledException) { return 1; }
        }
        try { return new TrayHost().Run(); }
        catch (Exception e) when (e is IOException or Win32Exception or InvalidOperationException)
        {
            MessageBox(0, "无法启动托盘：" + e.Message, "忍3助手", 0x10);
            return 1;
        }
    }

    private int Run()
    {
        nint hwnd = CreateWindowEx(0, "Static", "Ninja3AssistantHost", 0, 0, 0, 0, 0, 0, 0, 0, 0);
        if (hwnd == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            using var icon = new NativeTrayIcon(hwnd, Path.Combine(AppContext.BaseDirectory, "Assets", "Ninja3Icon.ico"));
            _icon = icon;
            icon.RestoreRequested += ShowFromTray;
            icon.Unavailable += () => { _trayAvailable = false; ShowFromTray(); };
            icon.Registered += () => _trayAvailable = true;
            RegisterTray();
            icon.ExitRequested += () => _ = ExitFromTrayAsync();
            _ = ServeAsync();
            try { ShowUi(); }
            catch (Exception e) when (e is IOException or Win32Exception or InvalidOperationException)
            {
                _shutdown.Cancel();
                throw;
            }
            int result;
            while ((result = GetMessage(out var msg, 0, 0, 0)) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
            _shutdown.Cancel();
            return result < 0 ? 1 : 0;
        }
        finally { DestroyWindow(hwnd); }
    }

    private void ShowFromTray()
    {
        try { ShowUi(); }
        catch (Exception e) when (e is IOException or Win32Exception or InvalidOperationException)
        {
            MessageBox(0, "无法打开窗口：" + e.Message, "忍3助手", 0x10);
        }
    }

    private void ShowUi()
    {
        lock (_gate)
        {
            if (_closing) return;
            bool pendingClose = _ui is not null && !_wantUi;
            _wantUi = true;
            if (_ui is null) StartUi();
            else if (!pendingClose && _uiWindow != 0)
            {
                ShowWindowAsync(_uiWindow, 9); // SW_RESTORE
                SetForegroundWindow(_uiWindow);
            }
        }
    }

    private void StartUi()
    {
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Ninja3Assistant.exe"))
        {
            UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory
        };
        info.ArgumentList.Add("--tray-host");
        var process = Process.Start(info) ?? throw new InvalidOperationException("无法创建界面进程。");
        _ui = process;
        _uiWindow = 0;
        AllowSetForegroundWindow(process.Id);
        _ = ObserveUiAsync(process);
    }

    private async Task ObserveUiAsync(Process process)
    {
        await process.WaitForExitAsync().ConfigureAwait(false);
        lock (_gate)
        {
            if (!ReferenceEquals(_ui, process)) return;
            // Only an explicit show received after hide can create another window.
            bool reopen = _wantUi && _uiWindow == 0 && _waitingForHiddenExit;
            _waitingForHiddenExit = false;
            _ui = null;
            _uiWindow = 0;
            _wantUi = false;
            process.Dispose();
            if (reopen && !_closing)
            {
                _wantUi = true;
                try { StartUi(); }
                catch (Exception e) when (e is IOException or Win32Exception or InvalidOperationException) { _wantUi = false; }
            }
        }
    }

    private bool _waitingForHiddenExit;
    private volatile bool _trayAvailable;

    // Registering/re-registering the icon must occur on the window thread.
    private bool RegisterTray() => _trayAvailable = _icon?.EnsureRegistered() == true;

    private async Task ServeAsync()
    {
        CancellationToken end = _shutdown.Token;
        while (!end.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(AssistantHostPipe.Name, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(end).ConfigureAwait(false);
                using var time = CancellationTokenSource.CreateLinkedTokenSource(end);
                time.CancelAfter(TimeSpan.FromSeconds(20));
                using var input = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                using var output = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true);
                string? line = await input.ReadLineAsync(time.Token).ConfigureAwait(false);
                if (line is null || line.Length > 64 * 1024) continue;
                AssistantResponse response;
                bool exit = false;
                try
                {
                    var request = JsonSerializer.Deserialize(line, AssistantWireJson.Default.AssistantRequest);
                    (response, exit) = request is null ? (new("请求为空。"), false) : await HandleAsync(request).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or JsonException or Win32Exception or InvalidOperationException)
                {
                    response = new(e.Message);
                }
                try
                {
                    await output.WriteLineAsync(JsonSerializer.Serialize(response, AssistantWireJson.Default.AssistantResponse)
                        .AsMemory(), time.Token).ConfigureAwait(false);
                    await output.FlushAsync(time.Token).ConfigureAwait(false);
                }
                finally { if (exit) PostThreadMessage(_thread, 0x12, 0, 0); }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or UnauthorizedAccessException) { }
        }
    }

    private async Task<(AssistantResponse Response, bool Exit)> HandleAsync(AssistantRequest request)
    {
        switch (request.Action)
        {
            case "attach":
                lock (_gate)
                {
                    if (_ui is null || request.Window == 0 ||
                        GetWindowThreadProcessId(new nint(request.Window), out uint owner) == 0 || owner != _ui.Id)
                        return (new("不是当前托盘的界面窗口。"), false);
                    _waitingForHiddenExit = false;
                    _wantUi = true;
                    _uiWindow = new nint(request.Window);
                    return (new(ViewDraft: _viewDraft), false);
                }
            case "hide":
                lock (_gate)
                {
                    if (_closing || _uiWindow == 0 || !_trayAvailable)
                        return (new("托盘暂不可用，已保留主窗口。"), false);
                    _viewDraft = request.ViewDraft;
                    _waitingForHiddenExit = true;
                    _wantUi = false;
                    _uiWindow = 0;
                    return (new(), false);
                }
            case "show": ShowUi(); return (new(), false);
            case "snapshot": return (_workers.Snapshot(request.KnownRevision), false);
            case "start": return (_workers.Start(request), false);
            case "command": return (await _workers.CommandAsync(request).ConfigureAwait(false), false);
            case "exit":
                if (!await StopAsync().ConfigureAwait(false)) return (new("退出未完成，仍有任务未退出。"), false);
                return (new(), true);
            default: return (new("未知托盘命令。"), false);
        }
    }

    private async Task<bool> StopAsync()
    {
        lock (_gate)
        {
            if (_closing) return false;
            _closing = true;
        }
        bool success = await _workers.StopAllAsync().ConfigureAwait(false);
        if (!success) lock (_gate) _closing = false;
        return success;
    }

    private async Task ExitFromTrayAsync()
    {
        // An open GUI handles its existing close/exit flow; the tray-only path has no GUI to request it from.
        nint window;
        lock (_gate) window = _uiWindow;
        if (window != 0)
        {
            PostMessage(window, 0x8000 + 43, 0, 0);
            return;
        }
        if (await StopAsync().ConfigureAwait(false)) PostThreadMessage(_thread, 0x12, 0, 0);
        else ShowFromTray();
    }

    [StructLayout(LayoutKind.Sequential)] private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h,
        nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode)] private static extern int MessageBox(nint owner, string text, string caption, uint type);
    [DllImport("user32.dll", EntryPoint = "GetMessageW")] private static extern int GetMessage(out Message message, nint window, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")] private static extern nint DispatchMessage(ref Message message);
    [DllImport("user32.dll", EntryPoint = "PostThreadMessageW")] private static extern bool PostThreadMessage(uint thread, uint msg, nuint w, nint l);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")] private static extern bool PostMessage(nint window, uint msg, nuint w, nint l);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int pid);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint window, int command);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
}
