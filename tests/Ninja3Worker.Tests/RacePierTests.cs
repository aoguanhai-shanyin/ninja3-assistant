using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RacePierTests
{
    private static readonly Scalar Water = new(10, 174, 217, 255);

    [Theory]
    [InlineData(60)]
    [InlineData(120)]
    public void OnlyAnOccludedContinuousPierMayCancelAPit(int width)
    {
        using var pier = Pier();
        long t = Qpc.Now;
        using var race = new RaceAvoidance(multiplayer: true);
        using var other = new RaceAvoidance();
        Assert.Null(other.Dodge(pier, [], t));
        Assert.True(other.RaceGapAhead);
        Assert.Null(race.Dodge(pier, [], t));
        Assert.False(race.RaceGapAhead);
        Assert.Null(race.Dodge(pier, [], t + Qpc.Milliseconds(40)));

        // A real break has uninterrupted water through the deck.
        Cv2.Rectangle(pier, new Rect(700, 350, width, 230), Water, -1);
        Assert.Null(race.Dodge(pier, [], t + Qpc.Milliseconds(80)));
        Assert.True(race.RaceGapAhead);
        Assert.Equal(new ScreenPoint(1090, 630), race.Dodge(pier, [], t + Qpc.Milliseconds(120)));
        Assert.Equal("pit", race.LastDodge);
    }

    [Fact]
    public void OneContinuousBreakCannotKeepCancellingTheSkatingPlan()
    {
        using var deck = Pier();
        using var gap = deck.Clone();
        Cv2.Rectangle(gap, new Rect(700, 350, 120, 230), Water, -1);
        using var race = new RaceAvoidance(multiplayer: true);
        long t = Qpc.Now;
        ScreenPoint? Read(Mat mat, int ms) => race.Dodge(mat, [], t + Qpc.Milliseconds(ms));
        Assert.Null(Read(gap, 0));
        Assert.Equal(new ScreenPoint(1090, 630), Read(gap, 100));
        race.PitSubmitted();
        for (int ms = 400; ms <= 2400; ms += 100)
        {
            Assert.Null(Read(ms == 900 ? deck : gap, ms));
            if (ms != 900) Assert.True(race.RaceGapAhead);
        }
        Assert.Null(Read(deck, 2500));
        Assert.Null(Read(deck, 2600));
        Assert.Null(Read(gap, 2700));
        Assert.Equal(new ScreenPoint(1090, 630), Read(gap, 2800));
    }

    [Theory]
    [InlineData(17, 2)]
    [InlineData(17, 3)]
    [InlineData(34, 2)]
    public void ABriefClearFlashAtHighFrameRatesCannotRearmTheSameGap(int step, int count)
    {
        using var deck = Pier();
        using var gap = deck.Clone();
        Cv2.Rectangle(gap, new Rect(700, 350, 120, 230), Water, -1);
        using var race = new RaceAvoidance(multiplayer: true);
        long t = Qpc.Now;
        ScreenPoint? Read(Mat mat, int ms) => race.Dodge(mat, [], t + Qpc.Milliseconds(ms));
        Assert.Null(Read(gap, 0));
        Assert.Equal(new ScreenPoint(1090, 630), Read(gap, step));
        race.PitSubmitted();

        // The same gap is still present when a short foreground flash ends.
        for (int i = 0; i < count; i++)
            Assert.Null(Read(deck, 400 + i * step));
        Assert.Null(Read(gap, 400 + count * step));
        Assert.Null(Read(gap, 400 + (count + 1) * step));
        Assert.True(race.CrossingSameGap);

        // A sustained clear deck must still release the latch.
        for (int i = 0; i < 4; i++)
            Assert.Null(Read(deck, 700 + i * step));
        Assert.False(race.CrossingSameGap);
        Assert.Null(Read(gap, 900));
        Assert.Equal(new ScreenPoint(1090, 630), Read(gap, 900 + step));
    }

    [Fact]
    public void TheSecondCrossingDoesNotInheritClearFramesFromTheFirst()
    {
        using var deck = Pier();
        using var gap = deck.Clone();
        Cv2.Rectangle(gap, new Rect(700, 350, 120, 230), Water, -1);
        using var race = new RaceAvoidance(multiplayer: true);
        long t = Qpc.Now;
        ScreenPoint? Read(Mat mat, int ms) => race.Dodge(mat, [], t + Qpc.Milliseconds(ms));
        Assert.Null(Read(gap, 0));
        Assert.Equal(new ScreenPoint(1090, 630), Read(gap, 50));
        race.PitSubmitted();
        Assert.Null(Read(deck, 400));
        Assert.Null(Read(deck, 450));
        Assert.False(race.CrossingSameGap);
        Assert.Null(Read(gap, 500));
        Assert.Equal(new ScreenPoint(1090, 630), Read(gap, 550));
        race.PitSubmitted();

        Assert.Null(Read(deck, 950));
        Assert.Null(Read(gap, 1000));
        Assert.Null(Read(gap, 1050));
        Assert.True(race.CrossingSameGap);
    }

    [Fact]
    public void AFurtherEdgeDoesNotNeedToWaitForClearFrames()
    {
        using var near = Pier(shadow: false);
        using var far = near.Clone();
        Cv2.Rectangle(near, new Rect(700, 350, 120, 230), Water, -1);
        Cv2.Rectangle(far, new Rect(820, 350, 120, 230), Water, -1);
        using var race = new RaceAvoidance(multiplayer: true);
        long t = Qpc.Now;
        Assert.Null(race.Dodge(near, [], t));
        Assert.Equal(new ScreenPoint(1090, 630), race.Dodge(near, [], t + Qpc.Milliseconds(17)));
        race.PitSubmitted();
        Assert.Equal(new ScreenPoint(1090, 630), race.Dodge(far, [], t + Qpc.Milliseconds(350)));
    }

    [Fact]
    public void AVisibleBombOnThePierStillNeedsADuck()
    {
        using var pier = Pier();
        using var race = new RaceAvoidance(multiplayer: true);
        long t = Qpc.Now;
        WeekendPeak[] peaks = [new("bomb", new Rect(725, 365, 38, 55), .98f)];
        Assert.Null(race.Dodge(pier, peaks, t));
        Assert.Equal(new ScreenPoint(190, 630), race.Dodge(pier, peaks, t + Qpc.Milliseconds(50)));
        Assert.Equal("bomb", race.LastDodge);
    }

    private static Mat Pier(bool shadow = true)
    {
        var image = new Mat(720, 1280, MatType.CV_8UC4, Water);
        Cv2.Rectangle(image, new Rect(0, 480, 1280, 38), new Scalar(0, 42, 57, 255), -1);
        Cv2.Rectangle(image, new Rect(0, 480, 1280, 23), new Scalar(4, 84, 103, 255), -1);
        if (shadow) Cv2.Rectangle(image, new Rect(700, 320, 60, 270), new Scalar(31, 125, 160, 255), -1);
        return image;
    }

    [Fact]
    public void PalmAndControlShadowsDoNotTurnPlanksIntoGaps()
    {
        using var race = new RaceAvoidance(multiplayer: true);
        long at = Qpc.Now;
        foreach (string name in new[] { "175449-376", "175517-224", "175517-491" })
        {
            using var rgba = Read(name);
            race.Dodge(rgba, [], at += Qpc.Milliseconds(100));
            Assert.False(race.RaceGapAhead, name);
        }
    }

    [Fact]
    public void ActualGapsBetweenIslandsStillRequestAJump()
    {
        using var race = new RaceAvoidance(multiplayer: true);
        long at = Qpc.Now;
        foreach (string name in new[] { "173219-799", "154209-728" })
        {
            using var rgba = Read(name);
            race.Dodge(rgba, [], at += Qpc.Milliseconds(100));
            Assert.True(race.RaceGapAhead, name);
        }
    }

    // Preserve the continuous player search, floor contrast, pier and wall
    // regions so a missing plank is measured from the same pixels as a shadow.
    private static Mat Read(string name) =>
        TestFrames.Read("RaceTerrain", $"pier-{name}", new Rect(152, 106, 824, 534));
}
