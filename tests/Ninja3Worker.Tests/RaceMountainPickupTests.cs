using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceMountainPickupTests
{
    // Only the measured locations are retained. Colours, silhouettes and
    // platform samples are synthetic. No HUD, player or game crop is needed.
    private static readonly Scalar Sky = new(45, 158, 209, 255);
    private static long At(int ms) => Qpc.Milliseconds(1000 + ms);

    [Theory]
    [InlineData(284, 884, 232)]
    [InlineData(285, 684, 280)]
    [InlineData(285, 800, 392)]
    [InlineData(283, 728, 340)]
    [InlineData(285, 604, 332)]
    public void KeepTheFirstJumpOnlyAboveTheApproachingBoard(int progress, int x, int y)
    {
        using var frame = Pickup(x, y);
        Assert.False(RaceBoard.IsRiding(frame, progress));
        var route = new RaceMountainLaunch();
        Assert.True(route.Read(frame, progress, At(0), true));
        Assert.False(route.Read(frame, progress, At(40), false));
        Assert.False(route.Read(frame, progress, At(20), true));
        route.Reset();
        Assert.False(route.Read(frame, 0, At(0), true));
        Assert.False(route.Read(frame, 282, At(10), true));
        Assert.False(route.Read(frame, 287, At(20), true));
        Assert.False(route.Read(frame, 309, At(30), true));
        Assert.False(route.Read(frame, 565, At(40), true));
    }

    [Theory]
    [InlineData(576, 304, 384)] // Still climbing from below the upper platform.
    [InlineData(1080, 180, 136)] // Too far ahead and above the runner.
    [InlineData(444, 408, 188)] // Already passing underneath the runner.
    [InlineData(728, 340, 460)] // Lower route.
    public void KeepTheNormalControlsAwayFromTheLanding(int x, int y, int runner)
    {
        using var frame = Pickup(x, y, runner);
        Assert.False(new RaceMountainLaunch().Read(frame, 285, At(0), true));
    }

    [Theory]
    [InlineData(174, 604, 33, 51)] // Airborne control
    [InlineData(740, 300, 108, 64)] // Pickup arrow
    [InlineData(696, 386, 210, 12)] // Deck
    [InlineData(576, 400, 392, 48)] // Upper platform
    [InlineData(280, 558, 276, 48)] // Lower platform
    [InlineData(410, 100, 130, 180)] // Runner
    public void EveryLandmarkIsRequired(int x, int y, int w, int h)
    {
        using var frame = Pickup(800, 392);
        using var hidden = frame.SubMat(new Rect(x, y, w, h));
        hidden.SetTo(Sky);
        Assert.False(new RaceMountainLaunch().Read(frame, 285, At(0), true));
    }

    [Fact]
    public void APartiallyHiddenBoardCanFinishOneShortArcButNeverRenewThePause()
    {
        using var frame = Pickup(800, 392);
        using var next = Pickup(528, 592);
        using var middle = next.SubMat(new Rect(484, 580, 88, 36));
        middle.SetTo(Scalar.Black);
        var route = new RaceMountainLaunch();
        Assert.False(route.Read(next, 285, At(0), true));
        Assert.True(route.Read(frame, 285, At(20), true));
        Assert.True(route.Read(next, 285, At(354), true));
        Assert.False(route.Read(frame, 285, At(500), true));
        Assert.False(route.Read(frame, 285, At(540), true));
        route.Reset();
        Assert.True(route.Read(frame, 285, At(0), true));
        using var passed = Pickup(120, 492);
        Assert.False(route.Read(passed, 286, At(334), true));
        route.Reset();
        Assert.True(route.Read(frame, 285, At(0), true));
        frame.Set(604, 190, new Vec4b(0, 0, 0, 255));
        Assert.False(route.Read(frame, 285, At(45), true));
    }

    [Theory]
    [InlineData(584, 404, 215)]
    [InlineData(596, 328, 181)]
    [InlineData(612, 296, 190)]
    [InlineData(724, 340, 226)]
    public void AnApproachingBoardBelowTheRunnerGetsOneShortDrop(int x, int y, int runner)
    {
        using var first = Pickup(820, 256, 164);
        using var near = Pickup(x, y, runner);
        var route = new RaceMountainLaunch();
        Assert.True(route.Read(first, 284, At(0), true));
        Assert.False(route.WantsDrop);
        Assert.True(route.Read(near, 285, At(172), true));
        Assert.True(route.WantsDrop);
        route.DropSubmitted();
        Assert.False(route.WantsDrop);
        using var later = Pickup(x - 40, y + 16, runner);
        Assert.True(route.Read(later, 285, At(206), true));
        Assert.False(route.WantsDrop);
        route.Reset();
        Assert.False(route.WantsDrop);
        Assert.True(route.Read(first, 284, At(220), true));
        Assert.True(route.Read(near, 285, At(412), true));
        Assert.True(route.WantsDrop);
    }

    [Theory]
    [InlineData(680, 280, 210)] // Already descending onto the board.
    [InlineData(680, 340, 262)] // A normal low arc.
    [InlineData(792, 344, 204)] // Still ahead.
    [InlineData(508, 376, 170)] // Already passing the runner.
    [InlineData(588, 392, 418)] // Runner on the lower step.
    public void LowLateAndDistantPickupsKeepTheirNaturalArc(int x, int y, int runner)
    {
        using var first = Pickup(820, 256, 164);
        using var next = Pickup(x, y, runner);
        var route = new RaceMountainLaunch();
        Assert.True(route.Read(first, 284, At(0), true));
        route.Read(next, 285, At(162), true);
        Assert.False(route.WantsDrop);
    }

    [Fact]
    public void AStaleOrStationaryBoardCannotOrderADrop()
    {
        using var first = Pickup(676, 340, 166);
        using var next = Pickup(592, 384, 166);
        var route = new RaceMountainLaunch();
        Assert.True(route.Read(first, 284, At(0), true));
        Assert.False(route.WantsDrop);
        Assert.True(route.Read(first, 284, At(50), true));
        Assert.False(route.WantsDrop);
        Assert.True(route.Read(next, 285, At(100), true));
        Assert.True(route.WantsDrop);
        route.Read(next, 285, At(110), false);
        Assert.False(route.WantsDrop);
        route.Reset();
        route.Read(first, 284, At(120), true);
        route.Read(next, 285, At(470), true);
        Assert.False(route.WantsDrop);
    }

    private static Mat Pickup(int x, int y, int runner = 166)
    {
        var image = new Mat(720, 1280, MatType.CV_8UC4, Sky);
        void Box(int left, int top, int width, int height, Scalar colour) =>
            Cv2.Rectangle(image, new Rect(left, top, width, height), colour, -1);

        Box(448, runner, 64, 20, new(122, 131, 146, 255));
        Box(448, runner + 20, 64, 24, new(166, 171, 174, 255));
        Box(x - 76, y - 2, 152, 6, new(255, 199, 51, 255));
        Box(x - 110, y - 10, 34, 10, Scalar.Black);
        Box(x + 76, y - 10, 34, 10, Scalar.Black);
        Box(x - 20, y - 72, 24, 24, Scalar.White);
        foreach (var (left, top) in new[] { (x - 236, y + 12), (x - 496, y + 172) })
        {
            Box(left, top, 172, 10, new(4, 112, 149, 255));
            Box(left, top + 16, 172, 10, new(5, 27, 55, 255));
        }
        foreach (var (px, py) in new[] { (190, 604), (190, 654), (176, 638), (204, 638) })
            image.Set(py, px, new Vec4b(255, 255, 255, 255));
        Box(174, 612, 33, 1, Scalar.Black);
        return image;
    }
}
