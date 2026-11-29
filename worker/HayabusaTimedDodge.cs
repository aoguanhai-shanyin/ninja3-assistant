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

    public static int Verify()
    {
        var dodge = new HayabusaTimedDodge();
        int checks = 0;
        long origin = Qpc.Milliseconds(10_000), sequence = 0;
        FrameStamp Frame(int ms, long generation = 1) => new(++sequence, generation, origin + Qpc.Milliseconds(ms));
        var steps = new HayabusaTimedStep[] { new(150, HayabusaMove.Jump), new(1450, HayabusaMove.Drop),
            new(4800, HayabusaMove.FlipDown) };
        void Start() => dodge.Start(Frame(0), 7, origin, steps);
        void Check(bool condition)
        {
            if (!condition) throw new InvalidDataException($"板型定时回放第 {checks + 1} 项失败。");
            checks++;
        }
        HayabusaTimedTap? At(int ms, long epoch = 7, long generation = 1)
        {
            var frame = Frame(ms, generation);
            return dodge.Next(frame, epoch, frame.CapturedAt);
        }
        HayabusaTimedTap Expect(int ms, int offset, HayabusaMove move)
        {
            var tap = At(ms);
            Check(tap.HasValue && tap.Value.Move == move && tap.Value.Due == origin + Qpc.Milliseconds(Math.Max(offset, ms))
                && tap.Value.Deadline == origin + Qpc.Milliseconds(offset + 35)
                && tap.Value.ReleaseAt == origin + Qpc.Milliseconds(offset + 60));
            return tap!.Value;
        }

        Start();
        Check(At(49) is null && dodge.Active);
        var jump = Expect(50, 150, HayabusaMove.Jump);
        var pending = new TaskCompletionSource<bool>();
        dodge.Submitted(jump, pending.Task);
        Check(At(150) is null && dodge.Active);
        pending.SetResult(false);
        var retry = Expect(175, 150, HayabusaMove.Jump);
        dodge.Submitted(retry, Task.FromResult(true));
        Check(At(209) is null && dodge.Active);
        Check(At(210) is null && dodge.Active);
        var drop = Expect(1350, 1450, HayabusaMove.Drop);
        dodge.Submitted(drop, Task.FromResult(true));
        Check(At(3000) is null && dodge.Active);
        Check(At(4699) is null && dodge.Active);
        var last = Expect(4700, 4800, HayabusaMove.FlipDown);
        dodge.Submitted(last, Task.FromResult(true));
        Check(At(4859) is null && dodge.Active);
        Check(At(4860) is null && dodge.Completed);

        Start();
        dodge.Submitted(Expect(50, 150, HayabusaMove.Jump), Task.FromResult(false));
        Check(At(186) is null && !dodge.Active && !dodge.Completed);
        Start();
        dodge.Submitted(Expect(50, 150, HayabusaMove.Jump), new TaskCompletionSource<bool>().Task);
        Check(At(211) is null && !dodge.Active);
        Start();
        var stale = Expect(50, 150, HayabusaMove.Jump);
        Check(At(65, generation: 2) is null && !dodge.Active);
        dodge.Submitted(stale, Task.FromResult(true));
        Check(At(150, generation: 2) is null && !dodge.Active);
        Start();
        Check(At(60, epoch: 8) is null && !dodge.Active);
        Start();
        var paused = Expect(50, 150, HayabusaMove.Jump);
        dodge.Cancel();
        dodge.Submitted(paused, Task.FromResult(true));
        Check(At(150) is null && !dodge.Active);

        dodge.Start(Frame(0), 7, origin, [new(100, HayabusaMove.Jump), new(175, HayabusaMove.Drop)]);
        var closePair = Expect(35, 100, HayabusaMove.Jump);
        dodge.Submitted(closePair, Task.FromResult(true));
        Check(At(159) is null); // The next tap is within its lookahead, but the first finger is still reserved.
        var landing = Expect(160, 175, HayabusaMove.Drop);
        dodge.Submitted(landing, Task.FromResult(true));
        Check(At(235) is null && !dodge.Active);
        Start();
        var same = Frame(70);
        Check(dodge.Next(same, 7, same.CapturedAt).HasValue && dodge.Next(same, 7, same.CapturedAt) is null);
        Check(At(2500) is null && !dodge.Active);
        return checks;
    }
}
