using OpenCvSharp;

namespace Ninja3Worker;

internal enum GradeFilter { Unconfirmed, Off, On }
internal enum JoinFeedback { None, Joined, Unavailable, RoomFailed, RoomFull }

internal readonly record struct BountyBoard(FrameStamp Frame, GradeFilter A, GradeFilter S, GradeFilter SS,
    ScreenPoint? Refresh, ScreenPoint? JoinS, JoinFeedback Feedback)
{
    public bool ShowsOnlyS(bool reverse) =>
        S == GradeFilter.On && SS == GradeFilter.Off && (!reverse || A == GradeFilter.Off);

    public bool SelectOnlyS(TouchLoop touch, bool reverse)
    {
        ScreenPoint? filter = S == GradeFilter.Off ? new(876, 171) :
            SS == GradeFilter.On ? new(978, 171) : reverse && A == GradeFilter.On ? new(766, 171) : null;
        return filter is { } point && new GameScreen(Frame, GameScene.BountyBoard).TapAt(point, touch, holdMs: 70);
    }
}
