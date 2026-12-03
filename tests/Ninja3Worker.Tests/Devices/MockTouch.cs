namespace Ninja3Worker;

internal sealed class MockTouch : ITouchDevice
{
    public readonly ManualResetEventSlim Entered = new(false);
    public ManualResetEventSlim? Block { get; init; }
    public bool FailRelease { get; init; }
    public int BeforeDispatchMs { get; init; }
    public HashSet<ScreenPoint>? ExpireOnce { get; init; }
    public int DownCount;
    public int UpCount;
    public ScreenPoint LastPoint;
    public readonly System.Collections.Concurrent.ConcurrentQueue<ScreenPoint> Presses = new();

    public bool TryDown(int finger, int x, int y, long deadline, out long started)
    {
        if (BeforeDispatchMs > 0)
            Thread.Sleep(BeforeDispatchMs);
        started = Qpc.Now;
        if (started > deadline || ExpireOnce?.Remove(new(x, y)) == true)
            return false;
        LastPoint = new(x, y);
        Presses.Enqueue(LastPoint);
        Interlocked.Increment(ref DownCount);
        Entered.Set();
        Block?.Wait();
        return true;
    }

    public void Up(int finger)
    {
        if (FailRelease)
            throw new InvalidOperationException("Simulated release failure");
        Interlocked.Increment(ref UpCount);
    }
}
