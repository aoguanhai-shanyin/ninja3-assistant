namespace Ninja3Worker;

internal sealed class TeamRoomWait
{
    private long? enteredAt;
    private long nextReady;

    public bool Entered => enteredAt.HasValue;

    public void Enter(long now) => enteredAt ??= now;

    public bool Expired(long now, bool shortCaptainWait = false) => enteredAt is { } since &&
        now - since >= Qpc.Milliseconds(shortCaptainWait ? 45_000 : 60_000);

    public bool TryReady(GameScreen screen, TouchLoop touch, ScreenPoint? ready, long now)
    {
        if (!Entered || Expired(now) || now < nextReady || ready is not { } point ||
            !screen.TapAt(point, touch, holdMs: 65)) return false;
        nextReady = now + Qpc.Milliseconds(800);
        return true;
    }

    public void Reset()
    {
        enteredAt = null;
        nextReady = 0;
    }
}
