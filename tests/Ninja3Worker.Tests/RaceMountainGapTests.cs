using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceMountainGapTests
{
    // 2026-12-20. The same 16 px grid retains all 935 measured pixels
    // from each capture. Progress comes from the independent HUD trace.
    private static Mat Read(string name) =>
        TestFrames.Read("RaceTerrain", $"mountain-gap-{name}", new Rect(170, 152, 880, 264));

    [Theory]
    [InlineData("spikes", 667)] // 152 12:23:42.216
    [InlineData("drop", 668)]   // 152 12:37:59.716, spikes already cleared by the weapon
    [InlineData("ledge", 669)]  // 152 12:38:00.216, narrow landing
    [InlineData("jump", 671)]   // 152 12:23:43.716, floor below the camera
    [InlineData("fast", 667)]   // 185 12:23:27.235
    [InlineData("dash", 667)]   // 152 12:03:12.550, dash covers some of the sky
    public void TheSpikeApproachAndShortLandingHoldOffTheScheduledDive(string name, int progress)
    {
        using var frame = Read(name);
        Assert.True(RaceMountainGap.NeedsJumpOnly(frame, progress));
    }

    [Theory]
    [InlineData("sea", 667)]       // 152 12:42:43.715
    [InlineData("bamboo", 667)]    // 185 12:33:26.226, moved one HUD pixel into the window
    [InlineData("lightning", 669)] // 185 12:42:02.232
    [InlineData("flash", 671)]     // 152 12:03:14.050, weapon hides the terrain
    public void BlueEffectsAndOtherCoursesDoNotIdentifyTheGap(string name, int progress)
    {
        using var frame = Read(name);
        Assert.False(RaceMountainGap.NeedsJumpOnly(frame, progress));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(665)]
    [InlineData(666)]
    [InlineData(672)]
    [InlineData(675)]
    public void TheFirstJumpAndTheNextBladeKeepTheirUsualMovement(int progress)
    {
        using var frame = Read("drop");
        Assert.False(RaceMountainGap.NeedsJumpOnly(frame, progress));
    }
}
