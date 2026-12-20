using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceSeaBoardTests
{
    [Theory]
    [InlineData("approach", 409)]
    [InlineData("missed", 409)]
    [InlineData("close", 409)]
    public void DescendOnlyForAnApproachingMarkedBoard(string name, int progress)
    {
        using var frame = Read(name);
        var board = new RaceSeaBoard();
        Assert.Equal(SeaBoard.Pickup, board.Read(frame, progress, At(0)));
        Assert.Equal(SeaBoard.None, board.Read(frame, 0, At(10)));
        Assert.Equal(SeaBoard.None, board.Read(frame, 404, At(20)));
        Assert.Equal(SeaBoard.None, board.Read(frame, 413, At(30)));

        // The red and white deck remains. A lost arrow cannot start a descent.
        Cv2.Rectangle(frame, new Rect(312, 352, 836, 110), new Scalar(10, 174, 217, 255), -1);
        Assert.Equal(SeaBoard.None, board.Read(frame, progress, At(40)));
    }

    [Theory]
    [InlineData("stand", 411)]
    [InlineData("tilted", 413)]
    [InlineData("poles", 416)]
    public void OnlyARiderCanStartTheJumpOnlyPlan(string name, int progress)
    {
        using var frame = Read(name);
        var board = new RaceSeaBoard();
        Assert.Equal(SeaBoard.Riding, board.Read(frame, progress, At(0)));
        Assert.Equal(SeaBoard.None, board.Read(frame, 0, At(10)));
        Assert.Equal(SeaBoard.None, board.Read(frame, 424, At(20)));
        Assert.Equal(SeaBoard.None, board.Read(frame, 407, At(30)));
    }

    [Theory]
    [InlineData("passed", 410)]
    [InlineData("released", 424)]
    [InlineData("crewless", 437)]
    [InlineData("bamboo", 396)]
    public void RejectPassedArrowsDriftingBoardsAndOtherMaps(string name, int progress)
    {
        using var frame = Read(name);
        var board = new RaceSeaBoard();
        Assert.Equal(SeaBoard.None, board.Read(frame, progress, At(0)));
        Assert.Equal(SeaBoard.None, board.Read(frame, 410, At(10)));
        using var mounted = Read("stand");
        Assert.Equal(SeaBoard.Riding, board.Read(mounted, 411, At(20)));
        Assert.Equal(SeaBoard.None, board.Read(frame, 410, At(40)));
    }

    [Fact]
    public void AirborneDeckNeverStartsOrExtendsItsOwnRide()
    {
        var board = new RaceSeaBoard();
        using var high = Read("air");
        using var pickup = Read("approach");
        using var mounted = Read("stand");
        Assert.Equal(SeaBoard.Pickup, board.Read(pickup, 409, At(0)));
        Assert.Equal(SeaBoard.None, board.Read(high, 411, At(100)));
        Assert.Equal(SeaBoard.Riding, board.Read(mounted, 411, At(200)));
        Assert.Equal(SeaBoard.Riding, board.Read(high, 411, At(534)));
        Assert.Equal(SeaBoard.Riding, board.Read(high, 412, At(890)));
        Assert.Equal(SeaBoard.None, board.Read(high, 412, At(901)));
        Assert.Equal(SeaBoard.Riding, board.Read(mounted, 411, At(1000)));
        board.Reset();
        Assert.Equal(SeaBoard.None, board.Read(high, 411, At(1100)));
    }

    [Fact]
    public void WaterArrowAndBothDeckPanelsAreIndependentRequirements()
    {
        var board = new RaceSeaBoard();
        using var sky = Read("missed");
        Cv2.Rectangle(sky, new Rect(312, 512, 800, 56), Scalar.All(0), -1);
        Assert.Equal(SeaBoard.None, board.Read(sky, 409, At(0)));

        using var broken = Read("missed");
        Cv2.Rectangle(broken, new Rect(692, 464, 124, 44), Scalar.All(0), -1);
        Assert.Equal(SeaBoard.None, board.Read(broken, 409, At(100)));

        using var bare = Read("stand");
        Cv2.Rectangle(bare, new Rect(320, 232, 400, 225), new Scalar(10, 174, 217, 255), -1);
        Assert.Equal(SeaBoard.None, board.Read(bare, 411, At(200)));
    }

    [Fact]
    public void AWhiteFlashAboveTheDeckIsNotAPickupArrow()
    {
        var board = new RaceSeaBoard();
        using var flash = Read("missed");
        Cv2.Rectangle(flash, new Rect(584, 368, 112, 92), new Scalar(10, 174, 217, 255), -1);
        Cv2.Rectangle(flash, new Rect(620, 400, 36, 44), Scalar.All(255), -1);
        Assert.Equal(SeaBoard.None, board.Read(flash, 409, At(100)));
    }

    [Theory]
    [InlineData(828, 528, 112)] // 185, 18:01:09.784, cast behind the runner
    [InlineData(804, 590, 128)] // 185, 18:25:20.895, outer tips around a skill button
    public void AMarkedBoardBelowTheUsualWaterlineMustStillBeAhead(int x, int y, int tip)
    {
        using var frame = LowBoard(x, y, tip);
        // Mask the water behind the runner. The forward strip is clear.
        Cv2.Rectangle(frame, new Rect(312, 420, 193, 133), Scalar.All(0), -1);
        var board = new RaceSeaBoard();
        Assert.Equal(SeaBoard.Pickup, board.Read(frame, 409, At(0)));
        Assert.Equal(SeaBoard.None, board.Read(frame, 413, At(10)));
        Cv2.Rectangle(frame, new Rect(x - 40, y - 108, 81, 85), Scalar.All(0), -1);
        Assert.Equal(SeaBoard.None, board.Read(frame, 409, At(20)));
    }

    [Fact]
    public void LowCameraDoesNotTurnAnOvertakenBoardOrAFlashIntoAPickup()
    {
        var board = new RaceSeaBoard();
        using var behind = LowBoard(592, 560, 112); // 185, 13:52:07.606, already dashing past
        Assert.Equal(SeaBoard.None, board.Read(behind, 406, At(0)));
        using var covered = LowBoard(804, 590, 128);
        Cv2.Rectangle(covered, new Rect(600, 420, 95, 133), Scalar.All(0), -1);
        Assert.Equal(SeaBoard.None, board.Read(covered, 409, At(10)));
        using var broken = LowBoard(804, 590, 128);
        Cv2.Rectangle(broken, new Rect(920, 584, 30, 16), Scalar.All(0), -1);
        Assert.Equal(SeaBoard.None, board.Read(broken, 409, At(20)));
        using var flash = LowBoard(804, 590, 128);
        Cv2.Rectangle(flash, new Rect(764, 482, 81, 85), Scalar.All(255), -1);
        Assert.Equal(SeaBoard.None, board.Read(flash, 409, At(30)));
    }

    [Fact]
    public void LowBoardCancelsTheDescentOnlyWithAVisibleRider()
    {
        using var frame = LowBoard(424, 564, 112, arrow: false);
        var board = new RaceSeaBoard();
        Assert.Equal(SeaBoard.None, board.Read(frame, 410, At(0)));
        DrawRunner(frame);
        Assert.Equal(SeaBoard.Riding, board.Read(frame, 410, At(30)));
        Assert.Equal(SeaBoard.None, board.Read(frame, 424, At(60)));
    }

    [Fact]
    public void ASlideIconCannotConfirmALandingWithoutTheRunnerAtWaterLevel()
    {
        using var frame = LowBoard(804, 590, 128);
        var board = new RaceSeaBoard();
        Assert.Equal(SeaBoard.Pickup, board.Read(frame, 409, At(0), grounded: true));
        DrawRunner(frame);
        Assert.Equal(SeaBoard.Pickup, board.Read(frame, 409, At(30), checkLanding: () => false));
        Assert.Equal(SeaBoard.Walk, board.Read(frame, 409, At(60), checkLanding: () => true));
        Assert.Equal(SeaBoard.Walk, board.Read(frame, 409, At(90), grounded: true));
        using var mounted = LowBoard(424, 564, 112, arrow: false);
        DrawRunner(mounted);
        Assert.Equal(SeaBoard.Riding, board.Read(mounted, 410, At(120), grounded: true));
        Assert.Equal(SeaBoard.None, board.Read(mounted, 424, At(150), grounded: true));
    }

    [Fact]
    public void AHiddenArrowCannotStartOrRenewAWalk()
    {
        using var pickup = LowBoard(828, 528, 112);
        DrawRunner(pickup);
        using var hidden = LowBoard(828, 528, 112, arrow: false);
        DrawRunner(hidden);
        var board = new RaceSeaBoard();
        Assert.Equal(SeaBoard.None, board.Read(hidden, 409, At(0), grounded: true));
        Assert.Equal(SeaBoard.Walk, board.Read(pickup, 409, At(20), grounded: true));
        Assert.Equal(SeaBoard.Walk, board.Read(hidden, 409, At(160), grounded: true));
        Assert.Equal(SeaBoard.Walk, board.Read(hidden, 410, At(260), grounded: true));
        Assert.Equal(SeaBoard.None, board.Read(hidden, 410, At(261), grounded: true));
        Assert.Equal(SeaBoard.Walk, board.Read(pickup, 409, At(300), grounded: true));
        board.Reset();
        Assert.Equal(SeaBoard.None, board.Read(hidden, 409, At(310), grounded: true));
    }

    [Theory]
    [InlineData(408, 10, true)]
    [InlineData(409, 0, true)]
    [InlineData(409, 10, false)]
    [InlineData(413, 10, true)]
    public void LostGroundOrUntrustedProgressEndsTheWalk(int progress, int elapsed, bool grounded)
    {
        using var pickup = LowBoard(828, 528, 112);
        DrawRunner(pickup);
        using var hidden = LowBoard(828, 528, 112, arrow: false);
        DrawRunner(hidden);
        var board = new RaceSeaBoard();
        Assert.Equal(SeaBoard.Walk, board.Read(pickup, 409, At(0), grounded: true));
        Assert.Equal(SeaBoard.None, board.Read(hidden, progress, At(elapsed), grounded));
        Assert.Equal(SeaBoard.None, board.Read(hidden, 410, At(50), grounded: true));
    }

    [Fact]
    public void ASpikeOrMissingWaterBreaksTheApproachEvenBeforeTheTimeout()
    {
        using var frame = LowBoard(804, 590, 128);
        DrawRunner(frame);
        var board = new RaceSeaBoard();
        Assert.Equal(SeaBoard.Walk, board.Read(frame, 409, At(0), grounded: true));
        using var spikes = frame.Clone();
        foreach (int x in new[] { 556, 676 })
            Cv2.Rectangle(spikes, new Rect(x, 304, 12, 101), Scalar.All(0), -1);
        Assert.True(RaceSeaObstacles.HasRisingSpikes(spikes, 409));
        Assert.Equal(SeaBoard.None, board.Read(spikes, 409, At(60), grounded: true));
        Assert.Equal(SeaBoard.Walk, board.Read(frame, 409, At(120), grounded: true));
        Cv2.Rectangle(frame, new Rect(600, 420, 500, 140), Scalar.All(0), -1);
        Assert.Equal(SeaBoard.None, board.Read(frame, 409, At(180), grounded: true));
    }

    private static void DrawRunner(Mat frame)
    {
        Cv2.Rectangle(frame, new Rect(408, 456, 32, 32), new Scalar(94, 102, 110, 255), -1);
        Cv2.Rectangle(frame, new Rect(408, 488, 32, 24), Scalar.All(218), -1);
    }

    private static Mat LowBoard(int x, int y, int tip, bool arrow = true)
    {
        var frame = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(16, 168, 226, 255));
        var rows = frame.AsRows<Vec4b>();
        rows[y][x - tip] = rows[y][x + tip] = new(198, 66, 42, 255);
        Vec4b white = new(244, 244, 248, 255);
        for (int dx = 24; dx <= 68; dx += 4)
            rows[y][x - dx] = rows[y][x + dx] = white;
        if (arrow)
        {
            int[] widths = [7, 7, 7, 7, 7, 13, 11, 9, 7, 5, 3];
            for (int i = 0; i < widths.Length; i++)
            for (int j = 0; j < widths[i]; j++)
                rows[y - 84 + 4 * i][x - 8 + (j - widths[i] / 2) * 4] = white;
        }
        return frame;
    }

    private static long At(int ms) => Qpc.Milliseconds(1000 + ms);

    // Only the original four-pixel deck and rider grids and sea samples.
    private static Mat Read(string name)
    {
        var frame = TestFrames.Read("RaceTerrain", $"surf-{name}", new Rect(0, 0, 217, 119));
        var rows = frame.AsRows<Vec4b>();
        for (int y = 0; y < 119; y++)
        for (int x = 0; x < 217; x++)
            rows[80 + 4 * y][312 + 4 * x] = rows[y][x];
        return frame;
    }
}
