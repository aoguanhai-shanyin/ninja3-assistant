using System.Buffers;
using System.Threading.Channels;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class OcrQueue : IAsyncDisposable
{
    private sealed record Request(FrameStamp Frame, string Region, byte[] Bgra, int Width, int Height,
        long EnqueuedAt, int X, int Y);
    internal sealed record Word(string Text, int X, int Y, int Width, int Height)
    {
        public ScreenPoint Center => new(X + Width / 2, Y + Height / 2);
    }
    internal sealed record Result(FrameStamp Frame, string Region, string? Text, Exception? Error, Word[] Words);

    private OnnxOcr? engine;
    private readonly string assets;
    private readonly int idleUnloadAfterMs;
    private readonly int simulatedDelayMs;
    private readonly Channel<Request> requests;
    private readonly Task consumer;
    private readonly Timing wait = new();
    private readonly Timing recognition = new();
    private Result? latest;
    private Request? outstanding;
    private long dropped;
    private long failed;
    private long submissions;
    private long engineUnloads;
    internal long Submissions => Interlocked.Read(ref submissions);
    internal long EngineUnloads => Interlocked.Read(ref engineUnloads);

    public OcrQueue(string? assets = null, int simulatedDelayMs = 0, int idleUnloadAfterMs = 0)
    {
        this.assets = assets ?? Path.Combine(AppContext.BaseDirectory, "assets");
        this.simulatedDelayMs = simulatedDelayMs;
        this.idleUnloadAfterMs = idleUnloadAfterMs;
        if (simulatedDelayMs == 0)
            engine = OnnxOcr.Open(this.assets).GetAwaiter().GetResult();
        requests = Channel.CreateBounded<Request>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropOldest
        }, request =>
        {
            ArrayPool<byte>.Shared.Return(request.Bgra);
            Interlocked.Increment(ref dropped);
        });
        consumer = Task.Run(Consume);
    }

    public void Submit(FrameStamp stamp, string region, Mat bgra, Rect area)
    {
        using var crop = new Mat(bgra, area);
        Submit(stamp, region, crop, area.X, area.Y);
    }

    public unsafe void Submit(FrameStamp stamp, string region, Mat bgra, int x = 0, int y = 0)
    {
        int width = bgra.Width;
        int height = bgra.Height;
        if (bgra.Type() != MatType.CV_8UC4 ||
            width is <= 0 or > FrameLoop.Width || height is <= 0 or > FrameLoop.Height)
            throw new ArgumentException("OCR expects a BGRA region inside a 1280×720 frame.", nameof(bgra));
        int rowBytes = width * 4;
        int length = rowBytes * height;
        byte[] pixels = ArrayPool<byte>.Shared.Rent(length);
        if (bgra.IsContinuous())
            new ReadOnlySpan<byte>((void*)bgra.Data, length).CopyTo(pixels);
        else
            for (int row = 0; row < height; row++)
                new ReadOnlySpan<byte>((void*)bgra.Ptr(row), rowBytes).CopyTo(pixels.AsSpan(row * rowBytes));
        var request = new Request(stamp, region, pixels, width, height, Qpc.Now, x, y);
        Volatile.Write(ref outstanding, request);
        if (!requests.Writer.TryWrite(request))
        {
            Interlocked.CompareExchange(ref outstanding, null, request);
            ArrayPool<byte>.Shared.Return(pixels);
        }
        else Interlocked.Increment(ref submissions);
    }

    // Keep the caller's evidence paired with queued/running OCR, even if CPU
    // contention pushes recognition past its normal resubmit interval.
    public bool RequestExpired(FrameStamp sent, long now, int minimumWaitMs) =>
        now - sent.CapturedAt > Qpc.Milliseconds(minimumWaitMs) &&
        Volatile.Read(ref outstanding)?.Frame != sent && Volatile.Read(ref latest)?.Frame != sent;

    // Callers supply a visual guard evaluated against the current frame.
    public Result? TakeConfirmed(FrameStamp current, Func<Result, bool> confirms)
    {
        Result? result = Volatile.Read(ref latest);
        if (result is null || current.Sequence <= result.Frame.Sequence)
            return null;
        if (!ReferenceEquals(Interlocked.CompareExchange(ref latest, null, result), result) ||
            result.Frame.Generation != current.Generation)
            return null;
        return confirms(result) ? result : null;
    }

    public object Metrics() => new
    {
        dropped = Interlocked.Read(ref dropped), failed = Interlocked.Read(ref failed),
        submitted = Submissions,
        engineUnloads = EngineUnloads,
        wait = wait.Snapshot(), recognition = recognition.Snapshot()
    };

    private async Task Consume()
    {
        while (await WaitForRequest().ConfigureAwait(false) && requests.Reader.TryRead(out var request))
        {
            long start = Qpc.Now;
            wait.Record(request.EnqueuedAt, start);
            try
            {
                string text;
                Word[] words = [];
                if (simulatedDelayMs != 0)
                {
                    await Task.Delay(simulatedDelayMs).ConfigureAwait(false);
                    text = "simulated OCR";
                }
                else
                {
                    // Rewarm on the OCR consumer, never on capture, recognition or input threads.
                    engine ??= await OnnxOcr.Open(assets).ConfigureAwait(false);
                    var result = engine.Recognize(request.Bgra.AsSpan(0, request.Width * request.Height * 4),
                        request.Width, request.Height);
                    text = result.Text;
                    words = result.Words;
                    if (request.X != 0 || request.Y != 0)
                        for (int i = 0; i < words.Length; i++)
                            words[i] = words[i] with { X = words[i].X + request.X, Y = words[i].Y + request.Y };
                }
                Volatile.Write(ref latest, new(request.Frame, request.Region, text, null, words));
            }
            catch (Exception error)
            {
                Interlocked.Increment(ref failed);
                Volatile.Write(ref latest, new(request.Frame, request.Region, null, error, []));
            }
            finally
            {
                Interlocked.CompareExchange(ref outstanding, null, request);
                ArrayPool<byte>.Shared.Return(request.Bgra);
                recognition.Record(start, Qpc.Now);
            }
        }
    }

    private async ValueTask<bool> WaitForRequest()
    {
        if (requests.Reader.TryPeek(out _)) return true;
        if (engine is null || idleUnloadAfterMs == 0)
            return await requests.Reader.WaitToReadAsync().ConfigureAwait(false);
        using var idle = new CancellationTokenSource(idleUnloadAfterMs);
        try { return await requests.Reader.WaitToReadAsync(idle.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (idle.IsCancellationRequested)
        {
            engine.Dispose();
            engine = null;
            Interlocked.Increment(ref engineUnloads);
            return await requests.Reader.WaitToReadAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        requests.Writer.TryComplete();
        await consumer.ConfigureAwait(false);
        engine?.Dispose();
    }
}
