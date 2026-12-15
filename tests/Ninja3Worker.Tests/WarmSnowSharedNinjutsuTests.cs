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
    public async Task SharedControllerCastsExpandedButtonFromItsOwnVisualState()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "worker", "Ninja3Worker.csproj")))
            root = root.Parent ?? throw new DirectoryNotFoundException();
        var evidence = Path.Combine(root.FullName, "tests/fixtures/evidence/2026-12-13/snow-owl-hud");
        var livePath = Path.Combine(root.FullName,
            "tests/fixtures/evidence/2026-12-14/snow-owl-chain/four-feathers.png");
        if (!Directory.Exists(evidence) || !File.Exists(livePath)) return;
        using var reader = new BattleNinjutsuReader(Path.Combine(root.FullName, "assets"));
        using var battle = new BattleNinjutsu(NinjutsuMode.Bounty);
        using var fresh = Read(Path.Combine(evidence, "fresh.png"));
        using var charging = Read(Path.Combine(evidence, "charging.png"));
        using var dark = Read(Path.Combine(evidence, "casting.png"));
        using var spent = Read(Path.Combine(evidence, "spent.png"));
        using var live = Read(livePath);
        using var noFeathers = live.Clone();
        using (var outsideButton = new Mat(noFeathers, new Rect(155, 250, 60, 195)))
            outsideButton.SetTo(Scalar.Black);
        Assert.Equal((new ScreenPoint(82, 338), (ScreenPoint?)null), reader.ReadButtons(fresh, true, true));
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

        static Mat Read(string path)
        {
            using var part = Cv2.ImRead(path);
            Assert.False(part.Empty());
            var full = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
            using var hud = new Mat(full, new Rect(0, 0, part.Width, part.Height));
            Cv2.CvtColor(part, hud, ColorConversionCodes.BGR2RGBA);
            return full;
        }
    }
}
