using System.Collections.Concurrent;
using System.Diagnostics;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed record HayabusaHitEvent(string Message, long Frame, long CapturedAt, long Frequency, long ElapsedMs,
    string Role, string? Board, string? BoardName, string? TeachingPlan, ScreenPoint Player, long PlayerAgeMs, ScreenPoint Hit, int? RopeY, string? Side,
    string? LastDodge, long? SinceDodgeMs);

internal sealed class HayabusaDamageLog : IDisposable
{
    private sealed record Press(string Move, FrameStamp Frame, Task<bool> Receipt, TouchDownTiming Timing);
    private readonly record struct Sample(FrameStamp Frame, PlayerBody Player, bool CurrentPlayer, long PlayerAge,
        long Elapsed, bool Relayed, string? Board, string? BoardName, string? Plan, int? RopeY,
        (string Move, long Started)? Dodge, Rect Bounds);
    private const int EventCapacity = 32;
    private readonly Queue<Press> pending = new();
    private readonly ConcurrentQueue<HayabusaHitEvent> hits = new();
    private readonly AutoResetEvent ready = new(false);
    private readonly Mat pixels = new(109, 121, MatType.CV_8UC4);
    private readonly Thread worker;
    private (FrameStamp Frame, PlayerBody Player)? seenPlayer;
    private (string Move, long Started)? lastDodge;
    private long generation;
    private bool wasRelayed;
    private Sample sample;
    private int busy;
    private int queued;
    private int reportedFault;
    private int stopping;
    private Exception? fault;
    private long detectedGeneration, lastFlash;
    private int clearFrames;
    private bool detectedRelay;

    public HayabusaDamageLog(Action? beforeDetection = null)
    {
        worker = new Thread(() => Detect(beforeDetection)) { IsBackground = true, Name = "Hayabusa hit debug", Priority = ThreadPriority.BelowNormal };
        worker.Start();
    }

    public void TrackPress(string move, FrameStamp frame, Task<bool> pressed, TouchDownTiming timing)
    {
        if (pending.Count == EventCapacity) pending.Dequeue();
        pending.Enqueue(new(move, frame, pressed, timing));
    }

    // The gameplay thread sends only a small pixel region and value metadata.
    // A busy debug worker drops the incoming sample before copying any pixels.
    public unsafe bool TryObserve(GameScreen screen, Mat rgba, long elapsed, bool relayed, (string Id, string Name)? plan)
    {
        var frame = screen.Frame;
        if (frame.Generation != generation || wasRelayed != relayed)
        {
            generation = frame.Generation;
            if (wasRelayed != relayed) pending.Clear();
            wasRelayed = relayed;
            seenPlayer = null;
            lastDodge = null;
        }
        while (pending.TryPeek(out var press))
        {
            if (press.Frame.Generation != generation)
            {
                pending.Dequeue();
                continue;
            }
            if (!press.Receipt.IsCompleted) break;
            long started = Volatile.Read(ref press.Timing.Started);
            if (started > frame.CapturedAt) break;
            pending.Dequeue();
            if (started > 0 && press.Receipt.IsCompletedSuccessfully && press.Receipt.Result)
                lastDodge = (press.Move, started);
        }
        if (screen.Player is { } located) seenPlayer = (frame, located);
        if (Volatile.Read(ref stopping) != 0 || Volatile.Read(ref fault) is not null || Volatile.Read(ref busy) != 0 ||
            seenPlayer is not { } current || frame.CapturedAt - current.Frame.CapturedAt > Qpc.Milliseconds(180) ||
            rgba.Type() != MatType.CV_8UC4) return false;
        var bounds = HayabusaHitVision.SearchBounds(rgba.Cols, rgba.Rows, current.Player);
        if (bounds.Width <= 0 || bounds.Height <= 0) return false;

        int width = (bounds.Width + 54) * 4;
        int sourceStride = checked((int)rgba.Step()), targetStride = checked((int)pixels.Step());
        byte* source = (byte*)rgba.Ptr(bounds.Top - 12) + (bounds.Left - 27) * 4;
        byte* target = (byte*)pixels.Ptr(0);
        for (int y = 0; y < bounds.Height + 24; y++, source += sourceStride, target += targetStride)
            new ReadOnlySpan<byte>(source, width).CopyTo(new Span<byte>(target, width));
        var recentDodge = lastDodge is { } last && frame.CapturedAt - last.Started <= Qpc.Milliseconds(3000) ? lastDodge : null;
        sample = new(frame, current.Player, current.Frame == frame, frame.CapturedAt - current.Frame.CapturedAt,
            elapsed, relayed, screen.Formation?.Id ?? plan?.Id, screen.Formation?.Name ?? plan?.Name,
            plan?.Id, screen.RopeHeight, recentDodge, bounds);
        Volatile.Write(ref busy, 1);  // Single producer owns the buffer until this publication.
        ready.Set();
        return true;
    }

    private void Detect(Action? beforeDetection)
    {
        while (true)
        {
            ready.WaitOne();
            if (Volatile.Read(ref busy) != 0)
            {
                try { beforeDetection?.Invoke(); Record(sample); }
                catch (Exception error) { Volatile.Write(ref fault, error); return; }
                finally { Volatile.Write(ref busy, 0); }
            }
            if (Volatile.Read(ref stopping) != 0) return;
        }
    }

    private void Record(Sample value)
    {
        var frame = value.Frame;
        if (frame.Generation != detectedGeneration || detectedRelay != value.Relayed)
        {
            detectedGeneration = frame.Generation;
            detectedRelay = value.Relayed;
            lastFlash = 0;
            clearFrames = 0;
        }
        if (HayabusaHitVision.Read(pixels, value.Player, value.Bounds, value.Bounds.Left - 27, value.Bounds.Top - 12) is not { } hit)
        {
            if (lastFlash > 0 && value.CurrentPlayer && ++clearFrames >= 2) lastFlash = 0;
            return;
        }
        bool newFlash = lastFlash == 0 || frame.CapturedAt - lastFlash > Qpc.Milliseconds(200);
        lastFlash = frame.CapturedAt;
        clearFrames = 0;
        if (!newFlash || Volatile.Read(ref queued) >= EventCapacity) return;

        var body = value.Player;
        int x = (int)Math.Round((body.Left + body.Right) / 2), y = (int)Math.Round((body.Top + body.Bottom) / 2);
        string role = value.Relayed ? "接力" : "主忍";
        string? side = value.CurrentPlayer && value.RopeY is { } rope ? Math.Abs(y - rope) <= 10 ? "绳边" : y > rope ? "绳下" : "绳上" : null;
        long elapsedMs = ToMs(value.Elapsed);
        long? sinceDodgeMs = value.Dodge is { } recent ? ToMs(frame.CapturedAt - recent.Started) : null;
        string movement = value.Dodge is { } previous ? $" · {sinceDodgeMs} 毫秒前{MoveName(previous.Move)}" : "";
        string boardLabel = value.BoardName is null ? "" : $" · {value.BoardName}";
        string sideLabel = side is null ? "" : $" · {side}";
        string message = $"受伤 · {role} · {TimeSpan.FromMilliseconds(elapsedMs):mm\\:ss\\.fff}{boardLabel}{sideLabel}{movement} · 帧 {frame.Sequence}";
        Interlocked.Increment(ref queued);
        hits.Enqueue(new(message, frame.Sequence, frame.CapturedAt, Stopwatch.Frequency, elapsedMs, role, value.Board, value.BoardName,
            value.Plan, new(x, y), ToMs(value.PlayerAge), hit, value.RopeY, side, value.Dodge?.Move, sinceDodgeMs));
    }

    public void Report(Action<HayabusaHitEvent> publish, Action<string>? diagnose = null)
    {
        if (Volatile.Read(ref fault) is { } error && Interlocked.Exchange(ref reportedFault, 1) == 0)
            diagnose?.Invoke($"受伤调试检测已关闭：{error.Message}");
        while (hits.TryDequeue(out var hit))
        {
            Interlocked.Decrement(ref queued);
            publish(hit);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref stopping, 1) != 0) return;
        ready.Set();
        worker.Join();
        pixels.Dispose();
        ready.Dispose();
    }

    private static long ToMs(long qpc) => (long)Math.Round(qpc * 1000d / Stopwatch.Frequency);

    private static string MoveName(string move) => move switch
    {
        nameof(HayabusaMove.Jump) => "起跳",
        nameof(HayabusaMove.FlipUp) => "上翻",
        nameof(HayabusaMove.FlipDown) => "下翻",
        nameof(HayabusaMove.Drop) => "下落",
        nameof(HayabusaMove.Roll) => "翻滚",
        nameof(HayabusaMove.RecoverRope) => "尝试回绳",
        _ => move
    };
}
