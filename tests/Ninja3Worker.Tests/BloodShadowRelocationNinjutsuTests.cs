using System.Collections.Concurrent;
using Xunit;

namespace Ninja3Worker;

public sealed class BloodShadowRelocationNinjutsuTests : IDisposable
{
    private readonly DirectoryInfo assets = Directory.CreateTempSubdirectory("blood-shadow-");

    [Theory]
    [InlineData((int)NinjutsuMode.WarmSnow)]
    [InlineData((int)NinjutsuMode.Abyss)]
    [InlineData((int)NinjutsuMode.Bounty)]
    public async Task ActualRelocationDispatchesBeforeTheHintAndDoesNotDoubleCast(int mode)
    {
        using var corner = WarmSnowFrames.Read("blood-corner");
        using var lower = WarmSnowFrames.Read("blood-lower");
        using var branch = WarmSnowFrames.Read("blood-branch");
        // The later frame still shows the primary icon. Calibrate from it so both
        // earlier frames exercise the real multi-scale search without private assets.
        var icons = assets.CreateSubdirectory(Path.Combine("abyss", "ninjutsu"));
        Calibrate("blood", 82, 338);
        Calibrate("blood-first", 97, 534);
        Calibrate("blood-second", 1190, 533);
        var layout = new BloodShadowLayout();
        using var ninja = new BattleNinjutsu((NinjutsuMode)mode, assets.FullName, layout);
        var device = new Device();
        using var touch = new TouchLoop(device);
        await touch.Initialized;

        // A static lower screenshot does not invent a previous upper-slot observation.
        Assert.Null(ninja.ReadPrimary(lower, includePortrait: false));
        Assert.True(touch.TryStamp(1, out var upperFrame));
        ninja.ObserveCharacter(corner, upperFrame.CapturedAt);
        Assert.Null(ninja.ReadPrimary(corner, includePortrait: false));
        Assert.True(touch.TryStamp(2, out var lowerFrame));
        var point = ninja.ReadPrimary(lower, includePortrait: false);
        Assert.Equal(new ScreenPoint(82, 338), point);
        ninja.Update(new GameScreen(lowerFrame, GameScene.Battle), touch, point, null, lower);
        Assert.True(SpinWait.SpinUntil(() => device.Points.Count == 1, 1000));
        Assert.Equal((3, 82, 338), Assert.Single(device.Points));
        Assert.Null(ninja.ReadPrimary(lower, includePortrait: false));

        Assert.True(ninja.AwaitingVisibleBranch(Qpc.Now));
        Assert.Empty(layout.Known);
        await Task.Delay(185);
        Assert.True(touch.TryStamp(3, out var branchFrame));
        ninja.Update(new GameScreen(branchFrame, GameScene.Battle), touch, null, null, branch);
        Assert.True(SpinWait.SpinUntil(() => device.Points.Count == 2, 1000));
        Assert.Equal((3, 97, 534), device.Points.Last());
        Assert.Equal((new ScreenPoint(97, 534), new ScreenPoint(1190, 533)), Assert.Single(layout.Known));

        void Calibrate(string name, int x, int y) =>
            WarmSnowFrames.SaveTemplate(icons.FullName, name, branch, new(x - 20, y - 20, 40, 40));
    }

    public void Dispose() => assets.Delete(recursive: true);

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
