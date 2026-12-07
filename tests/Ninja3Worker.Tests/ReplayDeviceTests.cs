using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

// This replay uses the real 15 ms touch dispatch window. Keep other test collections out of its timing.
[CollectionDefinition(nameof(ReplayDeviceTiming), DisableParallelization = true)]
public sealed class ReplayDeviceTiming;

[Collection(nameof(ReplayDeviceTiming))]
public sealed class ReplayDeviceTests
{
    [Fact]
    public async Task AbyssPreparationOpensRewardPanelThroughDevice()
    {
        using var preparation = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC3, Scalar.Black);
        using var rewards = preparation.Clone();
        var selectedDungeon = new Rect(180, 700, 35, 16);
        var gold = new Scalar(20, 160, 240); // BGR in the generated screenshots.
        foreach (var page in new[] { preparation, rewards })
            Cv2.Rectangle(page, selectedDungeon, gold, -1);
        Cv2.Rectangle(preparation, new Rect(130, 487, 1052, 4), gold, -1);
        Cv2.Rectangle(rewards, new Rect(511, 207, 59, 5), new Scalar(104, 73, 88), -1);
        foreach (int y in new[] { 363, 493 })
            Cv2.Rectangle(rewards, new Rect(511, y, 59, 5), new Scalar(199, 149, 165), -1);
        Cv2.Rectangle(rewards, new Rect(957, 180, 52, 39), Scalar.White, -1);

        var device = new ReplayDevice([new("preparation", 494, 441), new("rewards")],
            [SimulationReplay.ToCapture(preparation), SimulationReplay.ToCapture(rewards)]);
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        var pixels = new byte[FrameLoop.BufferSize];
        using var upright = new Mat();
        long sequence = 0;
        AbyssScreen ReadPage()
        {
            device.Capture(pixels);
            GameScreenReader.CopyUpright(pixels, upright);
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            return Assert.IsType<AbyssScreen>(AbyssVision.ReadMenu(stamp, upright));
        }

        var pageBefore = ReadPage();
        Assert.Equal(AbyssPhase.Preparation, pageBefore.Phase);
        var button = Assert.IsType<ScreenPoint>(pageBefore.OpenRewardPanel);
        Assert.True(pageBefore.Tap(button, touch));
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (device.Index == 0 && touch.Fault is null && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.Null(touch.Fault);
        var pageAfter = ReadPage();
        Assert.Equal(AbyssPhase.Rewards, pageAfter.Phase);
        Assert.Null(pageAfter.OpenRewardPanel);
    }

    [Fact]
    public void ExpiredOrUnexpectedPressKeepsOriginalFrame()
    {
        var device = new ReplayDevice([new("button", 30, 40), new("next")], [[1], [2]]);
        Assert.False(device.TryDown(3, 30, 40, Qpc.Now - 1, out _));
        Assert.Throws<InvalidOperationException>(() => device.TryDown(3, 90, 80, long.MaxValue, out _));
        device.Up(3);
        var pixels = new byte[1];
        device.Capture(pixels);
        Assert.Equal(1, pixels[0]);
    }

    [Fact]
    public void SwipeAdvancesOnlyOnReleaseAtExpectedEndpoint()
    {
        var device = new ReplayDevice([new("list", 200, 600, SwipeEnd: new(200, 200)), new("next")], [[1], [2]]);
        Assert.True(device.TryDown(1, 200, 600, long.MaxValue, out _));
        Assert.Throws<InvalidOperationException>(() => device.TryDown(2, 200, 600, long.MaxValue, out _));
        device.Up(2);
        Assert.Throws<InvalidOperationException>(() => device.Up(1));
        Assert.Equal(0, device.Index);
        Assert.True(device.TryDown(1, 200, 200, long.MaxValue, out _));
        device.Up(1);
        var pixels = new byte[1];
        device.Capture(pixels);
        Assert.Equal(2, pixels[0]);
        Assert.Throws<InvalidOperationException>(() => device.TryDown(1, 200, 200, long.MaxValue, out _));
    }
}
