using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceBambooHazardTests
{
    // Matched jade and rock sample counts out of 61 on the same two rows.
    // At landing the camera has not yet returned to the usual deck height.
    [Theory]
    [InlineData(715, 612, 35, 58)] // 185 17:21:39.005, immediately before the unwanted jump
    [InlineData(717, 532, 52, 60)] // 185 17:21:39.339
    [InlineData(715, 532, 61, 53)] // 152 13:15:34.594
    public void WalkFromTheLowerLandingBeforeTheLastSpring(int x, int y, int jade, int stone)
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(90, 160, 104, 255));
        Assert.Equal(SpringSection.None, RaceSprings.Section(frame, x, SpringSection.None));
        Cv2.Rectangle(frame, new Rect(304, y, jade * 12, 1), new Scalar(18, 139, 123, 255), -1);
        Assert.Equal(SpringSection.None, RaceSprings.Section(frame, x, SpringSection.None));
        Cv2.Rectangle(frame, new Rect(304, y + 52, stone * 12, 1), Scalar.Black, -1);
        Assert.Equal(SpringSection.BambooLast, RaceSprings.Section(frame, x, SpringSection.None));
        Assert.Equal(SpringSection.None, RaceSprings.Section(frame, 714, SpringSection.BambooFirst));
        Assert.Equal(SpringSection.None, RaceSprings.Section(frame, 0, SpringSection.None));
        Cv2.Rectangle(frame, new Rect(0, 104, 1280, 344), new Scalar(20, 156, 204, 255), -1);
        Assert.Equal(SpringSection.None, RaceSprings.Section(frame, x, SpringSection.None));
    }

    // Counts from the 61 deck and rock samples on the approach below the first kite.
    [Theory]
    [InlineData(677, 52, 60)] // 13:20:29.275, just before the skill covers the runway
    [InlineData(680, 42, 55)] // 18:40:19.234, last visible deck before the wall
    [InlineData(681, 51, 56)] // 17:31:02.429
    [InlineData(681, 35, 57)] // 18:06:33.817
    [InlineData(685, 51, 56)] // the pad has just come into view
    [InlineData(687, 48, 59)] // a gap jump here missed the pad
    [InlineData(689, 43, 58)] // 12:33:34.726, a later takeoff
    public void MissingTheKiteRequiresWalkingOnTheLowerRunway(int x, int jade, int stone)
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(90, 160, 104, 255));
        var blue = new Scalar(47, 82, 163, 255);
        Cv2.Rectangle(frame, new Rect(x - 21, 35, 43, 9), blue, -1);
        Cv2.FillConvexPoly(frame, [new(x - 10, 44), new(x + 10, 44), new(x, 59)], blue);
        Cv2.Rectangle(frame, new Rect(304, 516, jade * 12, 1), new Scalar(18, 139, 123, 255), -1);
        Cv2.Rectangle(frame, new Rect(304, 568, stone * 12, 1), Scalar.Black, -1);
        // A mounted kite can also show the runway, but has no jump button.
        Assert.Equal(SpringSection.None, RaceSprings.Read(frame));
        Cv2.Rectangle(frame, new Rect(1070, 610, 25, 30), Scalar.White, -1);
        var approach = new RaceSpringApproach();
        Assert.Equal(SpringSection.BambooFirst, approach.Read(frame, SpringSection.None, false));
        Assert.Equal(SpringSection.None, RaceSprings.Section(frame, 676, SpringSection.None));
        Assert.Equal(SpringSection.None, RaceSprings.Section(frame, 691, SpringSection.None));
        Assert.Equal(SpringSection.None, RaceSprings.Section(frame, 0, SpringSection.BambooFirst));

        // The camera moves off the floor during launch. Keep an existing arc only.
        Cv2.Rectangle(frame, new Rect(304, 510, 721, 72), new Scalar(90, 160, 104, 255), -1);
        Assert.Equal(SpringSection.None, RaceSprings.Read(frame));
        Assert.Equal(SpringSection.BambooFirst, RaceSprings.Section(frame, 692, SpringSection.BambooFirst));
        Cv2.Rectangle(frame, new Rect(0, 104, 1280, 344), new Scalar(20, 156, 204, 255), -1);
        Assert.Equal(SpringSection.None, RaceSprings.Section(frame, 692, SpringSection.BambooFirst));
    }

    // Canonical colours encode each probe result. The backdrop keeps only its
    // count. The progress marker and slide template are separate live inputs.
    private static Mat Read(string name) =>
        TestFrames.Read("RaceTerrain", $"bamboo-{name}", new Rect(135, 124, 954, 445));

    [Theory]
    [InlineData("forward", 648)]
    [InlineData("near", 660)]
    [InlineData("dark", 659)]
    [InlineData("low", 659)]
    public void LowInkKeepsJumpingBeforeTheKiteRunway(string name, int progress)
    {
        using var frame = Read("ink-" + name);
        Assert.True(RaceBambooLane.HasLowInk(frame, progress));
        foreach (int other in new[] { 0, 643, 661, 663, 669, 671, 695 })
            Assert.False(RaceBambooLane.HasLowInk(frame, other));
        using var overhead = frame.SubMat(new Rect(368, 308, 721, 49));
        overhead.SetTo(Scalar.Black);
        Assert.False(RaceBambooLane.HasLowInk(frame, progress));
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("high")]
    [InlineData("faded")]
    [InlineData("air")]
    [InlineData("runway")]
    [InlineData("kite")]
    public void NoJumpForHighMistOrTheKiteEvenWithAnEarlyMarker(string name)
    {
        using var frame = Read("ink-" + name);
        Assert.False(RaceBambooLane.HasLowInk(frame, 659));
    }

    [Theory]
    [InlineData("early", 695)]
    [InlineData("near", 696)]
    [InlineData("pair", 697)]
    [InlineData("red", 704)]
    [InlineData("dart", 705)]
    public void BothLowBirdsAndTheirStreaksAreVisibleBeforeThePad(string name, int progress)
    {
        using var frame = Read("bird-" + name);
        Assert.True(RaceBambooLane.HasLowBird(frame, progress));
        foreach (int other in new[] { 0, 659, 671, 694, 706, 708, 710, 718 })
            Assert.False(RaceBambooLane.HasLowBird(frame, other));
        using var flight = frame.SubMat(new Rect(344, 380, 645, 73));
        flight.SetTo(new Scalar(240, 155, 28, 255));
        Assert.False(RaceBambooLane.HasLowBird(frame, progress));
    }

    [Theory]
    [InlineData("late")]
    [InlineData("passed")]
    [InlineData("target")]
    [InlineData("flat")]
    [InlineData("pad")]
    [InlineData("wall")]
    public void ATargetOrLauncherWithoutLowBirdsStillRequiresWalking(string name)
    {
        using var frame = Read("bird-" + name);
        Assert.False(RaceBambooLane.HasLowBird(frame, 700));
    }

    [Theory]
    [InlineData("ink-dark", 659)]
    [InlineData("bird-pair", 697)]
    public void BothRulesNeedBambooAndTheJadeDeckOverRock(string name, int progress)
    {
        using var frame = Read(name);
        foreach (var area in new[] { new Rect(135, 124, 955, 150), new Rect(304, 516, 721, 1),
                     new Rect(304, 568, 721, 1) })
        {
            using var copy = frame.Clone();
            using var missing = copy.SubMat(area);
            missing.SetTo(new Scalar(56, 116, 180, 255));
            Assert.False(RaceBambooLane.HasLowInk(copy, progress));
            Assert.False(RaceBambooLane.HasLowBird(copy, progress));
        }
    }
}
