using System.Diagnostics;

namespace Ninja3Worker;

// Only background work yields its budget. Never delay active gameplay, invitations or recruiting.
internal sealed record FrameBudget(int Slot, int Count, int Battles)
{
    internal static readonly FrameBudget Solo = new(0, 1, 0);
    public bool IsValid => Count is >= 1 and <= 256 && Slot >= 0 && Slot < Count && Battles >= 0 && Battles <= Count;

    internal int Limit(int configured, CaptureContext context) =>
        Count > 1 && context == CaptureContext.Work
            ? Math.Min(configured, Math.Max(1, FrameLoop.FullRate / (Count + Battles)))
            : configured;

    // QPC shares a clock across processes. Rephase once when membership/rate changes.
    // Preserve the minimum interval, even if a device just missed its assigned slot.
    internal long Align(long due, long period)
    {
        long offset = period * Slot / Count;
        return due + (period - due % period + offset) % period;
    }
}

internal sealed class RuntimePulse
{
    private long previousAt = Qpc.Now, previousCaptured, previousProcessed;
    private TimeSpan? previousCpu;

    internal object Sample(long received, long processed, CaptureContext context, FrameBudget share)
    {
        lock (this)
        {
            long now = Qpc.Now;
            using var process = Process.GetCurrentProcess();
            TimeSpan cpu = process.TotalProcessorTime;
            double elapsed = Math.Max(.001, Stopwatch.GetElapsedTime(previousAt, now).TotalSeconds);
            double? load = previousCpu is { } prior
                ? Math.Clamp((cpu - prior).TotalSeconds * 100 / (elapsed * Environment.ProcessorCount), 0, 100)
                : null;
            var value = new
            {
                captureHz = (received - previousCaptured) / elapsed,
                recognitionHz = (processed - previousProcessed) / elapsed,
                cpuPercent = load, memoryMiB = process.WorkingSet64 / 1048576,
                context, share.Slot, share.Count, share.Battles
            };
            (previousAt, previousCaptured, previousProcessed, previousCpu) = (now, received, processed, cpu);
            return value;
        }
    }
}
