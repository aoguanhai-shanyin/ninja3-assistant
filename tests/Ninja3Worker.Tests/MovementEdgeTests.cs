using Xunit;

namespace Ninja3Worker;

public sealed class MovementEdgeTests
{
    [Theory]
    [InlineData(false, 2)]
    [InlineData(false, 3)]
    [InlineData(true, 2)]
    [InlineData(true, 3)]
    public async Task AReplacementDuringEitherJumpStillProducesTwoNewPresses(bool leavingRide, int changeOn)
    {
        var device = new Probe(changeOn);
        using var touch = new TouchLoop(device);
        await touch.Initialized.WaitAsync(TimeSpan.FromSeconds(3));
        var movement = new BattleMovement();
        device.Replace = () => touch.TryStamp(2, out var next) &&
            (leavingRide ? movement.RaceSkate(next, touch) : movement.RaceJumpPair(next, touch));
        Assert.True(touch.TryStamp(1, out var first));
        Assert.True(leavingRide ? movement.RaceJumps(first, touch) : movement.RaceSkate(first, touch));
        Assert.True(await device.Accepted.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        string edges = await device.Edges.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("DUDUDU", edges);
    }

    private sealed class Probe(int changeOn) : ITouchDevice
    {
        public Func<bool> Replace = null!;
        public readonly TaskCompletionSource<bool> Accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<string> Edges = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int jumps;
        private string edges = "";

        public bool TryDown(int finger, int x, int y, long deadline, out long started)
        {
            started = Qpc.Now;
            if (started > deadline) return false;
            if (finger != 2) return true;
            if (++jumps >= changeOn) edges += "D";
            // Submit while this exact contact is held, without timing a sleep
            // against the touch thread. Jump 2 is at 160 ms, jump 3 at 480 ms.
            if (jumps == changeOn) Accepted.TrySetResult(Replace());
            return true;
        }

        public void Up(int finger)
        {
            if (finger != 2 || jumps < changeOn) return;
            edges += "U";
            if (jumps == changeOn + 2) Edges.TrySetResult(edges);
        }
    }
}
