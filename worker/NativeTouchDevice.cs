using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Ninja3Worker;

internal sealed unsafe class NativeTouchDevice(MuMuCapture? source) : ITouchDevice
{
    private delegate* unmanaged[Cdecl]<int, int, int, int, int, int> press;
    private delegate* unmanaged[Cdecl]<int, int, int, int> release;
    private readonly object sdkGate = source?.SdkGate ?? new();
    private bool connected;
    private int mockDelayMs;

    public static NativeTouchDevice Simulated() => new(null);

    public IDisposable Connect()
    {
        Mutex? owner = source is null ? null : AcquireOwner(source.Installation, source.Instance);
        try
        {
            lock (sdkGate)
            {
                if (source is null)
                {
                    mockDelayMs = int.TryParse(Environment.GetEnvironmentVariable("NINJA_TOUCH_MOCK_DELAY_MS"),
                        out int delay) ? Math.Clamp(delay, 0, 500) : 0;
                }
                else
                {
                    if (source.SdkModule == 0 || source.Connection <= 0)
                        throw new InvalidOperationException("无法初始化 MuMu SDK 触控连接。");
                    press = (delegate* unmanaged[Cdecl]<int, int, int, int, int, int>)
                        NativeLibrary.GetExport(source.SdkModule, "nemu_input_event_finger_touch_down");
                    release = (delegate* unmanaged[Cdecl]<int, int, int, int>)
                        NativeLibrary.GetExport(source.SdkModule, "nemu_input_event_finger_touch_up");
                }
                connected = true;
            }
            return new DeviceLease(this, owner);
        }
        catch
        {
            ReleaseOwner(owner);
            throw;
        }
    }

    public bool TryDown(int finger, int x, int y, long deadline, out long started)
    {
        int status;
        lock (sdkGate)
        {
            ObjectDisposedException.ThrowIf(!connected, this);
            started = Qpc.Now;
            if (started > deadline)
                return false;
            if (source is null)
            {
                if (mockDelayMs > 0)
                    Thread.Sleep(mockDelayMs);
                status = 0;
            }
            else
                status = press(source.Connection, 0, SdkFinger(finger), x, y);
        }
        Check(status, "按下");
        return true;
    }
    public void Up(int finger)
    {
        lock (sdkGate)
        {
            ObjectDisposedException.ThrowIf(!connected, this);
            Check(source is null ? 0 : release(source.Connection, 0, SdkFinger(finger)), "释放");
        }
    }

    // The MuMu SDK uses IDs 1..10. Keep the five established contacts and give slot zero its own ID.
    private static int SdkFinger(int finger) => finger == 0 ? 6 : finger;

    private static Mutex AcquireOwner(string folder, int index)
    {
        var directory = new DirectoryInfo(Path.GetFullPath(folder));
        string path = ResolveDirectory(directory);
        string key = $"{path}\n{index.ToString(System.Globalization.CultureInfo.InvariantCulture)}".ToLowerInvariant();
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        var mutex = new Mutex(false, "Local\\Ninja3Assistant.Input." + hash);
        try
        {
            if (!mutex.WaitOne(0))
                throw new InvalidOperationException("当前模拟器的输入已由另一个助手或导航任务占用。");
        }
        catch (AbandonedMutexException)
        {
            // WaitOne acquired ownership from a terminated process.
        }
        catch
        {
            mutex.Dispose();
            throw;
        }
        return mutex;
    }

    private static string ResolveDirectory(DirectoryInfo directory)
    {
        if (directory.Parent is not { } parent)
            return directory.FullName;
        if (directory.ResolveLinkTarget(returnFinalTarget: true) is { } target)
            return target.FullName;
        return Path.Combine(ResolveDirectory(parent), directory.Name);
    }

    private static void ReleaseOwner(Mutex? owner)
    {
        owner?.ReleaseMutex();
        owner?.Dispose();
    }

    private sealed class DeviceLease(NativeTouchDevice device, Mutex? owner) : IDisposable
    {
        public void Dispose()
        {
            lock (device.sdkGate)
                device.connected = false;
            ReleaseOwner(owner);
        }
    }

    private static void Check(int status, string action)
    {
        if (status != 0)
            throw new InvalidOperationException($"NinjaTouch {action}失败，SDK 状态 {status}。");
    }
}
