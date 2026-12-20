using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WarmSnowSharedNinjutsuTests : IDisposable
{
    private readonly DirectoryInfo assets = Directory.CreateTempSubdirectory("snow-gauge-");

    public void Dispose() => assets.Delete(recursive: true);

    [Theory]
    [InlineData("blood-ready", true)]
    [InlineData("blood-relay-ready", true)]
    [InlineData("blood-partial-0050", false)]
    [InlineData("blood-partial-0150", false)]
    [InlineData("blood-partial-0210", false)]
    public void SharedGaugeDistinguishesBloodShadowReadyFromSnowPartialOrPinkRing(string fixture, bool ready)
    {
        using var rgba = WarmSnowFrames.Read(fixture);
        using var abyss = new BattleNinjutsu(NinjutsuMode.Abyss, assets.FullName);
        using var bounty = new BattleNinjutsu(NinjutsuMode.Bounty, assets.FullName);
        using var snow = new BattleNinjutsu(NinjutsuMode.WarmSnow, assets.FullName);
        var point = snow.ReadPrimary(rgba, includePortrait: false);
        Assert.Equal(ready, point.HasValue);
        Assert.Equal(point, bounty.ReadPrimary(rgba, includePortrait: false));
        if (ready) Assert.Equal(point, abyss.ReadPrimary(rgba));
        if (point is { } cast)
        {
            Assert.InRange(cast.X, 70, 90);
            Assert.InRange(cast.Y, 320, 350);
        }
    }

    [Fact]
    public async Task SharedControllerCastsExpandedButtonFromItsOwnVisualState()
    {
        using var fresh = WarmSnowFrames.Read("owl-fresh");
        using var charging = WarmSnowFrames.Read("owl-charging");
        using var dark = WarmSnowFrames.Read("owl-casting");
        using var spent = WarmSnowFrames.Read("owl-spent");
        using var live = WarmSnowFrames.Read("owl-four-feathers");
        CalibrateExpandedButton(fresh);
        using var reader = new BattleNinjutsuReader(assets.FullName);
        using var battle = new BattleNinjutsu(NinjutsuMode.Bounty);
        using var noFeathers = live.Clone();
        using (var outsideButton = new Mat(noFeathers, new Rect(155, 250, 60, 195)))
            outsideButton.SetTo(Scalar.Black);
        Assert.Equal((new ScreenPoint(82, 338), (ScreenPoint?)null), reader.ReadButtons(fresh, true, true));
        // Replay the same verified primary with the treasure's starting arc.
        // The expanded button has no instruction-hand reader in these modes.
        foreach (var (end, width) in new[] { (180, 5), (180, 11), (360, 11) })
        {
            using var mixed = fresh.Clone();
            Cv2.Ellipse(mixed, new Point(82, 338), new Size(64, 64), 0, 0, end, new Scalar(255, 195, 65, 255), width);
            Assert.Equal((new ScreenPoint(82, 338), (ScreenPoint?)null), reader.ReadButtons(mixed, true, true));
        }
        Assert.Equal((null, null), reader.ReadButtons(charging, true, true));
        Assert.Equal((null, null), reader.ReadButtons(dark, true, true));
        Assert.Equal((null, null), reader.ReadButtons(spent, true, true));
        Assert.Equal(((ScreenPoint?)null, new ScreenPoint(82, 338)), reader.ReadButtons(live, true, true));
        Assert.Equal(reader.ReadButtons(live, true, true), reader.ReadButtons(noFeathers, true, true));

        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        Apply(1, fresh);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref device.UpCount) == 1, 1000));
        Apply(2, dark);
        Apply(3, noFeathers);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref device.UpCount) == 2, 1000));
        Apply(4, spent);
        Assert.Equal(2, device.Presses.Count);

        void Apply(int sequence, Mat frame)
        {
            Assert.True(touch.TryStamp(sequence, out var stamp));
            var skill = reader.ReadButtons(frame, true, true);
            battle.Update(new GameScreen(stamp, GameScene.Battle), touch, skill.Ready, skill.FollowUp, frame);
        }
    }

    private void CalibrateExpandedButton(Mat fresh)
    {
        SyntheticNinjutsuIcons.Write(assets);
        WarmSnowFrames.SaveTemplate(assets.FullName, "ninjutsu-owl-expanded", fresh, new(57, 313, 50, 50));
    }
}
