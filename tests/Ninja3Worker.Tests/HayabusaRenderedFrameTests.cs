using Xunit;

namespace Ninja3Worker;

public sealed class HayabusaRenderedFrameTests
{
    [Fact]
    public void RecognizesTallPlayerWithFeetOnTheRope()
    {
        var standing = new PlayerBody(338, 322, 414, 438, .8f);
        Assert.True(HayabusaGuidance.StandingOnRope(standing, 443));
        Assert.False(HayabusaGuidance.StandingOnRope(standing with { Top = 304, Bottom = 420 }, 443));
        Assert.False(HayabusaGuidance.StandingOnRope(standing with { Top = 450, Bottom = 550 }, 443));
    }

    [Fact]
    public void OverheadFanDoesNotRequireCrossingTheRope()
    {
        var body = new PlayerBody(327, 347, 421, 438, .9f);
        var position = new RopePosition(374, 393, 443, false, true);
        var sprite = new HayabusaTrack(1, new("shuriken", new(326, 358, 404, 410, .8f)), 365, 384, 17, 25, 2);
        HayabusaObject[] fan = [Slash(672, 328), Slash(667, 199), Slash(675, 230)];
        Assert.True(HayabusaGuidance.IsSpriteUnderFan(sprite, body, 0, 0, fan));
        Assert.False(HayabusaGuidance.IsSpriteUnderFan(sprite with { Vx = -900 }, body, 0, 0, fan));
        Assert.False(HayabusaGuidance.IsSpriteUnderFan(sprite, body, 0, 0, fan[..2]));
        Assert.False(HayabusaGuidance.IsSpriteUnderFan(sprite, body, 0, 0, [.. fan[..2], Slash(900, 230)]));
        var crossing = new HayabusaFanCrossing();
        crossing.Read(position, fan, Qpc.Milliseconds(1000));
        Assert.Equal(HayabusaCrossing.Unclear, crossing.Read(position,
            [Slash(621, 175), Slash(616, 326), Slash(630, 227)], Qpc.Milliseconds(1040)));

        static HayabusaObject Slash(int x, int bottom) => new("slash", new(x - 70, bottom - 80, x + 70, bottom, .85f));
    }

    [Fact]
    public void JumpsIncomingFirePairOnlyWhenTheUpperEscapeIsClear()
    {
        // Positions and velocities from max-difficulty frame 1049, before the two lanes converge.
        var player = new RopePosition(384, 398, 443, false, true);
        var upper = new HayabusaTrack(1, new("fire", new(874, 328, 1008, 396, .8f)), 941, 362, -832, -150, 2);
        var lower = new HayabusaTrack(2, new("fire", new(883, 445, 1023, 499, .8f)), 953, 472, -871, 143, 3);
        Assert.True(ShouldJump(upper, lower));
        Assert.False(ShouldJump(upper));
        Assert.False(ShouldJump(upper with { Vx = 832 }, lower));
        Assert.False(ShouldJump(upper, lower with { X = 1110 }));
        Assert.False(ShouldJump(upper, lower with { Hits = 1 }));
        var overhead = new HayabusaTrack(3, new("slash", new(340, 220, 430, 270, .8f)), 385, 245, 0, 0, 5);
        Assert.False(ShouldJump(upper, lower, overhead));

        bool ShouldJump(params HayabusaTrack[] tracks) => HayabusaGuidance.ShouldJumpFirePair(player, 0, 0, tracks);
    }

    [Fact]
    public void RepeatedSdkFramesPreserveMeasuredShurikenVelocity()
    {
        // Training recording, frames 71–82. Frame 83 first shows the same shuriken at x=812.3.
        var tracker = new HayabusaTracks();
        var first = Sample(618, 618, 654.2f);
        Sample(658, 618, 654.2f);
        Sample(696, 618, 654.2f);
        var second = Sample(733, 733, 679.1f);
        foreach (int time in new[] { 769, 805, 845, 883, 920 })
            Assert.Equal(second, Sample(time, 733, 679.1f));
        var third = Sample(959, 959, 747.9f);
        Assert.Equal(first.Id, third.Id);
        Assert.Equal(3, third.Hits);
        Assert.InRange(third.Vx, 225, 245);
        Assert.InRange(Math.Abs(third.X + .120 * third.Vx - 812.3), 0, 38);
        Assert.Equal(third, Sample(999, 959, 747.9f));
        Assert.Equal(third, Sample(1040, 959, 747.9f));
        Assert.Empty(tracker.Update([], Qpc.Milliseconds(1210), Qpc.Milliseconds(959)));
        Assert.NotEqual(first.Id, Sample(1250, 1250, 900).Id);

        HayabusaTrack Sample(int at, int imageAt, float x) => Assert.Single(tracker.Update(
            [new("shuriken", new(x - 20, 268, x + 20, 292, .9f))], Qpc.Milliseconds(at), Qpc.Milliseconds(imageAt)));
    }
}
