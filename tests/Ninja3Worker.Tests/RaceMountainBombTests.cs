using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceMountainBombTests
{
    private static long At(int ms) => Qpc.Milliseconds(5000 + ms);

    [Theory]
    [InlineData(112, 156, false)]
    [InlineData(260, 400, true)]
    [InlineData(344, 213, false)]
    [InlineData(904, 325, true)]
    [InlineData(1044, 377, true)]
    [InlineData(1044, 188, false)]
    public void HeightIsRelativeToTheSlopingDeck(int x, int height, bool jump)
    {
        using var frame = Slope();
        Pair(frame, x, height);
        var bombs = new RaceMountainBombs();
        Assert.Equal(jump ? MountainBombLane.Jump : MountainBombLane.Slide, bombs.Select(frame, 483, At(0), true));
        foreach (int outside in new[] { 0, 466, 494 })
            Assert.Equal(MountainBombLane.None, bombs.Select(frame, outside, At(15), true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NearRowWinsUntilTheTrailingChargePasses(bool nearGround)
    {
        using var both = Slope();
        using var next = Slope();
        Pair(both, 268, nearGround ? 398 : 126);
        Pair(both, 964, nearGround ? 126 : 398);
        Pair(next, 628, nearGround ? 126 : 398);
        var bombs = new RaceMountainBombs();
        Assert.Equal(nearGround ? MountainBombLane.Jump : MountainBombLane.Slide, bombs.Select(both, 482, At(0), true));
        Assert.Equal(nearGround ? MountainBombLane.Slide : MountainBombLane.Jump, bombs.Select(next, 483, At(75), true));
    }

    [Fact]
    public void MissingRimCanBrieflyKeepASlideOnlyWithTheSameDeckAndForwardProgress()
    {
        using var high = Slope();
        Pair(high, 416, 157);
        using var deck = Slope();
        using var blank = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        var bombs = new RaceMountainBombs();
        Assert.Equal(MountainBombLane.Slide, bombs.Select(high, 478, At(0), true));
        Assert.Equal(MountainBombLane.Slide, bombs.Select(deck, 479, At(116), true));
        Assert.Equal(MountainBombLane.None, bombs.Select(deck, 479, At(121), true));
        foreach (var (image, progress, visible) in new[] { (blank, 478, true), (deck, 477, true),
            (deck, 480, true), (deck, 478, false) })
        {
            Assert.Equal(MountainBombLane.Slide, bombs.Select(high, 478, At(200), true));
            Assert.Equal(MountainBombLane.None, bombs.Select(image, progress, At(220), visible));
            Assert.Equal(MountainBombLane.None, bombs.Select(deck, 478, At(240), true));
        }
        Assert.Equal(MountainBombLane.Slide, bombs.Select(high, 478, At(300), true));
        bombs.Reset();
        Assert.Equal(MountainBombLane.None, bombs.Select(deck, 478, At(320), true));
    }

    [Fact]
    public void AButtonCanHideTheTrailingBombBottomButNotBothVerticalRims()
    {
        using var frame = Slope();
        Pair(frame, 516, 400);
        var bombs = new RaceMountainBombs();
        Cv2.Rectangle(frame, new Rect(672, 539, 88, 32), Scalar.Black, -1);
        Assert.Equal(MountainBombLane.Jump, bombs.Select(frame, 471, At(0), true));
        Cv2.Rectangle(frame, new Rect(672, 470, 88, 28), Scalar.Black, -1);
        Assert.Equal(MountainBombLane.None, bombs.Select(frame, 471, At(16), true));
    }

    [Fact]
    public void ARedButtonOrAFlatBackdropCannotSelectARoute()
    {
        var bombs = new RaceMountainBombs();
        using var sea = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(12, 145, 200, 255));
        Pair(sea, 450, 150);
        Assert.Equal(MountainBombLane.None, bombs.Select(sea, 480, At(0), true));
        using var deck = Slope();
        Charge(deck, 412, 272);
        Assert.Equal(MountainBombLane.None, bombs.Select(deck, 480, At(50), true));
        Charge(deck, 612, 272);
        Assert.Equal(MountainBombLane.None, bombs.Select(deck, 480, At(100), true));
        using var cropped = new Mat(deck, new Rect(0, 0, 800, 400));
        Assert.Equal(MountainBombLane.None, bombs.Select(cropped, 480, At(150), true));
    }

    private static Mat Slope()
    {
        var frame = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(28, 86, 149, 255));
        Cv2.Line(frame, new Point(0, 472), new Point(1279, 685), Scalar.All(30), 70);
        Cv2.Line(frame, new Point(0, 426), new Point(1279, 639), new Scalar(15, 129, 175, 255), 24);
        return frame;
    }

    private static void Pair(Mat frame, int x, int height)
    {
        int y = height + x / 6;
        Charge(frame, x, y);
        Charge(frame, x + 200, y + 33);
    }

    private static void Charge(Mat frame, int x, int y)
    {
        Cv2.Circle(frame, new Point(x, y), 34, new Scalar(125, 6, 9, 255), -1);
        Cv2.Circle(frame, new Point(x, y), 26, Scalar.Black, -1);
    }
}
