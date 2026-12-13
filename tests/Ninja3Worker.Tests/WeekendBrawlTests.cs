using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WeekendBrawlTests
{
    [Fact]
    public void RotationAcceptsBrawlOnlyWithinItsWeekendWindow()
    {
        var opens = new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.FromHours(8));
        Assert.Equal("daily", WeekendRotation.ParseOptions("multiplayer=5,brawl=daily")["brawl"]);
        Assert.Equal("silver", WeekendRotation.ParseOptions("multiplayer=5,brawl=silver")["brawl"]);
        Assert.Throws<ArgumentException>(() => WeekendRotation.ParseOptions("samescreen=silver"));
        Assert.False(WeekendBrawl.IsOpen(opens.AddSeconds(-1)));
        Assert.True(WeekendBrawl.IsOpen(opens));
        Assert.False(WeekendBrawl.IsOpen(opens.AddHours(14)));
        Assert.True(WeekendBrawl.IsOpen(opens.AddDays(1)));
        Assert.False(WeekendBrawl.IsOpen(opens.AddDays(2)));
    }

    [Theory]
    [InlineData("daily", 2, 1, false)]
    [InlineData("daily", 3, 0, true)]
    [InlineData("silver", 3, 0, false)]
    [InlineData("silver", 2, 1, true)]
    [InlineData("unlimited", 3, 1, false)]
    public void RewardGoalsAreIndependent(string mode, int points, int silver, bool stops) =>
        Assert.Equal(stops, WeekendBrawl.RewardGoalMet(mode, (points, silver)));

    [Theory]
    [InlineData(68)]
    [InlineData(362)]
    public void BrawlUsesTheFamilyChargeRingEvenWhenTheIconIsNotBlue(int y)
    {
        using var frame = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, new Scalar(20, 20, 20, 255));
        var center = new Point(64, y);
        var white = new Scalar(245, 245, 245, 255);
        Cv2.Circle(frame, new Point(64, 220), 50, white, 2);
        Assert.Null(WeekendBrawl.ReadNinjutsu(frame));
        Cv2.Circle(frame, center, 50, white, 2);
        Assert.Equal(new ScreenPoint(64, y), WeekendBrawl.ReadNinjutsu(frame));

        Cv2.Circle(frame, center, 28, new Scalar(173, 65, 209, 255), -1);
        Assert.Null(WeekendBrawl.ReadNinjutsu(frame));
    }

    [Theory]
    [InlineData("pit")]
    [InlineData("wall")]
    public void TerrainDodgeConfirmsTheObstacleBeforeJumping(string hazard)
    {
        using var frame = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, Scalar.All(215));
        Cv2.Rectangle(frame, new Rect(0, 510, hazard == "pit" ? 742 : 1280, 210), Scalar.All(15), -1);
        if (hazard == "pit") Cv2.Rectangle(frame, new Rect(901, 510, 379, 210), Scalar.All(15), -1);
        else Cv2.Rectangle(frame, new Rect(704, 380, 45, 130), Scalar.All(15), -1);
        using var avoidance = new RaceAvoidance();
        long at = Qpc.Now;
        Assert.Null(avoidance.Dodge(frame, [], at));
        Assert.Equal(new ScreenPoint(1090, 630), avoidance.Dodge(frame, [], at + Qpc.Milliseconds(34)));
        Assert.Equal(hazard, avoidance.LastDodge);
        Assert.Null(avoidance.Dodge(frame, [], at + Qpc.Milliseconds(68)));
    }

    [Fact]
    public void CameraTerrainKeepsSkatingOnContinuousSilhouetteRoomDeck()
    {
        using var room = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, new Scalar(12, 18, 29, 255));
        Cv2.Rectangle(room, new Rect(0, 325, 1280, 209), new Scalar(241, 178, 84, 255), -1);
        for (int y = 345; y < 534; y += 31)
            Cv2.Rectangle(room, new Rect(0, y, 1280, 5), Scalar.All(8), -1);
        for (int x = 183; x < 1280; x += 180)
            Cv2.Rectangle(room, new Rect(x, 325, 26, 209), Scalar.All(8), -1);

        using var avoidance = new RaceAvoidance(cameraTerrain: true);
        long at = Qpc.Now;
        Assert.InRange(RaceAvoidance.FindRoomFloor(room).GetValueOrDefault(), 520, 550);
        Assert.Null(avoidance.Dodge(room, [], at));
        Assert.Null(avoidance.Dodge(room, [], at + Qpc.Milliseconds(100)));
        Assert.True(avoidance.ContinuousRoomFloor);
        Assert.False(avoidance.TerrainHazardAhead);

        // Light in the background does not qualify when the deck seam breaks
        // across the forward lanes, e.g. at the room entrance or exit.
        Cv2.Rectangle(room, new Rect(690, 450, 230, 160), new Scalar(66, 104, 158, 255), -1);
        Assert.Null(RaceAvoidance.FindRoomFloor(room));
        avoidance.Dodge(room, [], at + Qpc.Milliseconds(200));
        Assert.False(avoidance.ContinuousRoomFloor);
    }

    [Fact]
    public void CameraTerrainCoastsBeforeNearGapWithoutTrackingTheHud()
    {
        using var frame = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, Scalar.All(215));
        using var avoidance = new RaceAvoidance(cameraTerrain: true);
        long at = Qpc.Now;

        Floor(875, 510);
        Assert.Null(avoidance.Dodge(frame, [], at));
        Assert.Null(avoidance.Dodge(frame, [], at + Qpc.Milliseconds(100)));
        Assert.True(avoidance.TerrainHazardAhead);

        Floor(730, 510);
        Assert.NotNull(avoidance.Dodge(frame, [], at + Qpc.Milliseconds(200)));
        Assert.Equal("pit", avoidance.LastDodge);
        Assert.Equal(new ScreenPoint(600, 350), avoidance.ReadPlayer(frame));

        void Floor(int edge, int y)
        {
            frame.SetTo(Scalar.All(215));
            Cv2.Rectangle(frame, new Rect(0, y, edge, FrameLoop.Height - y), Scalar.All(15), -1);
            Cv2.Rectangle(frame, new Rect(440, 290, 29, 7), new Scalar(199, 42, 38, 255), -1);
        }
    }

    [Theory]
    [InlineData(210, 242, 60, 42, 510)]
    [InlineData(243, 191, 57, 22, 596)]
    public void BrawlUsesItsOwnHealthBarToLookAheadOfThePlayer(int red, int green, int blue, int width, int floor)
    {
        using var frame = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, Scalar.All(215));
        Cv2.Rectangle(frame, new Rect(0, floor, 501, FrameLoop.Height - floor), Scalar.All(15), -1);
        Cv2.Rectangle(frame, new Rect(571, floor, 709, FrameLoop.Height - floor), Scalar.All(15), -1);
        Cv2.Rectangle(frame, new Rect(366, 296, 45, 9), Scalar.All(15), -1);
        Cv2.Rectangle(frame, new Rect(368, 297, width, 7), new Scalar(red, green, blue, 255), -1);
        using var avoidance = new RaceAvoidance(brawl: true);
        long at = Qpc.Now;
        Assert.Null(avoidance.Dodge(frame, [], at));
        Assert.Equal(new ScreenPoint(1090, 630), avoidance.Dodge(frame, [], at + Qpc.Milliseconds(34)));
        Assert.Equal("pit", avoidance.LastDodge);
    }

    [Fact]
    public void BrawlDoesNotSpendBothJumpsBeforeReachingTheGap()
    {
        using var frame = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, Scalar.All(215));
        using var avoidance = new RaceAvoidance(brawl: true);
        long at = Qpc.Now;

        DrawFloor(730);
        Assert.Null(avoidance.Dodge(frame, [], at));
        Assert.Null(avoidance.Dodge(frame, [], at + Qpc.Milliseconds(34)));
        Assert.True(avoidance.BrawlHazardAhead);

        DrawFloor(610);
        Assert.Null(avoidance.Dodge(frame, [], at + Qpc.Milliseconds(68)));
        Assert.Equal(new ScreenPoint(1090, 630), avoidance.Dodge(frame, [], at + Qpc.Milliseconds(102)));
        Assert.Equal("pit", avoidance.LastDodge);

        void DrawFloor(int edge)
        {
            frame.SetTo(Scalar.All(215));
            Cv2.Rectangle(frame, new Rect(0, 510, edge, 210), Scalar.All(15), -1);
            Cv2.Rectangle(frame, new Rect(edge + 110, 510, 1280 - edge - 110, 210), Scalar.All(15), -1);
        }
    }
}
