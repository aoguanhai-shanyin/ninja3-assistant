using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Ninja3Worker;

internal sealed unsafe partial class MuMuCapture : IFrameSource, IDisposable
{
    private readonly delegate* unmanaged[Cdecl]<int, void> disconnect;
    private readonly delegate* unmanaged[Cdecl]<int, byte*, int, int> display;
    private readonly byte[] package;
    private readonly delegate* unmanaged[Cdecl]<int, uint, int, int*, int*, byte*, int> capture;
    private nint library;
    private int connection;
    public string Installation { get; }
    public int Instance { get; }
    internal nint SdkModule => library;
    internal int Connection => connection;
    internal object SdkGate { get; } = new();

    public MuMuCapture(string installation, int index, string gamePackage, CancellationToken stop = default,
        Action<string>? startupStatus = null)
    {
        string root = Installation = Path.GetFullPath(installation);
        Instance = index;
        library = LoadSdk(root);
        try
        {
            var connect = (delegate* unmanaged[Cdecl]<char*, int, int>)Export("nemu_connect");
            disconnect = (delegate* unmanaged[Cdecl]<int, void>)Export("nemu_disconnect");
            display = (delegate* unmanaged[Cdecl]<int, byte*, int, int>)Export("nemu_get_display_id");
            capture = (delegate* unmanaged[Cdecl]<int, uint, int, int*, int*, byte*, int>)Export("nemu_capture_display");
            fixed (char* directory = root)
                connection = connect(directory, index);
            if (connection <= 0)
                throw new InvalidOperationException("无法连接 MuMu 实例。");

            package = System.Text.Encoding.ASCII.GetBytes(gamePackage + '\0');
            fixed (byte* name = package)
            {
                long deadline = Environment.TickCount64 + 60_000;
                bool reported = false;
                while (true)
                {
                    stop.ThrowIfCancellationRequested();
                    int screen = display(connection, name, 0);
                    if (screen == 0)
                    {
                        try { Capture(Span<byte>.Empty); break; }
                        catch (FrameCaptureUnavailableException) when (startupStatus is not null && Environment.TickCount64 < deadline) { }
                    }
                    else if (screen > 0 || startupStatus is null || Environment.TickCount64 >= deadline)
                        throw new InvalidOperationException($"当前游戏显示屏不可用，MuMu 显示编号 {screen}。");
                    if (!reported)
                    {
                        startupStatus?.Invoke("游戏正在启动，正在等待 MuMu 提供游戏画面。");
                        reported = true;
                    }
                    stop.WaitHandle.WaitOne(400);
                }
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal static nint LoadSdk(string root)
    {
        string path = Path.Combine(root, "nx_device", "12.0", "shell", "sdk", "external_renderer_ipc.dll");
        if (!File.Exists(path))
            path = Path.Combine(root, "nx_main", "sdk", "external_renderer_ipc.dll");
        if (!File.Exists(path))
            throw new FileNotFoundException("找不到 MuMu 截图 SDK。", path);

        const uint searchDllLoadDirAndDefaultDirs = 0x1100;
        nint module = LoadLibraryEx(path, 0, searchDllLoadDirAndDefaultDirs);
        return module != 0 ? module : throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private nint Export(string name) => NativeLibrary.GetExport(library, name);

    public bool IsGameDisplay()
    {
        lock (SdkGate)
        fixed (byte* name = package)
            return display(connection, name, 0) == 0;
    }

    public void Capture(Span<byte> pixels)
    {
        int width = 0;
        int height = 0;
        fixed (byte* buffer = pixels)
        {
            int result;
            lock (SdkGate)
                result = capture(connection, 0, pixels.Length, &width, &height, buffer);
            if (result != 0 || width != FrameLoop.Width || height != FrameLoop.Height)
                throw new FrameCaptureUnavailableException($"MuMu 截图失败，状态 {result}，尺寸 {width}×{height}。");
        }
    }

    public void Dispose()
    {
        if (connection > 0)
            disconnect(connection);
        connection = 0;
        if (library != 0)
            NativeLibrary.Free(library);
        library = 0;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "LoadLibraryExW",
        StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint LoadLibraryEx(string path, nint reserved, uint flags);
}
