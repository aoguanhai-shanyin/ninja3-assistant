using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

[Collection(nameof(ReplayDeviceTiming))]
public sealed class SharedNinjutsuGaugeTests
{
    [Theory]
    [InlineData(64, 68, 50)]
    [InlineData(64, 362, 50)]
    [InlineData(75, 334, 57)]
    [InlineData(75, 374, 58)]
    public void FullPrimaryAcceptsWhiteGoldAndBothMixesButRejectsGrayGaps(int x, int y, int radius)
    {
        var center = new Point(x, y);
        var target = new ScreenPoint(x, y);
        var gold = new Scalar(255, 186, 25, 255);
        using var rgba = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        Cv2.Circle(rgba, center, radius - 16, new Scalar(25, 103, 233, 255), -1);
        Cv2.Line(rgba, center + new Point(-17, -14), center + new Point(17, 14), Scalar.All(255), 4);
        foreach (int angle in new[] { 0, 18, 270, 360 })
        {
            Cv2.Circle(rgba, center, radius, Scalar.All(255), 5);
            if (angle > 0) Cv2.Ellipse(rgba, center, new Size(radius, radius), 0, 270 - angle, 270, gold, 5);
            Assert.Equal(target, NinjutsuGauge.FindFull(rgba, knownLowerSkill: true, includePortrait: false));
            // 185's unfilled arc is light gray, including pixels as bright as 220.
            Cv2.Ellipse(rgba, center, new Size(radius, radius), 0, 270, 343, Scalar.All(219), 7);
            Assert.Null(NinjutsuGauge.FindFull(rgba, knownLowerSkill: true, includePortrait: false));
            Assert.False(BattleNinjutsuReader.HasCharge(rgba, target, radius, allowWhiteCharge: true));
        }
    }

    [Fact]
    public void ADeliveredPrimaryNeedsTwoFreshMatchingFullFramesToRetry()
    {
        var point = new ScreenPoint(75, 374);
        var center = new Point(75, 374);
        using var rgba = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        Cv2.Circle(rgba, center, 58, Scalar.All(255), 5);
        var retry = new NinjutsuRetry();
        long start = Qpc.Now;
        retry.Submitted(point, start, retry: false);
        bool Check(int ms) => retry.Confirmed(rgba, point, start + Qpc.Milliseconds(ms));
        Assert.False(Check(1000));
        Assert.False(Check(1100)); // an empty ring alone
        Cv2.Circle(rgba, center, 24, new Scalar(35, 96, 248, 255), -1);
        Assert.False(Check(1200));
        Assert.False(Check(1200)); // duplicate frame
        Assert.False(Check(1600)); // discontinuity
        Assert.True(Check(1700));
        retry.Submitted(point, start + Qpc.Milliseconds(1700), retry: true);
        Assert.False(Check(3600));
        Assert.False(Check(3700));
        Cv2.Ellipse(rgba, center, new Size(58, 58), 0, 270, 329, Scalar.All(214), 8);
        Assert.False(Check(3800));
        Cv2.Circle(rgba, center, 58, Scalar.All(255), 5);
        Assert.False(Check(3900));
        Assert.True(Check(4000));
    }

    [Theory]
    [InlineData("Abyss")]
    [InlineData("Bounty")]
    [InlineData("WarmSnow")]
    public async Task UnconsumedPrimaryRetriesWithoutClickingTheAnimationOrReplayingAnOldFrame(string name)
    {
        var point = new ScreenPoint(75, 374);
        using var rgba = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        var center = new Point(75, 374);
        Cv2.Circle(rgba, center, 24, new Scalar(35, 96, 248, 255), -1);
        Cv2.Circle(rgba, center, 58, Scalar.All(255), 5);
        using var skill = new BattleNinjutsu(Enum.Parse<NinjutsuMode>(name));
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        Feed();
        Assert.True(SpinWait.SpinUntil(() => device.Presses.Count == 1, 500));
        await Task.Delay(1050);
        Cv2.Ellipse(rgba, center, new Size(58, 58), 0, 270, 329, Scalar.All(214), 8);
        Feed();
        Feed();
        await Task.Delay(40);
        Assert.Single(device.Presses);
        Cv2.Circle(rgba, center, 58, Scalar.All(255), 5);
        var old = Feed();
        skill.Update(old, touch, point, null, rgba);
        await Task.Delay(50);
        Assert.Single(device.Presses);
        Feed();
        Assert.True(SpinWait.SpinUntil(() => device.Presses.Count == 2, 500));
        await touch.Pause();
        Assert.True(touch.Resume());
        skill.Update(old, touch, point, null, rgba);
        await Task.Delay(50);
        Assert.Equal(new[] { point, point }, device.Presses.ToArray());

        GameScreen Feed()
        {
            Assert.True(touch.TryStamp(++sequence, out var frame));
            var screen = new GameScreen(frame, GameScene.Battle);
            skill.Update(screen, touch, point, null, rgba);
            return screen;
        }
    }
}
