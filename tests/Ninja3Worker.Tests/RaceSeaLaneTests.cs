using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceSeaLaneTests
{
    [Theory]
    [InlineData("school", 293)]
    [InlineData("approach", 297)]
    [InlineData("surf", 299)]
    [InlineData("middle", 565)]
    [InlineData("late", 709)]
    [InlineData("elevated", 639)]
    [InlineData("post", 659)]
    [InlineData("last", 675)]
    public void ClearPassageUnderTheHazardNeedsLiveEvidence(string name, int pointer)
    {
        using var frame = Read(name);
        Assert.True(RaceSeaLane.HasLowerLane(frame, pointer));
        Assert.True(RaceSeaLane.HasLowerLane(frame, 0));
        Assert.False(RaceSeaLane.HasLowerLane(frame, 445));
    }

    [Theory]
    [InlineData("first", 292)]
    [InlineData("drop", 299)]
    [InlineData("rising", 301)]
    [InlineData("high", 302)]
    [InlineData("fall", 304)]
    public void OpeningCrestIdentifiesTheLowRouteWithWakeOutOfView(string name, int pointer)
    {
        using var frame = Read($"crest-{name}", includeCrest: true);
        Assert.True(RaceSeaLane.HasLowerLane(frame, 0));
        Assert.True(RaceSeaLane.HasLowerLane(frame, pointer));
        Assert.False(RaceSeaLane.HasLowerLane(frame, 565));
        Assert.False(RaceSeaLane.HasLowerLane(frame, 709));

        Cv2.Rectangle(frame, new Rect(246, 588, 90, 132), new Scalar(10, 174, 217, 255), -1);
        Assert.False(RaceSeaLane.HasLowerLane(frame, 0));
    }

    [Theory]
    [InlineData("sand", 286)]
    [InlineData("edge", 680)]
    [InlineData("gap", 681)]
    public void ShortOrMissingFoamAtPlatformsDoesNotCancelJumps(string name, int pointer)
    {
        using var frame = Read($"crest-{name}", includeCrest: true);
        Assert.False(RaceSeaLane.HasLowerLane(frame, 0));
        Assert.False(RaceSeaLane.HasLowerLane(frame, pointer));
    }

    [Fact]
    public void AWhiteEffectMustHaveClearWaterAboveAndBelow()
    {
        using var frame = Read("crest-first", includeCrest: true);
        Cv2.Rectangle(frame, new Rect(246, 588, 90, 132), Scalar.All(255), -1);
        Assert.False(RaceSeaLane.HasLowerLane(frame, 0));
    }

    [Theory]
    [InlineData("descending", 305)]
    [InlineData("spikes", 0)]
    [InlineData("edge", 676)]
    [InlineData("diving", 680)]
    public void LowFishRisingSpikesAndTheEndOfThePierStillPermitJumps(string name, int pointer)
    {
        using var frame = Read(name);
        Assert.False(RaceSeaLane.HasLowerLane(frame, pointer));
        Assert.False(RaceSeaLane.HasLowerLane(frame, 0));
    }

    [Theory]
    [InlineData("173219-799")]
    [InlineData("154209-728")]
    public void GapsBetweenIslandsStillNeedAJump(string name)
    {
        using var gap = TestFrames.Read("RaceTerrain", $"pier-{name}", new Rect(152, 106, 824, 534));
        Assert.False(RaceSeaLane.HasLowerLane(gap, 0));
    }

    [Fact]
    public void TheUpperSchoolCannotOverrideALowFishOrMissingSurfaceEvidence()
    {
        using var frame = Read("surf");
        Assert.True(RaceSeaLane.HasLowerLane(frame, 0));
        using var lower = Read("descending");
        var fish = new Rect(438, 324, 90, 90);
        using var from = lower.SubMat(fish);
        using var to = frame.SubMat(fish);
        from.CopyTo(to);
        Assert.False(RaceSeaLane.HasLowerLane(frame, 0));

        using var noWake = Read("surf");
        Cv2.Rectangle(noWake, new Rect(240, 420, 210, 150), new Scalar(10, 174, 217, 255), -1);
        Cv2.Rectangle(noWake, new Rect(246, 588, 90, 132), new Scalar(10, 174, 217, 255), -1);
        Assert.False(RaceSeaLane.HasLowerLane(noWake, 0));
    }

    [Fact]
    public void ThePostNeedsClearanceAndAnUnbrokenFloor()
    {
        using var blocked = Read("post");
        Assert.True(RaceSeaLane.HasLowerLane(blocked, 659));
        Cv2.Rectangle(blocked, new Rect(852, 420, 54, 64), new Scalar(10, 10, 10, 255), -1);
        Assert.False(RaceSeaLane.HasLowerLane(blocked, 659));

        using var gap = Read("post");
        Cv2.Rectangle(gap, new Rect(700, 450, 60, 96), new Scalar(10, 174, 217, 255), -1);
        Assert.False(RaceSeaLane.HasLowerLane(gap, 659));
    }

    // Lossless six-pixel grid from the water, obstacles and planks only.
    // Restore sampled pixels at their original positions without interpolation.
    private static Mat Read(string name, bool includeCrest = false)
    {
        int height = includeCrest ? 98 : 80;
        var frame = TestFrames.Read("RaceTerrain", $"sea-{name}", new Rect(0, 0, 144, height));
        var rows = frame.AsRows<Vec4b>();
        for (int y = 0; y < height; y++)
        for (int x = 0; x < 144; x++)
            rows[132 + 6 * y][240 + 6 * x] = rows[y][x];
        return frame;
    }
}
