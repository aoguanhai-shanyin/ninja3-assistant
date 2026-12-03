using OpenCvSharp;

namespace Ninja3Worker;

internal sealed record ReplayStep(string File, int X = -1, int Y = -1, int Tolerance = 8, Action<Mat>? Compose = null,
    int WaitSeconds = 12, int MinimumSeconds = 0, ScreenPoint? SwipeEnd = null, int? MinimumFromStep = null,
    bool ExpireFirstPress = false);

// Capture stays on the same frame until the expected gesture is released.
internal sealed class ReplayDevice(ReplayStep[] steps, byte[][] frames) : IFrameSource, ITouchDevice
{
    private int index;
    private int expiredIndex = -1;
    private bool retryingExpiredPress;
    private int? held;
    private ScreenPoint lastPoint;
    public int Index => Volatile.Read(ref index);
    public int ExpiredPresses { get; private set; }
    public void Capture(Span<byte> pixels) => frames[Index].CopyTo(pixels);

    public bool TryDown(int finger, int x, int y, long deadline, out long started)
    {
        started = Qpc.Now;
        if (started > deadline)
            return false;
        var step = steps[Index];
        if (retryingExpiredPress)
        {
            if (x != step.X || y != step.Y) return false;
            retryingExpiredPress = false;
        }
        if (held.HasValue)
        {
            if (held != finger)
                throw new InvalidOperationException($"{step.File}: finger {held} is still down, received finger {finger}");
            lastPoint = new(x, y);
            return true;
        }
        if (Math.Abs(step.X - x) > step.Tolerance || Math.Abs(step.Y - y) > step.Tolerance || step.X < 0)
            throw new InvalidOperationException($"{step.File}: expected ({step.X},{step.Y}), pressed ({x},{y})");
        if (step.ExpireFirstPress && expiredIndex != Index)
        {
            expiredIndex = Index;
            retryingExpiredPress = true;
            ExpiredPresses++;
            return false;
        }
        held = finger;
        lastPoint = new(x, y);
        return true;
    }

    public void Up(int finger)
    {
        if (held != finger)
            return;
        var step = steps[Index];
        if (step.SwipeEnd is { } end && (Math.Abs(end.X - lastPoint.X) > step.Tolerance ||
            Math.Abs(end.Y - lastPoint.Y) > step.Tolerance))
            throw new InvalidOperationException($"{step.File}: expected swipe ending at {end}, released at {lastPoint}");
        held = null;
        Interlocked.Increment(ref index);
    }
}
