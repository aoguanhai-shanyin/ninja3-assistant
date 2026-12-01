using OpenCvSharp;

namespace Ninja3Worker;

internal enum GradeFilter { Unconfirmed, Off, On }
internal enum JoinFeedback { None, Joined, Unavailable, RoomFailed }

internal readonly record struct BountyBoard(FrameStamp Frame, GradeFilter A, GradeFilter S, GradeFilter SS,
    ScreenPoint? Refresh, ScreenPoint? JoinS, JoinFeedback Feedback)
{
    public bool ShowsOnlyS(bool reverse) =>
        S == GradeFilter.On && SS == GradeFilter.Off && (!reverse || A == GradeFilter.Off);

    public bool SelectOnlyS(TouchLoop touch, bool reverse)
    {
        ScreenPoint? filter = S == GradeFilter.Off ? new(876, 171) :
            SS == GradeFilter.On ? new(978, 171) : reverse && A == GradeFilter.On ? new(766, 171) : null;
        return Tap(filter, touch);
    }

    public bool JoinSRoom(TouchLoop touch, bool reverse) =>
        ShowsOnlyS(reverse) && Feedback == JoinFeedback.None && Tap(JoinS, touch, 15);

    public bool RefreshTeams(TouchLoop touch) => Tap(Refresh, touch);

    private bool Tap(ScreenPoint? point, TouchLoop touch, int holdMs = 70) =>
        point is { } p && new GameScreen(Frame, GameScene.BountyBoard).TapAt(p, touch, holdMs: holdMs);
}
