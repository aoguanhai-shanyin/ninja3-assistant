using System.Collections.Immutable;

namespace Ninja3Worker;

internal interface ITouchDevice
{
    IDisposable? Connect() => null;
    bool TryDown(int finger, int x, int y, long deadline, out long started);
    void Up(int finger);
}

internal readonly record struct TouchStep(int X, int Y, long Due, long Deadline, long Release,
    bool Immediate, int HoldMs = 0);

internal sealed class TouchDownTiming
{
    public long Started;
}

internal sealed record TouchPlan(FrameStamp Frame, long SubmittedAt, long ExpiresAt, int Finger,
    bool Continuous, ImmutableArray<TouchStep> Steps, TaskCompletionSource<bool>? Pressed = null, TouchDownTiming? Timing = null);

internal sealed class TouchLoop : IDisposable
{
    private sealed class Finger
    {
        public long Revision;
        public TouchPlan? Pending;
        public TouchPlan? Active;
        public TouchPlan? Repeating;
        public readonly TouchDownTiming LastTap = new();
        public int Next;
        public bool Held;
        public long ReleaseAt;
    }

    private readonly Finger[] fingers = Enumerable.Range(0, 6).Select(_ => new Finger()).ToArray();
    private readonly object gate = new();
    private readonly AutoResetEvent changed = new(false);
    private readonly ITouchDevice device;
    private readonly Thread thread;
    private readonly TaskCompletionSource initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Timing waiting = new();
    private readonly Timing sdk = new();
    private readonly Timing immediate = new();
    private readonly Timing scheduled = new();
    private TaskCompletionSource? barrier;
    private long generation = 1;
    private bool running = true;
    private bool closing;
    private bool sceneChanged;
    private Exception? fault;
    private long offered;
    private long rejected;
    private long executed;
    private long expired;
    private long superseded;
    private long measureFrom = long.MaxValue;
    private readonly Timing measuredImmediate = new();

    public void MeasureImmediateFrom(FrameStamp frame) => Interlocked.Exchange(ref measureFrom, frame.CapturedAt);
    public TimingSummary MeasuredImmediate() => measuredImmediate.Snapshot();

    private readonly RunDiagnostics? diagnostics;

    public TouchLoop(ITouchDevice device, RunDiagnostics? diagnostics = null)
    {
        this.device = device;
        this.diagnostics = diagnostics;
        thread = new Thread(Run) { Name = "Touch execution", IsBackground = true };
        thread.Start();
    }

    public Exception? Fault => Volatile.Read(ref fault);
    public Task Initialized => initialized.Task;

    public bool TryStamp(long sequence, out FrameStamp stamp)
    {
        lock (gate)
        {
            stamp = new(sequence, generation, Qpc.Now);
            return running;
        }
    }

    public bool IsCurrent(FrameStamp frame)
    {
        lock (gate)
            return running && frame.Generation == generation;
    }

    public bool Submit(TouchPlan plan)
    {
        lock (gate)
        {
            if (!Admit(plan, Qpc.Now))
                return false;
            Queue(plan);
            changed.Set();
            return true;
        }
    }

    // Only this fixed-point builder can queue a second of discrete taps. Ordinary taps
    // keep their 200 ms horizon. A fresh observation renews the plan without restarting it.
    public bool RepeatTap(FrameStamp frame, int id, ScreenPoint point, int intervalMs)
    {
        if (id is < 0 or >= 6 || intervalMs is < 20 or > 1000) return false;
        lock (gate)
        {
            Finger finger = fingers[id];
            long now = Qpc.Now;
            if (!running || frame.Generation != generation || frame.Sequence <= finger.Revision ||
                now < frame.CapturedAt || now - frame.CapturedAt > Qpc.Milliseconds(200)) return false;
            if (finger.Repeating is { } current && current.ExpiresAt - now > Qpc.Milliseconds(500) &&
                current.Steps[0].X == point.X && current.Steps[0].Y == point.Y)
            {
                finger.Revision = frame.Sequence;
                return true;
            }

            long interval = Qpc.Milliseconds(intervalMs);
            long hold = Qpc.Milliseconds(15);
            long slack = Math.Min(interval - hold, Qpc.Milliseconds(15));
            long expires = frame.CapturedAt + Qpc.Milliseconds(1000);
            long first = Math.Max(now, Volatile.Read(ref finger.LastTap.Started) + interval);
            long latest = expires - hold - slack;
            if (first > latest) return false;
            var steps = ImmutableArray.CreateBuilder<TouchStep>((int)((latest - first) / interval) + 1);
            for (long due = first; due <= latest; due += interval)
                steps.Add(new(point.X, point.Y, due, due + slack, due + slack + hold, due == now, 15));
            var plan = new TouchPlan(frame, now, expires, id, false, steps.MoveToImmutable(), Timing: finger.LastTap);
            if (!IsValid(plan, repeatedTap: true)) return false;
            Interlocked.Add(ref offered, plan.Steps.Length);
            Queue(plan);
            finger.Repeating = plan;
            changed.Set();
            return true;
        }
    }

    public void StopRepeatedTaps(FrameStamp frame)
    {
        lock (gate)
        {
            for (int id = 0; id < fingers.Length; id++)
                if (fingers[id].Repeating is not null) Revoke(frame, id);
        }
    }

    public bool SubmitMovement(TouchPlan slide, TouchPlan jump)
    {
        if (slide.Finger != 1 || jump.Finger != 2 || !slide.Continuous || !jump.Continuous ||
            slide.Frame != jump.Frame)
            throw new ArgumentException("Movement requires paired plans for the slide and jump fingers.");
        lock (gate)
        {
            long now = Qpc.Now;
            Interlocked.Add(ref offered, slide.Steps.Length + jump.Steps.Length);
            if (!CanAdmit(slide, now) || !CanAdmit(jump, now))
            {
                Interlocked.Add(ref rejected, slide.Steps.Length + jump.Steps.Length);
                return false;
            }
            Queue(slide);
            Queue(jump);
            changed.Set();
            return true;
        }
    }

    private bool Admit(TouchPlan plan, long now)
    {
        Interlocked.Add(ref offered, plan.Steps.Length);
        if (CanAdmit(plan, now))
            return true;
        Interlocked.Add(ref rejected, plan.Steps.Length);
        return false;
    }

    private bool CanAdmit(TouchPlan plan, long now) =>
        IsValid(plan) && running && plan.Frame.Generation == generation &&
        plan.Frame.Sequence > fingers[plan.Finger].Revision && now >= plan.Frame.CapturedAt &&
        now - plan.Frame.CapturedAt <= Qpc.Milliseconds(200) && now < plan.ExpiresAt;

    private void Queue(TouchPlan plan)
    {
        Finger finger = fingers[plan.Finger];
        ReplacePending(finger, plan);
        finger.Revision = plan.Frame.Sequence;
    }

    public bool Revoke(FrameStamp stamp, int id)
    {
        lock (gate)
        {
            Finger finger = fingers[id];
            if (!running || stamp.Generation != generation || stamp.Sequence < finger.Revision)
                return false;
            ReplacePending(finger, new(stamp, Qpc.Now, 0, id, false, []));
            finger.Revision = stamp.Sequence;
            changed.Set();
            return true;
        }
    }

    public void RevokeMovement(FrameStamp stamp)
    {
        lock (gate)
        {
            if (!running || stamp.Generation != generation ||
                stamp.Sequence < Math.Max(fingers[1].Revision, fingers[2].Revision))
                return;
            for (int id = 1; id <= 2; id++)
                Queue(new(stamp, Qpc.Now, 0, id, false, []));
            changed.Set();
        }
    }

    public bool Swipe(FrameStamp stamp, ScreenPoint start, ScreenPoint end, int durationMs = 210,
        TaskCompletionSource<bool>? pressed = null)
    {
        long now = Qpc.Now;
        int intervals = durationMs == 210 ? 7 : 20;
        int lastMoveMs = durationMs == 210 ? 154 : durationMs - 30;
        long expires = now + Qpc.Milliseconds(durationMs);
        var steps = ImmutableArray.CreateBuilder<TouchStep>(intervals + 1);
        for (int i = 0; i <= intervals; i++)
        {
            long due = now + Qpc.Milliseconds(i * lastMoveMs / intervals);
            steps.Add(new(start.X + (end.X - start.X) * i / intervals, start.Y + (end.Y - start.Y) * i / intervals,
                due, due + Qpc.Milliseconds(18), expires, i == 0));
        }
        return Submit(new(stamp, now, expires, 1, true, steps.MoveToImmutable(), pressed));
    }

    private void ReplacePending(Finger finger, TouchPlan plan)
    {
        finger.Repeating = null;
        if (finger.Pending is { } previous)
        {
            Interlocked.Add(ref superseded, previous.Steps.Length);
            previous.Pressed?.TrySetResult(false);
        }
        finger.Pending = plan;
    }

    private static bool IsValid(TouchPlan plan, bool repeatedTap = false)
    {
        if (plan.Finger is < 0 or >= 6 || (plan.Continuous && plan.Finger is not (1 or 2)) ||
            plan.Steps.Length == 0 || plan.Steps.Length > (plan.Continuous ? 192 : repeatedTap ? 50 : 16))
            return false;
        int horizon = plan.Continuous ? 3000 : repeatedTap || plan.Finger == 5 ? 1000 : 200;
        if (plan.ExpiresAt > plan.Frame.CapturedAt + Qpc.Milliseconds(horizon))
            return false;
        long next = plan.Frame.CapturedAt;
        foreach (TouchStep step in plan.Steps)
        {
            if (step.X is < 0 or >= FrameLoop.Width || step.Y is < 0 or >= FrameLoop.Height ||
                step.Due < next || step.Due > step.Deadline || step.Deadline >= step.Release ||
                step.Release > plan.ExpiresAt || step.HoldMs < 0 ||
                Qpc.Milliseconds(step.HoldMs) > step.Release - step.Deadline)
                return false;
            next = plan.Continuous ? step.Due + 1 : step.Release;
        }
        return true;
    }

    public Task Pause()
    {
        lock (gate)
        {
            if (fault is not null)
                return Task.FromException(fault);
            if (!running)
                return barrier?.Task ?? Task.CompletedTask;
            running = false;
            generation++;
            barrier = new(TaskCreationOptions.RunContinuationsAsynchronously);
            changed.Set();
            return barrier.Task;
        }
    }

    public bool ChangeScene(FrameStamp stamp)
    {
        lock (gate)
        {
            if (!running || stamp.Generation != generation)
                return false;
            generation++;
            ClearPending();
            sceneChanged = true;
            changed.Set();
            return true;
        }
    }

    public bool Resume()
    {
        lock (gate)
        {
            if (closing || fault is not null || running || barrier?.Task.IsCompletedSuccessfully != true)
                return false;
            barrier = null;
            running = true;
            changed.Set();
            return true;
        }
    }

    public object Metrics()
    {
        long total = Interlocked.Read(ref offered);
        long timeouts = Interlocked.Read(ref expired);
        long refused = Interlocked.Read(ref rejected);
        long replaced = Interlocked.Read(ref superseded);
        long sent = Interlocked.Read(ref executed);
        long resolved = sent + timeouts + refused;
        return new
        {
            offered = total, executed = sent, rejected = refused,
            expired = timeouts, superseded = replaced,
            timeoutRate = total == 0 ? 0 : (double)timeouts / total,
            missedResponseRate = resolved == 0 ? 0 : (double)(timeouts + refused) / resolved,
            unexecutedRate = total == 0 ? 0 : (double)(timeouts + refused + replaced) / total,
            wait = waiting.Snapshot(), sdk = sdk.Snapshot(), immediateLatency = immediate.Snapshot(),
            scheduledLateness = scheduled.Snapshot()
        };
    }

    private void Run()
    {
        IDisposable? connection = null;
        try
        {
            connection = device.Connect();
            using var timer = new DeadlineWait(changed);
            initialized.TrySetResult();
            while (true)
            {
                bool active;
                bool reset;
                lock (gate)
                {
                    active = running;
                    reset = sceneChanged;
                    sceneChanged = false;
                }
                if (!active)
                {
                    Clear();
                    lock (gate)
                    {
                        barrier?.TrySetResult();
                        if (closing)
                            return;
                    }
                    timer.Until(long.MaxValue);
                    continue;
                }
                if (reset)
                    ClearActive();

                long next = long.MaxValue;
                for (int id = 0; id < fingers.Length; id++)
                    next = Math.Min(next, Advance(id, fingers[id]));
                timer.Until(next);
            }
        }
        catch (Exception error)
        {
            lock (gate)
            {
                running = false;
                generation++;
                barrier ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            try
            {
                Clear();
            }
            catch (Exception failure)
            {
                error = new AggregateException(error, failure);
            }
            lock (gate)
            {
                fault = error;
                barrier.TrySetException(error);
            }
            initialized.TrySetException(error);
        }
        finally
        {
            connection?.Dispose();
        }
    }

    private long Advance(int id, Finger finger)
    {
        TouchPlan? replacement;
        lock (gate)
        {
            if (!running || sceneChanged)
                return Qpc.Now;
            replacement = finger.Pending;
            finger.Pending = null;
        }

        if (replacement is not null)
        {
            if (finger.Active is { } previous)
            {
                Interlocked.Add(ref superseded, previous.Steps.Length - finger.Next);
                previous.Pressed?.TrySetResult(false);
            }
            if (finger.Active?.Continuous != true || !replacement.Continuous)
                Release(id, finger);
            finger.Active = replacement;
            finger.Next = 0;
        }

        long now = Qpc.Now;
        if (finger.Held && now >= finger.ReleaseAt)
            Release(id, finger);
        if (finger.Active is not { } plan || finger.Next >= plan.Steps.Length)
            return finger.Held ? finger.ReleaseAt : long.MaxValue;

        TouchStep step = plan.Steps[finger.Next];
        if (step.Due <= now)
        {
            long dispatch;
            bool wasHeld = finger.Held;
            long previousRelease = finger.ReleaseAt;
            lock (gate)
            {
                if (!running || sceneChanged || plan.Frame.Generation != generation || finger.Pending is not null)
                    return Qpc.Now;
                dispatch = Qpc.Now;
                finger.Next++;
                if (dispatch > step.Deadline || dispatch >= plan.ExpiresAt)
                {
                    plan.Pressed?.TrySetResult(false);
                    Interlocked.Increment(ref expired);
                    return dispatch;
                }
                finger.Held = true;
                finger.ReleaseAt = step.Release;
            }

            // A claimed SDK call can finish after pause is requested. The release barrier
            // runs on this same thread and cannot acknowledge pause while that call is in flight.
            if (!device.TryDown(id, step.X, step.Y, step.Deadline, out dispatch))
            {
                plan.Pressed?.TrySetResult(false);
                finger.Held = wasHeld;
                finger.ReleaseAt = previousRelease;
                Interlocked.Increment(ref expired);
                return Qpc.Now;
            }
            long completed = Qpc.Now;
            if (plan.Timing is { } timing) Volatile.Write(ref timing.Started, dispatch);
            plan.Pressed?.TrySetResult(true);
            if (step.HoldMs > 0)
                finger.ReleaseAt = Math.Min(step.Release, completed + Qpc.Milliseconds(step.HoldMs));
            Interlocked.Increment(ref executed);
            diagnostics?.Pressed(plan.Frame, id, step, dispatch);
            sdk.Record(dispatch, completed);
            waiting.Record(plan.SubmittedAt, dispatch);
            if (step.Immediate)
            {
                immediate.Record(plan.Frame.CapturedAt, dispatch);
                if (plan.Frame.CapturedAt >= Interlocked.Read(ref measureFrom))
                    measuredImmediate.Record(plan.Frame.CapturedAt, dispatch);
            }
            else
                scheduled.Record(step.Due, dispatch);
            return completed;
        }
        return finger.Held ? Math.Min(step.Due, finger.ReleaseAt) : step.Due;
    }

    private void Release(int id, Finger finger)
    {
        if (!finger.Held)
            return;
        device.Up(id);
        finger.Held = false;
    }

    private void Clear()
    {
        lock (gate)
            ClearPending();
        ClearActive();
    }

    private void ClearPending()
    {
        foreach (Finger finger in fingers)
        {
            if (finger.Pending is { } pending)
            {
                Interlocked.Add(ref superseded, pending.Steps.Length);
                pending.Pressed?.TrySetResult(false);
            }
            finger.Pending = null;
            finger.Repeating = null;
            finger.Revision = 0;
        }
    }

    private void ClearActive()
    {
        List<Exception>? failures = null;
        for (int id = 0; id < fingers.Length; id++)
        {
            Finger finger = fingers[id];
            if (finger.Active is { } active)
            {
                Interlocked.Add(ref superseded, active.Steps.Length - finger.Next);
                active.Pressed?.TrySetResult(false);
            }
            finger.Active = null;
            try
            {
                Release(id, finger);
            }
            catch (Exception error)
            {
                (failures ??= []).Add(error);
            }
        }
        if (failures is not null)
            throw new AggregateException("SDK contact release failed", failures);
    }

    public void Dispose()
    {
        Task released = Pause();
        lock (gate)
        {
            closing = true;
            changed.Set();
        }
        thread.Join();
        changed.Dispose();
        released.GetAwaiter().GetResult();
    }
}
