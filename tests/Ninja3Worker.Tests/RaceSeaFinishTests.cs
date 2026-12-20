using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceSeaFinishTests
{
    // Synthetic colours encode water, the silver edge and the two pole
    // thresholds. Progress is supplied separately from the live observation.
    private static Mat Read(string name)
    {
        var frame = TestFrames.Read("RaceTerrain", $"sea-finish-{name}", new Rect(0, 0, 203, 15));
        var rows = frame.AsRows<Vec4b>();
        for (int y = 0; y < 15; y++)
        for (int x = 0; x < 203; x++)
            rows[368 + 24 * y][416 + 4 * x] = rows[y][x];
        return frame;
    }

    [Theory]
    [InlineData("approach", 731)]
    [InlineData("first", 733)]
    [InlineData("flash", 768)]
    [InlineData("shore", 769)]
    [InlineData("near", 770)]
    [InlineData("launch", 771)]
    [InlineData("low", 774)]
    [InlineData("dive", 777)]
    [InlineData("palm", 779)]
    public void LateSpikesKeepJumpsEvenWhenTheCameraDrops(string name, int progress)
    {
        using var frame = Read(name);
        Assert.True(RaceSeaObstacles.HasRisingSpikes(frame, progress));
        Assert.False(RaceSeaObstacles.HasRisingSpikes(frame, 0));
        Assert.False(RaceSeaObstacles.HasRisingSpikes(frame, 728));
        Assert.False(RaceSeaObstacles.HasRisingSpikes(frame, 785));
    }

    [Theory]
    [InlineData("behind")]
    [InlineData("fish")]
    [InlineData("single")]
    [InlineData("axe")]
    [InlineData("upper")]
    [InlineData("ramp")]
    [InlineData("mountain")]
    [InlineData("gate")]
    [InlineData("late-gate")]
    [InlineData("high-gate")]
    [InlineData("school")]
    [InlineData("beam")]
    [InlineData("hanging")]
    public void RequireTwoApproachingSilverSpikesAndTheSea(string name)
    {
        using var frame = Read(name);
        Assert.False(RaceSeaObstacles.HasRisingSpikes(frame, 774));
    }

    [Fact]
    public void OnePostOrNoReflectiveEdgesCannotStartTheJump()
    {
        using var pair = Read("approach");
        Assert.True(RaceSeaObstacles.HasRisingSpikes(pair, 731));
        using var one = pair.Clone();
        Cv2.Rectangle(one, new Rect(880, 368, 120, 144), new Scalar(23, 158, 209, 255), -1);
        Assert.False(RaceSeaObstacles.HasRisingSpikes(one, 731));
        var rows = pair.AsRows<Vec4b>();
        for (int y = 368; y <= 656; y += 24)
        for (int x = 432; x <= 1192; x += 4)
            if (WeekendVision.Minimum(rows[y][x]) >= 158)
                rows[y][x] = new Vec4b(23, 158, 209, 255);
        Assert.False(RaceSeaObstacles.HasRisingSpikes(pair, 731));
    }
}
