using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WarmSnowSharedNinjutsuTests
{
    [Theory]
    [InlineData("tests/fixtures/evidence/2026-12-03/185-ninjutsu/blood-ready.png", true)]
    [InlineData("tests/fixtures/evidence/2026-12-03/185-ninjutsu/blood-relay-ready.jpg", true)]
    [InlineData("build/snow-dual-20261213/185-snow-v3-083150/opening-frames/0050.jpg", false)]
    [InlineData("build/snow-dual-20261213/185-snow-v3-083150/opening-frames/0150.jpg", false)]
    [InlineData("build/snow-dual-20261213/185-snow-v3-083150/opening-frames/0210.jpg", false)]
    public void SharedGaugeDistinguishesBloodShadowReadyFromSnowPartialOrPinkRing(string fixture, bool ready)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "worker", "Ninja3Worker.csproj")))
            root = root.Parent ?? throw new DirectoryNotFoundException();
        string path = Path.Combine(root.FullName, fixture);
        if (!File.Exists(path)) return;
        using var bgr = Cv2.ImRead(path);
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var abyss = new BattleNinjutsu(NinjutsuMode.Abyss, Path.Combine(root.FullName, "assets"));
        using var bounty = new BattleNinjutsu(NinjutsuMode.Bounty, Path.Combine(root.FullName, "assets"));
        using var snow = new BattleNinjutsu(NinjutsuMode.WarmSnow, Path.Combine(root.FullName, "assets"));
        var point = snow.ReadPrimary(rgba, includePortrait: false, requireGold: true);
        Assert.Equal(ready, point.HasValue);
        Assert.Equal(point, bounty.ReadPrimary(rgba, includePortrait: false, requireGold: true));
        if (ready) Assert.Equal(point, abyss.ReadPrimary(rgba));
        if (point is { } cast)
        {
            Assert.InRange(cast.X, 70, 90);
            Assert.InRange(cast.Y, 320, 350);
        }
    }

    [Fact]
    public async Task RelocatedOwlDoesNotWaitForHandAndRearmerIgnoresFlickerDuringCast()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "worker", "Ninja3Worker.csproj")))
            root = root.Parent ?? throw new DirectoryNotFoundException();
        var evidence = Path.Combine(root.FullName, "tests/fixtures/evidence/2026-12-13/snow-owl-hud");
        if (!Directory.Exists(evidence)) return;
        using var reader = new BattleNinjutsuReader(Path.Combine(root.FullName, "assets"), expandedReadyPrompt: true);
        using var battle = new BattleNinjutsu(NinjutsuMode.WarmSnow);
        using var charging = Read("charging");
        using var fresh = Read("fresh");
        using var delayed = Read("delayed");
        using var casting = Read("casting");
        using var spent = Read("spent");
        Assert.Null(reader.ReadExpandedOwl(charging));
        Assert.True(reader.OwlHasReturnedToCorner(charging));
        Assert.Null(reader.ReadExpandedOwl(spent));
        Assert.Null(reader.ReadButtons(fresh, false, allowWhiteCharge: true).Ready);
        Assert.Equal(new ScreenPoint(82, 338), reader.ReadExpandedOwl(fresh));
        Assert.Equal(new ScreenPoint(82, 338), reader.ReadExpandedOwl(delayed));
        Assert.False(reader.OwlHasReturnedToCorner(casting));
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        Apply(1, fresh);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref device.UpCount) >= 1, 1000));
        await Task.Delay(1000);
        Apply(2, casting); // A single sampled cinematic frame is not a recharge.
        await Task.Delay(1000);
        Apply(3, delayed);
        Assert.Single(device.Presses);
        await Task.Delay(1000);
        Apply(4, charging); // One sampled return to the corner is enough.
        await Task.Delay(1000);
        Apply(5, fresh);
        Assert.True(SpinWait.SpinUntil(() => device.Presses.Count == 2, 1000));

        Mat Read(string name)
        {
            using var part = Cv2.ImRead(Path.Combine(evidence, name + ".png"));
            Assert.False(part.Empty());
            var full = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
            using var hud = new Mat(full, new Rect(0, 0, part.Width, part.Height));
            Cv2.CvtColor(part, hud, ColorConversionCodes.BGR2RGBA);
            return full;
        }

        void Apply(int seq, Mat frame)
        {
            Assert.True(touch.TryStamp(seq, out var stamp));
            battle.UpdateExpandedOwl(new GameScreen(stamp, GameScene.Battle), touch,
                reader.ReadExpandedOwl(frame), reader.OwlHasReturnedToCorner(frame));
        }
    }
}
