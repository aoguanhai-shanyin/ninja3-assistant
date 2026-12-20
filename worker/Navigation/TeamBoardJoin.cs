namespace Ninja3Worker;

internal enum BoardAction { Waiting, Refresh, Join }

// A board supplies its own verified button, grade and feedback. Only taps on
// fresh frames are allowed: a refresh does not schedule a future blind tap.
internal sealed class TeamBoardJoin(int intervalMs)
{
    private ScreenPoint? target;
    private long firstAttempt, lastRefresh, nextAttempt, acceptedAt;
    private bool pressedJoin, needRefresh;
    private Task<bool>? pending;
    private readonly TouchDownTiming timing = new();

    public bool Joining => target.HasValue && !needRefresh;
    public bool JoinPressed => Joining && (pressedJoin || pending is { IsCompletedSuccessfully: true, Result: true });
    public bool CheckRefreshOnCard => needRefresh || acceptedAt != 0 ||
        target is not null && Qpc.Now - firstAttempt >= Qpc.Milliseconds(5000);

    public void Reset()
    {
        target = null;
        pressedJoin = needRefresh = false;
        firstAttempt = lastRefresh = nextAttempt = acceptedAt = 0;
        pending = null;
    }

    public BoardAction Update(GameScreen screen, TouchLoop touch, long now,
        ScreenPoint? join, ScreenPoint? refresh, JoinFeedback feedback)
    {
        if (pending is { } press)
        {
            if (!press.IsCompleted) return BoardAction.Waiting;
            if (press.IsCompletedSuccessfully && press.Result)
            {
                // Don't use a frame that predates the last press, but don't
                // lose the first new card to a fixed post-refresh delay either.
                long started = Volatile.Read(ref timing.Started);
                if (screen.Frame.CapturedAt <= started) return BoardAction.Waiting;
                if (target is not null)
                {
                    pressedJoin = true;
                    nextAttempt = started + Qpc.Milliseconds(intervalMs);
                }
                else lastRefresh = started;
            }
            else if (target is null)
                lastRefresh = 0;
            else if (!pressedJoin)
                target = null;
            pending = null;
        }
        if (feedback == JoinFeedback.Joined)
        {
            if (acceptedAt == 0) acceptedAt = now;
            return BoardAction.Waiting;
        }
        if (acceptedAt != 0)
        {
            // The same card may remain visible after a success toast. Never
            // resume on that card if the transition itself fails.
            if (now - acceptedAt < Qpc.Milliseconds(5000)) return BoardAction.Waiting;
            needRefresh = true;
        }
        if (target is not null && (feedback != JoinFeedback.None ||
            now - firstAttempt >= Qpc.Milliseconds(5000) && refresh is not null))
            needRefresh = true;
        // A failed-room toast can linger across a refresh. It blocks that
        // frame, but must not disqualify a new card after the toast clears.
        if (!needRefresh && feedback == JoinFeedback.None && join is { } point)
        {
            // The same card slides horizontally while it is appearing. Always
            // use the current button center and never cross to another slot.
            if (target is { } prior && (Math.Abs(point.X - prior.X) > 60 || Math.Abs(point.Y - prior.Y) > 28))
                return BoardAction.Waiting;
            if (now < nextAttempt || !TryPress(point)) return BoardAction.Waiting;
            if (target is null) firstAttempt = now;
            target ??= point;
            return BoardAction.Join;
        }
        if (target is not null && !needRefresh || refresh is not { } button ||
            now - lastRefresh < Qpc.Milliseconds(500) || !TryPress(button))
            return BoardAction.Waiting;
        target = null;
        pressedJoin = needRefresh = false;
        acceptedAt = 0;
        lastRefresh = now;
        nextAttempt = 0;
        return BoardAction.Refresh;

        bool TryPress(ScreenPoint button)
        {
            var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!screen.TapAt(button, touch, holdMs: 15, pressed: receipt, timing: timing)) return false;
            pending = receipt.Task;
            return true;
        }
    }
}
