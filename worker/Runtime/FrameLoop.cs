using System.Diagnostics;

namespace Ninja3Worker;

internal readonly record struct FrameStamp(long Sequence, long Generation, long CapturedAt);
internal sealed class FrameCaptureUnavailableException(string message) : Exception(message);

// Keep the regionalWatch wire name for the shared standby rate used by region chat and S boards.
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
    bool IsGameDisplay() => true;
}

internal interface IFramePolicy
{
    int CaptureRate => FrameLoop.FullRate;
    CaptureContext CaptureMode => CaptureContext.Work;
    // Weekend menus use the combat rate but can still show a maintenance banner.
    bool CanCheckMaintenance => CaptureMode != CaptureContext.Combat;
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
    private readonly RunDiagnostics? diagnostics;
    private readonly RuntimePulse pulse = new();
    private FrameBudget budget = FrameBudget.Solo;
    private volatile CaptureContext context;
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

    public FrameLoop(IFrameSource source, IFramePolicy policy, TouchLoop touch, CaptureRates? captureRates = null,
        RunDiagnostics? diagnostics = null)
    {
        this.source = source;
        this.policy = policy;
        this.touch = touch;
        this.captureRates = captureRates;
        this.diagnostics = diagnostics;
        context = policy.CaptureMode;
        free.Push(new Frame());
        captureRate = Math.Clamp(captureRates?.For(policy.CaptureMode) ?? FullRate, 1, FullRate);
        capture = new Thread(() => Run(Capture)) { Name = "MuMu capture", IsBackground = true };
        recognition = new Thread(() => Run(Recognize)) { Name = "Frame recognition", IsBackground = true };
        recognition.Start();
        capture.Start();
    }

    public Exception? Fault => Volatile.Read(ref fault);
    public int TargetCaptureRate => Volatile.Read(ref budget).Limit(Volatile.Read(ref captureRate), context);

    internal void SetBudget(FrameBudget next)
    {
        if (next.IsValid && Interlocked.Exchange(ref budget, next) != next) rateChanged.Set();
    }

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

    public object Metrics(object? ocr = null, bool live = false)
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
            touch = touch.Metrics(), ocr, diagnostics = diagnostics?.Metrics(),
            live = live ? pulse.Sample(received, processed, context, Volatile.Read(ref budget)) : null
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
        FrameBudget? previousBudget = null;
        long previousPeriod = 0;
        long unavailableSince = 0;
        long? confirmingGeneration = null;
        bool announced = false;
        int recoverySeconds = diagnostics is null ? 8 : 60;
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
                    if (announced)
                    {
                        // A single good frame between SDK failures must not re-enable touch.
                        if (!source.IsGameDisplay() || Qpc.Now - stamp.CapturedAt > Qpc.Milliseconds(500))
                            throw new FrameCaptureUnavailableException("MuMu 尚未提供当前游戏的新画面。");
                        if (confirmingGeneration != stamp.Generation || !touch.IsCurrent(stamp))
                        {
                            confirmingGeneration = stamp.Generation;
                            lock (gate) free.Push(frame);
                            next = Qpc.Now + Qpc.Milliseconds(50);
                            timer.Until(next);
                            continue;
                        }
                        diagnostics?.CaptureStatus("恢复成功 · MuMu 已连续取得两帧游戏画面。");
                        announced = false;
                        confirmingGeneration = null;
                    }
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
                    confirmingGeneration = null;
                    if (unavailableSince == 0)
                    {
                        unavailableSince = stamp.CapturedAt;
                        touch.ChangeScene(stamp);
                    }
                    long elapsed = Qpc.Now - unavailableSince;
                    if (!announced && elapsed >= Qpc.Milliseconds(250))
                    {
                        announced = true;
                        diagnostics?.CaptureStatus("自动恢复 · MuMu 画面中断，已撤销操作，等待游戏画面。" + error.Message);
                    }
                    if (elapsed >= Qpc.Milliseconds(recoverySeconds * 1000))
                    {
                        string message = $"MuMu 画面连续 {recoverySeconds} 秒未恢复。";
                        diagnostics?.CaptureStatus("恢复失败 · " + message + error.Message);
                        throw new InvalidOperationException(message, error);
                    }
                    int delay = elapsed >= Qpc.Milliseconds(2000) ? 1000 : announced ? 250 : 35;
                    next = Qpc.Now + Qpc.Milliseconds(delay);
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
            {
                unavailableSince = 0;
                confirmingGeneration = null;
            }
            // A newly recognized battle must not wait out the previous work-frame period.
            long earliest = Qpc.Now;
            while (!stopping.WaitOne(0))
            {
                var share = Volatile.Read(ref budget);
                var mode = context;
                long period = Stopwatch.Frequency / share.Limit(Volatile.Read(ref captureRate), mode);
                long due = Math.Max(next + period, earliest);
                if (share.Count > 1 && mode == CaptureContext.Work &&
                    (previousBudget != share || previousPeriod != period)) due = share.Align(due, period);
                if (Qpc.Now >= due)
                {
                    next = due;
                    previousBudget = mode == CaptureContext.Work ? share : null;
                    previousPeriod = period;
                    break;
                }
                timer.Until(due);
            }
        }
    }

    private void Recognize()
    {
        if (diagnostics is not null) RunDiagnostics.FrameMatches = new();
        Func<object> snapshot = () => Metrics();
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
                RunDiagnostics.FrameMatches?.Reset();
                policy.Recognize(frame.Stamp, frame.Pixels);
                long inferenceEnd = Qpc.Now;
                inferenceTiming.Record(start, inferenceEnd);
                Interlocked.Increment(ref recognized);
                if (touch.IsCurrent(frame.Stamp) && !stopping.WaitOne(0))
                    policy.Decide(frame.Stamp, touch);
                else
                    Interlocked.Increment(ref discarded);
                var previous = context;
                context = policy.CaptureMode;
                int rate = Math.Clamp(captureRates?.For(context) ?? policy.CaptureRate, 1, FullRate);
                if (Interlocked.Exchange(ref captureRate, rate) != rate || previous != context)
                    rateChanged.Set();
                decisionTiming.Record(inferenceEnd, Qpc.Now);
                diagnostics?.Observe(frame.Stamp, frame.Pixels, snapshot);
            }
            catch (Exception error)
            {
                diagnostics?.Observe(frame.Stamp, frame.Pixels, snapshot, "帧处理失败 · " + error.GetType().Name);
                throw;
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
        if ((Fault ?? touch.Fault) is { } failure)
            diagnostics?.Fault("运行中断 · " + failure.GetType().Name, () => Metrics());
        Interlocked.Exchange(ref screenshot, null)?.TrySetCanceled();
        available.Dispose();
        rateChanged.Dispose();
        stopping.Dispose();
    }
}
