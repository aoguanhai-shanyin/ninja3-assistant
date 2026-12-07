namespace Ninja3Worker;

internal enum GuestRoomHandoff { Waiting, ReadyRequested, WaitingForCaptain, ExitRequested }

internal sealed class TeamRoomWait
{
    private long? enteredAt;
    private long nextReady;

    public bool Entered => enteredAt.HasValue;

    public void Enter(long now) => enteredAt ??= now;

    public bool Expired(long now, bool shortCaptainWait = false) => enteredAt is { } since &&
        now - since >= Qpc.Milliseconds(shortCaptainWait ? 45_000 : 60_000);

    public GuestRoomHandoff HandoffGuest(GameScreen room, TouchLoop touch, long now, ScreenPoint back, bool leave = false)
    {
        if (!Entered || !room.Is(GameScene.TeamRoom)) return GuestRoomHandoff.Waiting;
        if (leave || Expired(now))
            return room.TapAt(back, touch, holdMs: 65) ? GuestRoomHandoff.ExitRequested : GuestRoomHandoff.Waiting;
        if (room.Ready is null) return GuestRoomHandoff.WaitingForCaptain;
        return TryReady(room, touch, room.Ready, now) ? GuestRoomHandoff.ReadyRequested : GuestRoomHandoff.Waiting;
    }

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
