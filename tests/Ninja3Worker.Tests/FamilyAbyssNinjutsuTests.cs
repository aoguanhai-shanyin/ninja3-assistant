using System.Diagnostics;
using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class FamilyAbyssNinjutsuTests : IDisposable
{
    private static readonly ScreenPoint Ultimate = new(64, 68);
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("abyss-ninjutsu-");
    private readonly Dictionary<string, Mat> icons = [];
    private readonly MockTouch device = new() { ExpireOnce = [] };
    private readonly TouchLoop touch;
    private readonly Mat frame = new(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, Scalar.All(20));
    private readonly BloodShadowLayout layout = new();
    private readonly CharacterNinjutsu policy;
    private long sequence;

    public FamilyAbyssNinjutsuTests()
    {
        var assets = directory.CreateSubdirectory(Path.Combine("abyss", "ninjutsu"));
        var random = new Random(7541);
        foreach (string name in new[] { "weili", "hayabusa", "pepper", "blood",
                     "weili-sword", "pepper-upper", "blood-first", "blood-second" })
        {
            var data = new byte[32 * 32];
            random.NextBytes(data);
            using var gray = Mat.FromPixelData(32, 32, MatType.CV_8UC1, data);
            Assert.True(Cv2.ImWrite(Path.Combine(assets.FullName, name + ".png"), gray));
            icons.Add(name, gray.CvtColor(ColorConversionCodes.GRAY2RGBA));
        }
        DrawGoldArc();
        touch = new(device);
        policy = new(directory.FullName, layout);
    }

    [Fact]
    public async Task UnknownPrimaryUsesExistingPolicyAndNeverStartsACharacterFollowUp()
    {
        await touch.Initialized;
        Draw("weili-sword", new(640, 360));
        Assert.False(Update(Ultimate));
        Assert.False(Update(null));
        Assert.Empty(device.Presses);
    }

    [Fact]
    public async Task BountyKeepsItsQuotaDelayAndRearmsAfterTheReadyIconDisappears()
    {
        await touch.Initialized;
        using var shared = new BattleNinjutsu(NinjutsuMode.Bounty, directory.FullName);
        Feed(Ultimate, ago: 9950, capped: true);
        Feed(Ultimate, ago: 15, capped: true);
        await Task.Delay(60);
        Assert.Empty(device.Presses);
        Feed(Ultimate, capped: true);
        await Observe(150, Ultimate, point => Feed(point, capped: true));
        Assert.Equal(Ultimate, Assert.Single(device.Presses));
        Feed(null);
        Feed(null);
        await Observe(150, Ultimate, point => Feed(point));
        Assert.Equal(new[] { Ultimate, Ultimate }, device.Presses.ToArray());

        void Feed(ScreenPoint? ready, int ago = 0, bool capped = false)
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            stamp = stamp with { CapturedAt = stamp.CapturedAt - Qpc.Milliseconds(ago) };
            shared.Update(new(stamp, GameScene.Battle), touch, ready, null, frame, rewardQuotaExhausted: capped);
        }
    }

    [Theory]
    [InlineData("hayabusa")]
    [InlineData("weili")]
    [InlineData("pepper")]
    [InlineData("blood")]
    public async Task ARecognizedPrimaryCanStartWithNoTreasureGold(string name)
    {
        await touch.Initialized;
        Cv2.Circle(frame, new Point(Ultimate.X, Ultimate.Y), 50, Scalar.All(255), 5);
        Draw(name, Ultimate);
        Assert.Equal(Ultimate, NinjutsuGauge.FindFull(frame));
        await Until(() => device.DownCount == 1, Ultimate);
        Assert.Equal(Ultimate, Assert.Single(device.Presses));
    }

    [Fact]
    public async Task HayabusaCastsOnceEvenWhenItsReadyIconStaysOnScreen()
    {
        await touch.Initialized;
        Draw("hayabusa", Ultimate);
        device.ExpireOnce!.Add(Ultimate);
        await Until(() => device.DownCount > 0, Ultimate);
        await ObserveFor(650);
        var center = new Point(Ultimate.X, Ultimate.Y);
        Cv2.Circle(frame, center, 50, Scalar.All(255), 3);
        await ObserveFor(200, Ultimate);
        Assert.Equal(new[] { Ultimate }, device.Presses.ToArray());
        DrawGoldArc();
        await Until(() => device.DownCount == 2, Ultimate);
    }

    [Fact]
    public async Task WeiliOnlyRepeatsTheMiddleSwordWhileItIsVisibleAfterTheUltimate()
    {
        await touch.Initialized;
        var sword = new ScreenPoint(640, 360);
        Draw("blood-first", new(510, 360));
        Draw("weili-sword", sword);
        Draw("blood-second", new(770, 360));
        Update(null);
        Assert.Empty(device.Presses);
        Draw("weili", Ultimate);
        await Until(() => device.DownCount == 1, Ultimate);
        await Until(() => device.DownCount >= 3);
        Draw("pepper-upper", sword);
        int before = device.DownCount;
        await ObserveFor(450);
        Assert.Equal(before, device.DownCount);
        Draw("weili-sword", sword);
        await Until(() => device.DownCount > before);
        Assert.Equal(Ultimate, device.Presses.First());
        Assert.All(device.Presses.Skip(1), p => Assert.Equal(sword, p));
    }

    [Theory]
    [InlineData("Abyss")]
    [InlineData("Bounty")]
    [InlineData("Oni")]
    [InlineData("Brawl")]
    [InlineData("Race")]
    public async Task PepperConfirmsTwoUpperChoicesThenFinishesAtThePrimaryIconOnce(string mode)
    {
        await touch.Initialized;
        using var shared = new BattleNinjutsu(Enum.Parse<NinjutsuMode>(mode), directory.FullName, layout);
        Draw("pepper", Ultimate);
        if (mode == "Brawl") Draw("pepper", new(64, 220)); // Adjacent style-switch artwork is never the finisher.
        await Until(() => device.DownCount == 1, Ultimate);
        var upper = new ScreenPoint(170, 254);
        Draw("pepper-upper", upper);
        device.ExpireOnce!.Add(upper);
        await Until(() => device.DownCount == 2);
        await ObserveFor(400);
        Assert.Equal(2, device.DownCount);
        using (var cooling = new Mat(frame, new Rect(upper.X - 16, upper.Y - 16, 32, 32)))
            cooling.ConvertTo(cooling, cooling.Type(), .45);
        await ObserveFor(300);
        Draw("pepper-upper", upper);
        await Until(() => device.DownCount >= 3);
        await ObserveFor(250);
        Assert.Equal(new[] { Ultimate, upper, upper }, device.Presses.ToArray());

        using (var cooling = new Mat(frame, new Rect(upper.X - 16, upper.Y - 16, 32, 32)))
            cooling.ConvertTo(cooling, cooling.Type(), .45);
        if (mode == "Brawl")
        {
            using var original = new Mat(frame, new Rect(Ultimate.X - 16, Ultimate.Y - 16, 32, 32));
            original.SetTo(Scalar.All(20));
            await ObserveFor(270);
            Assert.Equal(3, device.DownCount);
            Draw("pepper", Ultimate);
        }
        device.ExpireOnce!.Add(Ultimate);
        await Until(() => device.DownCount == 4);
        await ObserveFor(550);
        Assert.Equal(new[] { Ultimate, upper, upper, Ultimate }, device.Presses.ToArray());

        void Feed(ScreenPoint? ready)
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            shared.Update(new(stamp, GameScene.Battle), touch, ready, null, frame);
        }

        Task Until(Func<bool> condition, ScreenPoint? ready = null) => WaitFor(condition, ready, Feed);
        Task ObserveFor(int ms, ScreenPoint? ready = null) => Observe(ms, ready, Feed);
    }

    [Fact]
    public async Task BloodNeedsBothBranchesAndAlternatesConfirmedTouchesAtTheDiscoveredCenters()
    {
        await touch.Initialized;
        var first = new ScreenPoint(330, 370);
        var second = new ScreenPoint(948, 314);
        var previous = (First: new ScreenPoint(355, 540), Second: new ScreenPoint(939, 465));
        layout.Remember(previous.First, previous.Second);
        Draw("blood", Ultimate);
        await Until(() => device.DownCount == 1, Ultimate);
        Draw("blood-first", first);
        await ObserveFor(350);
        Assert.Equal(previous, Assert.Single(layout.Known));
        Assert.Equal(new[] { Ultimate }, device.Presses.ToArray());

        Draw("blood-second", second);
        device.ExpireOnce!.Add(second);
        await Until(() => device.DownCount >= 5);
        Assert.Contains((first, second), layout.Known);
        Assert.Equal(new[] { Ultimate, first, second, first, second }, device.Presses.Take(5).ToArray());

        policy.Reset();
        frame.SetTo(Scalar.All(20));
        DrawGoldArc();
        Draw("hayabusa", Ultimate);
        Draw("blood-first", first);
        Draw("blood-second", second);
        int afterRelay = device.DownCount;
        await Until(() => device.DownCount > afterRelay, Ultimate);
        await ObserveFor(500);
        Assert.Equal(new[] { Ultimate }, device.Presses.Skip(afterRelay).ToArray());
        Assert.Contains((first, second), layout.Known);
    }

    [Fact]
    public async Task BloodPrefersItsValidatedStoredPairWhenTheSameArtworkAlsoAppearsElsewhere()
    {
        await touch.Initialized;
        var first = new ScreenPoint(770, 393);
        var second = new ScreenPoint(839, 312);
        layout.Remember(first, second);
        Draw("blood", Ultimate);
        await Until(() => device.DownCount == 1, Ultimate);
        Draw("blood-first", new(310, 230));
        Draw("blood-second", new(407, 241));
        Draw("blood-first", first);
        Draw("blood-second", second);

        await Until(() => device.DownCount >= 3);
        Assert.Equal(new[] { Ultimate, first, second }, device.Presses.Take(3).ToArray());
        Assert.Equal((first, second), Assert.Single(layout.Known));
    }

    private void DrawGoldArc() => Cv2.Ellipse(frame, new Point(Ultimate.X, Ultimate.Y),
        new Size(50, 50), 0, 30, 120, new Scalar(255, 195, 65, 255), 3);

    private void Draw(string icon, ScreenPoint point)
    {
        var source = icons[icon];
        using var dest = new Mat(frame, new Rect(point.X - source.Width / 2, point.Y - source.Height / 2,
            source.Width, source.Height));
        source.CopyTo(dest);
    }

    private bool Update(ScreenPoint? ready)
    {
        Assert.True(touch.TryStamp(++sequence, out var stamp));
        return policy.Update(new(stamp, GameScene.Battle), frame, touch, ready);
    }

    private Task ObserveFor(int milliseconds, ScreenPoint? ready = null) =>
        Observe(milliseconds, ready, point => Update(point));

    private static async Task Observe(int milliseconds, ScreenPoint? ready, Action<ScreenPoint?> update)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            update(ready);
            await Task.Delay(25);
        } while (timer.ElapsedMilliseconds < milliseconds);
    }

    private Task Until(Func<bool> condition, ScreenPoint? ready = null) =>
        WaitFor(condition, ready, point => Update(point));

    private async Task WaitFor(Func<bool> condition, ScreenPoint? ready, Action<ScreenPoint?> update)
    {
        var timer = Stopwatch.StartNew();
        while (!condition() && timer.ElapsedMilliseconds < 3000)
        {
            update(ready);
            await Task.Delay(25);
        }
        Assert.True(condition(), "Expected input missing. Actual: " + string.Join(", ", device.Presses));
    }

    public void Dispose()
    {
        touch.Dispose();
        policy.Dispose();
        frame.Dispose();
        foreach (var icon in icons.Values) icon.Dispose();
        directory.Delete(recursive: true);
    }
}
