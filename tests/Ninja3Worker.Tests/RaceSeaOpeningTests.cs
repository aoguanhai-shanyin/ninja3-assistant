using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceSeaOpeningTests
{
    // Synthetic colours preserve the water, wake, crest, eye and body
    // predicates. Progress comes from the same frame before JPEG encoding.
    private static Mat Read(string name)
    {
        var frame = TestFrames.Read("RaceTerrain", $"sea-opening-{name}", new Rect(0, 0, 144, 98));
        var rows = frame.AsRows<Vec4b>();
        for (int y = 0; y < 98; y++)
        for (int x = 0; x < 144; x++)
            rows[132 + 6 * y][240 + 6 * x] = rows[y][x];
        return frame;
    }

    [Theory]
    [InlineData("short", 303)]
    [InlineData("curl", 305)]
    [InlineData("mid", 303)]
    [InlineData("track", 302)]
    [InlineData("trace", 301)]
    [InlineData("foam", 299)]
    [InlineData("left", 304)]
    [InlineData("wide", 304)]
    [InlineData("runner", 304)]
    [InlineData("last", 306)]
    [InlineData("dash", 303)]
    public void TheHighSchoolBeforeTheBridgeHasAClearLowerRoute(string name, int progress)
    {
        using var frame = Read(name);
        Assert.True(RaceSeaLane.HasLowerLane(frame, progress));
        Assert.True(RaceSeaLane.HasLowerLane(frame, progress, following: true));
        Assert.False(RaceSeaLane.HasLowerLane(frame, 0, following: true));
        Assert.False(RaceSeaLane.HasLowerLane(frame, 296));
        Assert.False(RaceSeaLane.HasLowerLane(frame, 307));
        Assert.False(RaceSeaLane.HasLowerLane(frame, 565));
    }

    [Theory]
    [InlineData("single")]
    [InlineData("lower")]
    [InlineData("mixed")]
    [InlineData("deep")]
    [InlineData("after")]
    [InlineData("gap")]
    [InlineData("bridge")]
    [InlineData("other")]
    [InlineData("no-crest")]
    public void DivesMissingFishOrTheBridgeCannotStartOrContinueTheSlide(string name)
    {
        using var frame = Read(name);
        Assert.False(RaceSeaLane.HasLowerLane(frame, 303));
        Assert.False(RaceSeaLane.HasLowerLane(frame, 303, following: true));
    }

    [Theory]
    [InlineData("short")]
    [InlineData("mid")]
    [InlineData("foam")]
    public void OnlyTheRunnerMayOccludeTheApproach(string name)
    {
        using var frame = Read(name);
        Assert.True(RaceSeaLane.HasLowerLane(frame, 303));
        Cv2.Rectangle(frame, new Rect(756, 390, 24, 36), Scalar.All(0), -1);
        Assert.False(RaceSeaLane.HasLowerLane(frame, 303));
    }

    [Theory]
    [InlineData(246, 652, 9)]
    [InlineData(696, 698, 17)]
    public void AThinCrestBetweenSampleRowsStillNeedsAClearApproach(int left, int y, int count)
    {
        using var frame = Read("no-crest");
        Assert.False(RaceSeaLane.HasLowerLane(frame, 303));
        // Only one row of this curling crest is wide enough. Keep the
        // original horizontal spacing and water checks on both sides.
        var sea = new Scalar(10, 174, 217, 255);
        Cv2.Rectangle(frame, new Rect(left, y - 12, count * 6, 25), sea, -1);
        Cv2.Rectangle(frame, new Rect(left, y, count * 6, 1), Scalar.All(255), -1);
        Assert.True(RaceSeaLane.HasLowerLane(frame, 303));
        Assert.True(RaceSeaLane.HasLowerLane(frame, 303, following: true));
        Assert.False(RaceSeaLane.HasLowerLane(frame, 0));
        Assert.False(RaceSeaLane.HasLowerLane(frame, 307));
        using var blocked = frame.Clone();
        Cv2.Rectangle(blocked, new Rect(756, 390, 24, 36), Scalar.All(0), -1);
        Assert.False(RaceSeaLane.HasLowerLane(blocked, 303, following: true));
        Cv2.Rectangle(frame, new Rect(left, y + 12, count * 6, 1), Scalar.All(0), -1);
        Assert.False(RaceSeaLane.HasLowerLane(frame, 303, following: true));
    }

    [Fact]
    public void ASecondCrestStillNeedsWaterOnBothSides()
    {
        using var frame = Read("mid");
        Assert.True(RaceSeaLane.HasLowerLane(frame, 303));
        Cv2.Rectangle(frame, new Rect(696, 588, 151, 127), Scalar.All(255), -1);
        Assert.False(RaceSeaLane.HasLowerLane(frame, 303));
    }

    [Fact]
    public void APassingDiverMustNotBrieflyRearmTheLowerRoute()
    {
        using var frame = Read("short");
        using var mixed = Read("mixed");
        using var fish = mixed.SubMat(new Rect(612, 354, 66, 60));
        Assert.True(RaceSeaLane.HasLowerLane(frame, 304));
        // The same diver drifts from x360 to x342 in front of the wake.
        foreach (int eye in new[] { 360, 342 })
        {
            using var current = frame.Clone();
            using var target = current.SubMat(new Rect(eye - 24, 372, 66, 60));
            fish.CopyTo(target);
            Assert.False(RaceSeaLane.HasLowerLane(current, 304));
            Assert.False(RaceSeaLane.HasLowerLane(current, 304, following: true));
        }
        // Red equipment without the grey body cannot veto a safe route.
        Cv2.Rectangle(frame, new Rect(342, 378, 12, 12), new Scalar(205, 10, 10, 255), -1);
        Assert.True(RaceSeaLane.HasLowerLane(frame, 304, following: true));
    }

    [Fact]
    public void ACloserDiverCancelsTheHighFishHint()
    {
        using var frame = Read("short");
        using var mixed = Read("mixed");
        Assert.True(RaceSeaLane.HasLowerLane(frame, 303));
        // Keep the full water grid intact. Move the diver up to y330.
        using var source = mixed.SubMat(new Rect(612, 354, 66, 60));
        using var target = frame.SubMat(new Rect(612, 324, 66, 60));
        source.CopyTo(target);
        Assert.False(RaceSeaLane.HasLowerLane(frame, 303));
    }
}
