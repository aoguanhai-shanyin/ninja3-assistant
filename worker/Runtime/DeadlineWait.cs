using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Ninja3Worker;

internal static class Qpc
{
    public static long Now => Stopwatch.GetTimestamp();
    public static long Milliseconds(int value) => (long)value * Stopwatch.Frequency / 1000;
}

internal sealed partial class DeadlineWait : IDisposable
{
    private readonly EventWaitHandle timer = new(false, EventResetMode.AutoReset);
    private readonly WaitHandle[] handles;

    public DeadlineWait(WaitHandle interrupt, WaitHandle? rescheduled = null)
    {
        const uint highResolution = 2;
        const uint synchronizeAndModify = 0x100002;
        SafeWaitHandle handle = CreateWaitableTimerEx(0, 0, highResolution, synchronizeAndModify);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            timer.Dispose();
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        timer.SafeWaitHandle = handle;
        handles = rescheduled is null ? [interrupt, timer] : [interrupt, rescheduled, timer];
    }

    public void Until(long deadline)
    {
        if (deadline == long.MaxValue)
        {
            handles[0].WaitOne();
            return;
        }

        long remaining = deadline - Qpc.Now;
        if (remaining <= 0)
            return;
        long dueTime = -Math.Max(1, Stopwatch.GetElapsedTime(0, remaining).Ticks);
        if (!SetWaitableTimer(timer.SafeWaitHandle, in dueTime, 0, 0, 0, false))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        WaitHandle.WaitAny(handles);
    }

    public void Dispose() => timer.Dispose();

    [LibraryImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW", SetLastError = true)]
    private static partial SafeWaitHandle CreateWaitableTimerEx(
        nint attributes, nint name, uint flags, uint access);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWaitableTimer(SafeWaitHandle handle, in long dueTime, int period,
        nint callback, nint callbackArgument, [MarshalAs(UnmanagedType.Bool)] bool resume);
}
