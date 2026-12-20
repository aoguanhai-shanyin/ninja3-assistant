using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceCaveLaneTests
{
    // Each grid keeps only the colour predicates used by this rule.
    // The background is an aggregate count, not a crop of the game.
    private static Mat Rope(string name) =>
        TestFrames.Read("RaceTerrain", $"cave-rope-{name}", new Rect(135, 124, 955, 413));

    private static Mat Pool(string name) =>
        TestFrames.Read("RaceTerrain", $"cave-pool-{name}", new Rect(135, 124, 955, 525));

    [Theory]
    [InlineData("first", 611)]
    [InlineData("triple", 614)]
    [InlineData("inverted", 619)]
    [InlineData("trail", 623)]
    [InlineData("cliff", 627)]
    public void TheUpperRouteContinuesAcrossTheSpikeRowsAndUpToTheStep(string name, int progress)
    {
        using var frame = Rope(name);
        Assert.True(RaceCaveLane.HasSpikeRope(frame, progress));
        foreach (int outside in new[] { 0, 445, 605, 609, 628, 674, 685 })
            Assert.False(RaceCaveLane.HasSpikeRope(frame, outside));
        using var band = frame.SubMat(new Rect(160, 472, 697, 65));
        band.SetTo(Scalar.Black);
        Assert.False(RaceCaveLane.HasSpikeRope(frame, progress));
    }

    [Fact]
    public void TheBirdsOnTheSameRopeDoNotStartTheBladeRule()
    {
        using var frame = Rope("early");
        Assert.True(RaceCaveLane.HasSpikeRope(frame, 610));
        Assert.False(RaceCaveLane.HasSpikeRope(frame, 605));
    }

    [Theory]
    [InlineData("skill")]
    [InlineData("rock")]
    [InlineData("pools")]
    [InlineData("gap")]
    public void NoRopeFromACoveredViewAPoolOrACliff(string name)
    {
        using var frame = Rope(name);
        Assert.False(RaceCaveLane.HasSpikeRope(frame, 617));
    }

    [Theory]
    [InlineData("high", 627)]
    [InlineData("ledge", 627)]
    [InlineData("climb", 627)]
    [InlineData("row", 631)]
    [InlineData("end", 639)]
    [InlineData("near", 675)]
    [InlineData("pair", 681)]
    [InlineData("web", 685)]
    [InlineData("floor", 689)]
    [InlineData("last", 690)]
    public void APoolRequiresItsVioletEdgeEvenWhenTheGroundIsBlack(string name, int progress)
    {
        using var frame = Pool(name);
        Assert.True(RaceCaveLane.HasGroundPool(frame, progress));
        foreach (int outside in new[] { 0, 610, 626, 640, 655, 673, 691, 693, 699 })
            Assert.False(RaceCaveLane.HasGroundPool(frame, outside));

        using var edges = new Mat();
        Cv2.InRange(frame, new Scalar(36, 0, 66, 255), new Scalar(69, 38, 119, 255), edges);
        frame.SetTo(new Scalar(88, 88, 88, 255), edges);
        Assert.False(RaceCaveLane.HasGroundPool(frame, progress));
    }

    [Theory]
    [InlineData("past", 691)]
    [InlineData("pit", 693)]
    public void EvenAVisiblePoolDoesNotOverrideTheGapApproach(string name, int progress)
    {
        using var frame = Pool(name);
        Assert.True(RaceCaveLane.HasGroundPool(frame, 690));
        Assert.False(RaceCaveLane.HasGroundPool(frame, progress));
    }

    [Theory]
    [InlineData("behind")]
    [InlineData("under")]
    [InlineData("floating")]
    [InlineData("flat")]
    [InlineData("spiders")]
    [InlineData("sky")]
    public void AnOverheadPoolOrSpiderAloneDoesNotRequestAJump(string name)
    {
        using var frame = Pool(name);
        Assert.False(RaceCaveLane.HasGroundPool(frame, 685));
    }

    [Fact]
    public void TheRaisedLedgeOnlyBelongsToTheFirstPoolSection()
    {
        using var frame = Pool("high");
        Assert.True(RaceCaveLane.HasGroundPool(frame, 627));
        Assert.False(RaceCaveLane.HasGroundPool(frame, 675));
    }

    [Fact]
    public void BothRoutesNeedAValidFrameAndTheCaveBackground()
    {
        using var rope = Rope("triple");
        using var pool = Pool("web");
        using var empty = new Mat();
        using var wrong = new Mat(720, 1280, MatType.CV_8UC3, Scalar.Black);
        foreach (var image in new[] { rope, pool })
        {
            using var background = image.SubMat(new Rect(135, 124, 955, 168));
            background.SetTo(Scalar.Black);
        }
        foreach (var image in new[] { empty, wrong, rope, pool })
        {
            Assert.False(RaceCaveLane.HasSpikeRope(image, 614));
            Assert.False(RaceCaveLane.HasGroundPool(image, 685));
        }
    }
}
