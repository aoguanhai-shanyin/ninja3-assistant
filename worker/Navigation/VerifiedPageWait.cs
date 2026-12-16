namespace Ninja3Worker;

// Only shortens an existing menu cooldown. No receipt or uncertain frames
// leave the original deadline and the activity's own checks in charge.
internal sealed class VerifiedPageWait<T> where T : struct, Enum
{
    private Task<bool>? pressed;
    private FrameStamp submitted;
    private FrameStamp? first;
    private long afterRelease;
    private T expected;

    public bool Active => pressed is { IsCompleted: false } or { IsCompletedSuccessfully: true, Result: true };

    public void Begin(FrameStamp frame, T destination, Task<bool> receipt, int holdMs)
    {
        submitted = frame;
        expected = destination;
        pressed = receipt;
        // GameScreen.TapAt gives the press up to 15 ms to start.
        afterRelease = Qpc.Now + Qpc.Milliseconds(holdMs + 15);
        first = null;
    }

    public void Reset()
    {
        pressed = null;
        first = null;
    }

    public bool Confirm(FrameStamp frame, T observed)
    {
        if (pressed is null) return false;
        if (frame.Generation != submitted.Generation)
        {
            Reset();
            return false;
        }
        if (!pressed.IsCompletedSuccessfully || !pressed.Result || frame.CapturedAt < afterRelease ||
            frame.Sequence <= submitted.Sequence || !EqualityComparer<T>.Default.Equals(observed, expected))
        {
            first = null;
            return false;
        }
        if (first is not { } previous)
        {
            first = frame;
            return false;
        }
        if (frame.Sequence <= previous.Sequence || frame.CapturedAt <= previous.CapturedAt) return false;
        Reset();
        return true;
    }
}
