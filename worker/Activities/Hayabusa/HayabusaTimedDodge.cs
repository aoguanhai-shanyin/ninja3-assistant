namespace Ninja3Worker;

internal readonly record struct HayabusaTimedStep(int OffsetMs, HayabusaMove Move);
internal readonly record struct HayabusaTimedTap(HayabusaMove Move, long Due, long Deadline, long ReleaseAt)
{
    public const int Finger = 5;
    public const int HoldMs = 25;

    public bool Submit(FrameStamp frame, ScreenPoint point, TouchLoop touch, TaskCompletionSource<bool> pressed,
        TouchDownTiming? timing = null)
    {
        long now = Qpc.Now;
        return touch.Submit(new(frame, now, ReleaseAt, Finger, false,
            [new(point.X, point.Y, Due, Deadline, ReleaseAt, Due <= now, HoldMs)], pressed, timing));
    }
}

internal sealed class HayabusaTimedDodge
{
    private HayabusaTimedStep[] steps = [];
    private int index;
    private long generation, epoch, origin, lastOfferedFrame;
    private HayabusaTimedTap? offered;
    private Task<bool>? receipt;

    public bool Active => index < steps.Length;
    public bool Completed => steps.Length != 0 && index == steps.Length;
    public int StepNumber => index + 1;

    public void Start(FrameStamp frame, long boardEpoch, long anchor, HayabusaTimedStep[] steps)
    {
        Cancel();
        int previous = -1;
        foreach (var step in steps)
        {
            if (step.OffsetMs <= previous || step.Move is not (HayabusaMove.FlipUp or HayabusaMove.FlipDown or
                HayabusaMove.Jump or HayabusaMove.Drop or HayabusaMove.Roll))
                throw new ArgumentException("板型时间轴需要按时间严格递增的躲避动作。", nameof(steps));
            previous = step.OffsetMs;
        }
        this.steps = steps;
        generation = frame.Generation;
        epoch = boardEpoch;
        origin = anchor;
        lastOfferedFrame = frame.Sequence - 1;
    }

    public HayabusaTimedTap? Next(FrameStamp frame, long boardEpoch, long now)
    {
        if (!Active) return null;
        if (frame.Generation != generation || boardEpoch != epoch)
        {
            Cancel();
            return null;
        }
        if (receipt is not null && offered is { } submitted)
        {
            if (!receipt.IsCompleted)
            {
                if (now > submitted.ReleaseAt) Cancel();
                return null;
            }
            if (receipt.IsCompletedSuccessfully && receipt.Result)
            {
                // Replacing the active plan would immediately lift a finger that is still down.
                if (now < submitted.ReleaseAt) return null;
                index++;
            }
            offered = null;
            receipt = null;
            if (!Active) return null;
        }

        var step = steps[index];
        long target = origin + Qpc.Milliseconds(step.OffsetMs);
        long deadline = target + Qpc.Milliseconds(35);
        if (now > deadline)
        {
            Cancel();
            return null;
        }
        if (frame.Sequence <= lastOfferedFrame || now < frame.CapturedAt ||
            now - frame.CapturedAt > Qpc.Milliseconds(200) || target - now > Qpc.Milliseconds(100))
            return null;

        lastOfferedFrame = frame.Sequence;
        offered = new(step.Move, Math.Max(target, frame.CapturedAt), deadline, deadline + Qpc.Milliseconds(HayabusaTimedTap.HoldMs));
        return offered;
    }

    public void Submitted(HayabusaTimedTap tap, Task<bool> pressed)
    {
        if (Active && offered == tap && receipt is null) receipt = pressed;
    }

    public void Cancel()
    {
        steps = [];
        index = 0;
        offered = null;
        receipt = null;
    }
}
