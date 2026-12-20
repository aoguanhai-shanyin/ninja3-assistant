using System.Collections.Concurrent;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceMovementTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecoveryInTheSamePhaseCannotReuseAnOldPlan(bool pause)
    {
        var device = new Probe();
        using var touch = new TouchLoop(device);
        await touch.Initialized.WaitAsync(TimeSpan.FromSeconds(3));
        var movement = new BattleMovement();
        Assert.True(touch.TryStamp(1, out var initial));
        Assert.True(movement.RaceSkate(initial, touch));
        if (pause)
        {
            await touch.Pause().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(touch.Resume());
        }
        else Assert.True(touch.ChangeScene(initial));
        long offered = Count(touch, "offered");
        Assert.True(touch.TryStamp(2, out var resumed));
        Assert.NotEqual(initial.Generation, resumed.Generation);
        Assert.True(movement.RaceSkate(resumed, touch));
        Assert.True(Count(touch, "offered") > offered);
        Assert.Equal(0, Count(touch, "rejected"));
        await device.JumpedAfter(resumed.CapturedAt);
    }

    [Fact]
    public async Task AConfirmedClearFrameCanReplaceTheJumpOnlyPlanImmediately()
    {
        var device = new Probe();
        using var touch = new TouchLoop(device);
        await touch.Initialized.WaitAsync(TimeSpan.FromSeconds(3));
        var movement = new BattleMovement();
        Assert.True(touch.TryStamp(1, out var race));
        Assert.True(movement.RaceSkate(race, touch));
        Assert.True(touch.TryStamp(2, out var ride));
        long initial = Count(touch, "offered");
        Assert.True(movement.RaceJumps(ride, touch));
        Assert.Equal(initial, Count(touch, "offered"));
        await Task.Delay(375);
        Assert.DoesNotContain(device.Presses, pair => pair.Finger == 1);
        Assert.True(touch.TryStamp(3, out var clear));
        Assert.True(movement.RaceSkate(clear, touch));
        Assert.Equal(0, Count(touch, "rejected"));
        await device.JumpedAfter(clear.CapturedAt);
        await Task.Delay(405);
        Assert.Contains(device.Presses, pair => pair.Finger == 1 && pair.At >= clear.CapturedAt);
    }

    [Fact]
    public async Task JumpOnlyNeverQueuesADownEvenOnRenewalAndCannotUndoAStop()
    {
        var device = new Probe();
        using var touch = new TouchLoop(device);
        await touch.Initialized.WaitAsync(TimeSpan.FromSeconds(3));
        var movement = new BattleMovement();
        Assert.True(touch.TryStamp(1, out var first));
        Assert.True(movement.RaceJumps(first, touch));
        Assert.InRange(Count(touch, "offered"), 10L, 12L);
        await device.JumpedAfter(first.CapturedAt);
        await Task.Delay(405);
        Assert.DoesNotContain(device.Presses, pair => pair.Finger == 1);
        Assert.True(touch.TryStamp(2, out var stop));
        movement.Stop(stop, touch);
        Assert.False(movement.RaceJumps(first, touch));
        Assert.False(movement.RaceSkate(stop, touch));
        Assert.True(touch.TryStamp(3, out var next));
        Assert.True(movement.RaceJumps(next, touch));
        await device.JumpedAfter(next.CapturedAt);
        Assert.DoesNotContain(device.Presses, pair => pair.Finger == 1);
    }

    [Fact]
    public async Task ABladeRowReplacesANormalCycleWithExactlyTwoJumpsAndNoRenewal()
    {
        var device = new Probe();
        using var touch = new TouchLoop(device);
        await touch.Initialized.WaitAsync(TimeSpan.FromSeconds(3));
        var movement = new BattleMovement();
        Assert.True(touch.TryStamp(1, out var first));
        Assert.True(movement.RaceSkate(first, touch));
        await device.JumpedAfter(first.CapturedAt);
        await Task.Delay(73);
        Assert.True(touch.TryStamp(2, out var row));
        long offered = Count(touch, "offered");
        Assert.True(movement.RaceJumpPair(row, touch));
        Assert.Equal(offered + 2, Count(touch, "offered"));
        Assert.Equal(0, Count(touch, "rejected"));
        await Task.Delay(645);
        var presses = device.Presses.Where(p => p.At >= row.CapturedAt).ToArray();
        Assert.Equal(2, presses.Length);
        Assert.All(presses, press => Assert.Equal(2, press.Finger));
        Assert.True(touch.TryStamp(3, out var flat));
        Assert.True(movement.RaceSkate(flat, touch));
        await Task.Delay(420);
        Assert.Contains(device.Presses, p => p.Finger == 1 && p.At >= flat.CapturedAt);
    }

    [Fact]
    public async Task ASlideAndAGroundRowCanReplaceEachOtherOnTheFirstVisibleFrame()
    {
        var device = new Probe();
        using var touch = new TouchLoop(device);
        await touch.Initialized.WaitAsync(TimeSpan.FromSeconds(3));
        var movement = new BattleMovement();
        Assert.True(touch.TryStamp(1, out var high));
        Assert.True(movement.GroundSkate(high, touch, stayLow: true));
        await Task.Delay(150);
        Assert.Contains(device.Presses, p => p.Finger == 1);
        Assert.True(touch.TryStamp(2, out var low));
        Assert.True(movement.RaceJumps(low, touch));
        await device.JumpedAfter(low.CapturedAt);
        long firstJump = device.Presses.First(p => p.Finger == 2).At;
        await Task.Delay(200);
        Assert.DoesNotContain(device.Presses, p => p.At > firstJump && p.Finger == 1);
        Assert.True(touch.TryStamp(3, out var next));
        Assert.True(movement.GroundSkate(next, touch, stayLow: true));
        await Task.Delay(375);
        Assert.Contains(device.Presses, p => p.At >= next.CapturedAt && p.Finger == 1);
        Assert.DoesNotContain(device.Presses, p => p.At >= next.CapturedAt && p.Finger == 2);
        Assert.Equal(0, Count(touch, "rejected"));
    }

    [Fact]
    public async Task LowerLaneReplacesQueuedJumpsAndAnOpenDeckRestoresThem()
    {
        var device = new Probe();
        using var touch = new TouchLoop(device);
        await touch.Initialized.WaitAsync(TimeSpan.FromSeconds(3));
        var movement = new BattleMovement();
        Assert.True(touch.TryStamp(1, out var first));
        Assert.True(movement.RaceSkate(first, touch));
        await device.JumpedAfter(first.CapturedAt);

        Assert.True(touch.TryStamp(2, out var lower));
        Assert.True(movement.GroundSkate(lower, touch, stayLow: true));
        await Task.Delay(365);
        Assert.Contains(device.Presses, p => p.At >= lower.CapturedAt && p.Finger == 1);
        Assert.DoesNotContain(device.Presses, p => p.At >= lower.CapturedAt && p.Finger == 2);

        Assert.True(touch.TryStamp(3, out var exit));
        movement.Stop(exit, touch);
        Assert.True(touch.TryStamp(4, out var clear));
        Assert.True(movement.RaceSkate(clear, touch));
        await device.JumpedAfter(clear.CapturedAt);
        Assert.Equal(0, Count(touch, "rejected"));
    }

    private static long Count(TouchLoop touch, string name) =>
        ProtocolJson.ToElement(touch.Metrics()).GetProperty(name).GetInt64();

    private sealed class Probe : ITouchDevice
    {
        public readonly ConcurrentQueue<(int Finger, long At)> Presses = new();

        public bool TryDown(int finger, int x, int y, long deadline, out long started)
        {
            started = Qpc.Now;
            if (started > deadline) return false;
            Presses.Enqueue((finger, started));
            return true;
        }

        public void Up(int finger) { }

        public async Task JumpedAfter(long at)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            while (!Presses.Any(press => press.Finger == 2 && press.At >= at))
                await Task.Delay(10, timeout.Token);
        }
    }
}
