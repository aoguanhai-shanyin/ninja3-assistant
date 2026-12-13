using OpenCvSharp;
using System.Collections.Concurrent;
using Xunit;

namespace Ninja3Worker;

public sealed class BloodShadowRelocationNinjutsuTests
{
    [Theory]
    [InlineData((int)NinjutsuMode.WarmSnow)]
    [InlineData((int)NinjutsuMode.Abyss)]
    [InlineData((int)NinjutsuMode.Bounty)]
    public async Task ActualRelocationDispatchesBeforeTheHintAndDoesNotDoubleCast(int mode)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "worker", "Ninja3Worker.csproj")))
            root = root.Parent ?? throw new DirectoryNotFoundException();
        var frames = Path.Combine(root.FullName, "build/snow-dual-20261213/185-snow-v6-085345/opening-frames");
        if (!File.Exists(Path.Combine(frames, "0205.jpg"))) return;
        using var corner = Read("0200");
        using var lower = Read("0205");
        using var ninja = new BattleNinjutsu((NinjutsuMode)mode, Path.Combine(root.FullName, "assets"));
        var device = new Device();
        using var touch = new TouchLoop(device);
        await touch.Initialized;

        // A static lower screenshot does not invent a previous upper-slot observation.
        Assert.Null(ninja.ReadPrimary(lower, includePortrait: false, requireGold: true));
        Assert.True(touch.TryStamp(1, out var upperFrame));
        ninja.ObserveCharacter(corner, upperFrame.CapturedAt);
        Assert.Null(ninja.ReadPrimary(corner, includePortrait: false, requireGold: true));
        Assert.True(touch.TryStamp(2, out var lowerFrame));
        var point = ninja.ReadPrimary(lower, includePortrait: false, requireGold: true);
        Assert.Equal(new ScreenPoint(82, 338), point);
        ninja.Update(new GameScreen(lowerFrame, GameScene.Battle), touch, point, null, lower);
        Assert.True(SpinWait.SpinUntil(() => device.Points.Count == 1, 1000));
        Assert.Equal((3, 82, 338), Assert.Single(device.Points));
        Assert.Null(ninja.ReadPrimary(lower, includePortrait: false, requireGold: true));

        var branchFixture = Path.Combine(root.FullName,
            "build/snow-dual-20261213/185-snow-v9-090037/cast-evidence/001377.jpg");
        if (File.Exists(branchFixture))
        {
            using var image = Cv2.ImRead(branchFixture);
            using var branch = image.CvtColor(ColorConversionCodes.BGR2RGBA);
            Assert.True(ninja.AwaitingVisibleBranch(Qpc.Now));
            await Task.Delay(185);
            Assert.True(touch.TryStamp(3, out var branchFrame));
            ninja.Update(new GameScreen(branchFrame, GameScene.Battle), touch, null, null, branch);
            Assert.True(SpinWait.SpinUntil(() => device.Points.Count == 2, 1000));
            Assert.Equal((3, 97, 534), device.Points.Last());
        }

        Mat Read(string id)
        {
            using var bgr = Cv2.ImRead(Path.Combine(frames, id + ".jpg"));
            return bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        }
    }

    private sealed class Device : ITouchDevice
    {
        internal readonly ConcurrentQueue<(int Finger, int X, int Y)> Points = new();
        public bool TryDown(int finger, int x, int y, long deadline, out long started)
        {
            started = Qpc.Now;
            Points.Enqueue((finger,x,y));
            return true;
        }
        public void Up(int finger) { }
    }
}
