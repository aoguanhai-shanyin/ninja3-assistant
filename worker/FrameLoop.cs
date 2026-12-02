using System.Diagnostics;

namespace Ninja3Worker;

internal readonly record struct FrameStamp(long Sequence, long Generation, long CapturedAt);
internal sealed class FrameCaptureUnavailableException(string message) : Exception(message);

internal enum CaptureContext { Work, RegionalWatch, Combat, Responsive }

internal readonly record struct CaptureRates(int Work, int RegionalWatch, int Combat)
{
    public static CaptureRates Default => new(1, 20, FrameLoop.FullRate);

    public int For(CaptureContext mode) => mode switch
    {
        CaptureContext.RegionalWatch => RegionalWatch,
        CaptureContext.Combat => Combat,
        CaptureContext.Responsive => FrameLoop.FullRate,
        _ => Work
    };
}

internal interface IFrameSource
{
    // The MuMu SDK supplies bottom-up RGBA.
    void Capture(Span<byte> pixels);
}

internal interface IFramePolicy
{
    int CaptureRate => FrameLoop.FullRate;
    CaptureContext CaptureMode => CaptureContext.Work;
    bool CanReceiveBountyInvite => false;
    void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels);
    void Decide(FrameStamp stamp, TouchLoop touch);
}

internal sealed class FrameLoop : IDisposable
{
    public const int FullRate = 60;
    public const int MenuRate = 15;
    public const int Width = 1280;
    public const int Height = 720;
    public const int BufferSize = Width * Height * 4;

    private sealed class Frame
    {
        public readonly byte[] Pixels = GC.AllocateUninitializedArray<byte>(BufferSize);
        public FrameStamp Stamp;
        public long Captured;
    }

    private readonly object gate = new();
    private readonly Stack<Frame> free = new(3);
    private int allocatedBuffers = 1;
    private readonly AutoResetEvent available = new(false);
    private readonly AutoResetEvent rateChanged = new(false);
    private readonly ManualResetEvent stopping = new(false);
    private readonly IFrameSource source;
    private readonly IFramePolicy policy;
    private readonly CaptureRates? captureRates;
    private readonly TouchLoop touch;
    private readonly Thread capture;
    private readonly Thread recognition;
    private readonly long startedAt = Qpc.Now;
    private Frame? latest;
    private TaskCompletionSource<byte[]>? screenshot;
    private Exception? fault;
    private long sequence;
    private long captured;
    private long recognized;
    private long replaced;
    private long discarded;
    private long captureFailures;
    private int captureRate;
    private readonly Timing captureTiming = new();
    private readonly Timing waitTiming = new();
    private readonly Timing inferenceTiming = new();
    private readonly Timing decisionTiming = new();

    public FrameLoop(IFrameSource source, IFramePolicy policy, TouchLoop touch, CaptureRates? captureRates = null)
    {
        this.source = source;
        this.policy = policy;
        this.touch = touch;
        this.captureRates = captureRates;
        free.Push(new Frame());
        captureRate = Math.Clamp(captureRates?.For(policy.CaptureMode) ?? FullRate, 1, FullRate);
        capture = new Thread(() => Run(Capture)) { Name = "MuMu capture", IsBackground = true };
        recognition = new Thread(() => Run(Recognize)) { Name = "Frame recognition", IsBackground = true };
        recognition.Start();
        capture.Start();
    }

    public Exception? Fault => Volatile.Read(ref fault);
    public int TargetCaptureRate => Volatile.Read(ref captureRate);

    public async Task<byte[]> Snapshot(CancellationToken cancellation)
    {
        var request = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellation.Register(() => request.TrySetCanceled(cancellation));
        Interlocked.Exchange(ref screenshot, request)?.TrySetCanceled();
        try
        {
            return await request.Task;
        }
        finally
        {
            Interlocked.CompareExchange(ref screenshot, null, request);
        }
    }

    public object Metrics(object? ocr = null)
    {
        long received = Interlocked.Read(ref captured);
        long processed = Interlocked.Read(ref recognized);
        long overwritten = Interlocked.Read(ref replaced);
        double seconds = Stopwatch.GetElapsedTime(startedAt).TotalSeconds;
        return new
        {
            captured = received, recognized = processed, replaced = overwritten,
            discarded = Interlocked.Read(ref discarded),
            captureFailures = Interlocked.Read(ref captureFailures),
            frameBuffers = Volatile.Read(ref allocatedBuffers),
            targetCaptureHz = TargetCaptureRate, captureHz = received / seconds, recognitionHz = processed / seconds,
            dropRate = received == 0 ? 0 : (double)overwritten / received,
            capture = captureTiming.Snapshot(), inferenceWait = waitTiming.Snapshot(),
            inference = inferenceTiming.Snapshot(), decision = decisionTiming.Snapshot(),
            touch = touch.Metrics(), ocr
        };
    }

    private void Run(Action action)
    {
        try
        {
            action();
        }
        catch (Exception error)
        {
            Interlocked.CompareExchange(ref fault, error, null);
            stopping.Set();
            available.Set();
            _ = touch.Pause();
        }
    }

    private void Capture()
    {
        using var timer = new DeadlineWait(stopping, rateChanged);
        long next = Qpc.Now;
        long unavailableSince = 0;
        while (!stopping.WaitOne(0))
        {
            if (touch.TryStamp(++sequence, out FrameStamp stamp))
            {
                Frame? frame;
                lock (gate)
                    free.TryPop(out frame);
                // Only recognition and the latest slot can already own a buffer.
                if (frame is null)
                {
                    frame = new Frame();
                    Interlocked.Increment(ref allocatedBuffers);
                }
                frame.Stamp = stamp;
                try
                {
                    source.Capture(frame.Pixels);
                    unavailableSince = 0;
                }
                catch (FrameCaptureUnavailableException error)
                {
                    Interlocked.Increment(ref captureFailures);
                    lock (gate)
                    {
                        free.Push(frame);
                        if (latest is { } old)
                        {
                            free.Push(old);
                            latest = null;
                        }
                    }
                    if (unavailableSince == 0)
                    {
                        unavailableSince = Qpc.Now;
                        touch.ChangeScene(stamp);
                    }
                    else if (Qpc.Now - unavailableSince >= Qpc.Milliseconds(8000))
                        throw new InvalidOperationException("MuMu 画面连续八秒未恢复。", error);
                    next = Qpc.Now + Qpc.Milliseconds(35);
                    timer.Until(next);
                    continue;
                }
                frame.Captured = Qpc.Now;
                captureTiming.Record(stamp.CapturedAt, frame.Captured);
                Interlocked.Increment(ref captured);
                if (Interlocked.Exchange(ref screenshot, null) is { Task.IsCompleted: false } requested)
                    requested.TrySetResult((byte[])frame.Pixels.Clone());
                lock (gate)
                {
                    if (latest is not null)
                    {
                        free.Push(latest);
                        Interlocked.Increment(ref replaced);
                    }
                    latest = frame;
                }
                available.Set();
            }
            else
                unavailableSince = 0;
            // A newly recognized battle must not wait out the previous work-frame period.
            long earliest = Qpc.Now;
            while (!stopping.WaitOne(0))
            {
                long due = Math.Max(next + Stopwatch.Frequency / Volatile.Read(ref captureRate), earliest);
                if (Qpc.Now >= due)
                {
                    next = due;
                    break;
                }
                timer.Until(due);
            }
        }
    }

    private void Recognize()
    {
        while (!stopping.WaitOne(0))
        {
            Frame? frame;
            lock (gate)
            {
                frame = latest;
                latest = null;
            }
            if (frame is null)
            {
                available.WaitOne();
                continue;
            }
            try
            {
                long start = Qpc.Now;
                if (!touch.IsCurrent(frame.Stamp))
                {
                    Interlocked.Increment(ref discarded);
                    continue;
                }
                waitTiming.Record(frame.Captured, start);
                policy.Recognize(frame.Stamp, frame.Pixels);
                long inferenceEnd = Qpc.Now;
                inferenceTiming.Record(start, inferenceEnd);
                Interlocked.Increment(ref recognized);
                if (touch.IsCurrent(frame.Stamp) && !stopping.WaitOne(0))
                    policy.Decide(frame.Stamp, touch);
                else
                    Interlocked.Increment(ref discarded);
                int rate = Math.Clamp(captureRates?.For(policy.CaptureMode) ?? policy.CaptureRate, 1, FullRate);
                if (Interlocked.Exchange(ref captureRate, rate) != rate)
                    rateChanged.Set();
                decisionTiming.Record(inferenceEnd, Qpc.Now);
            }
            finally
            {
                lock (gate)
                    free.Push(frame);
            }
        }
    }

    public void Dispose()
    {
        stopping.Set();
        available.Set();
        capture.Join();
        recognition.Join();
        Interlocked.Exchange(ref screenshot, null)?.TrySetCanceled();
        available.Dispose();
        rateChanged.Dispose();
        stopping.Dispose();
    }
}
