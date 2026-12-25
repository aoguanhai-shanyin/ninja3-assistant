using Xunit;

namespace Ninja3Worker;

public sealed class TeamBoardJoinTests
{
    private static readonly ScreenPoint Refresh = new(1146, 171);
    private static readonly ScreenPoint Sliding = new(382, 307);
    private static readonly ScreenPoint Settled = new(401, 307);
    private static readonly ScreenPoint Other = new(771, 307);

    [Fact]
    public async Task FirstFreshFrameCanJoinEvenWithALongRepeatInterval()
    {
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        var board = new TeamBoardJoin(900);
        var before = Frame(touch, 1);
        long start = Qpc.Now;
        Assert.Equal(BoardAction.Refresh, board.Update(before, touch, start, null, Refresh, JoinFeedback.None));
        await Released(device, 1);
        Assert.Equal(BoardAction.Waiting, board.Update(before, touch, start, Sliding, Refresh, JoinFeedback.None));
        Assert.Equal(BoardAction.Join, board.Update(Frame(touch, 2), touch, start + Qpc.Milliseconds(17),
            Sliding, Refresh, JoinFeedback.None));
        await Released(device, 2);
        Assert.True(board.JoinPressed);
        Assert.Equal(BoardAction.Waiting, board.Update(Frame(touch, 3), touch, start + Qpc.Milliseconds(34),
            Settled, Refresh, JoinFeedback.None));
        Assert.Equal(BoardAction.Waiting, board.Update(Frame(touch, 4), touch, start + Qpc.Milliseconds(1200),
            Other, Refresh, JoinFeedback.None));
        Assert.Equal(BoardAction.Join, board.Update(Frame(touch, 5), touch, start + Qpc.Milliseconds(1300),
            Settled, Refresh, JoinFeedback.None));
        await Released(device, 3);
        Assert.Equal([Refresh, Sliding, Settled], device.Presses.ToArray());
    }

    [Fact]
    public async Task FullRoomKeepsPressingTheSameCardPastRefreshUntilAnotherNotice()
    {
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        var board = new TeamBoardJoin(30);
        long start = Qpc.Now;
        long sequence = 0;
        BoardAction Update(int ms, ScreenPoint? button, JoinFeedback feedback) =>
            board.Update(Frame(touch, ++sequence), touch, start + Qpc.Milliseconds(ms), button, Refresh, feedback);

        Assert.Equal(BoardAction.Join, Update(0, Sliding, JoinFeedback.None));
        await Released(device, 1);
        Assert.Equal(BoardAction.Join, Update(100, Settled, JoinFeedback.RoomFull));
        await Released(device, 2);
        Assert.True(board.JoinPressed);
        Assert.Equal(BoardAction.Join, Update(5100, Settled, JoinFeedback.RoomFull));
        await Released(device, 3);
        Assert.Equal(BoardAction.Waiting, Update(5200, null, JoinFeedback.RoomFull));
        Assert.Equal(BoardAction.Waiting, Update(5300, Other, JoinFeedback.None));
        Assert.Equal(BoardAction.Join, Update(5400, Settled, JoinFeedback.None));
        await Released(device, 4);
        Assert.Equal(BoardAction.Join, Update(10500, Settled, JoinFeedback.RoomFull));
        await Released(device, 5);
        Assert.Equal(BoardAction.Refresh, Update(10600, Settled, JoinFeedback.Unavailable));
        await Released(device, 6);
        Assert.False(board.Joining);
        Assert.Equal([Sliding, Settled, Settled, Settled, Settled, Refresh], device.Presses.ToArray());
    }

    [Fact]
    public async Task MissingCardEventuallyRefreshesWithoutPressingAnotherSlot()
    {
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        var board = new TeamBoardJoin(30);
        long start = Qpc.Now;
        Assert.Equal(BoardAction.Join, board.Update(Frame(touch, 1), touch, start, Settled, Refresh, JoinFeedback.None));
        await Released(device, 1);
        Assert.Equal(BoardAction.Waiting, board.Update(Frame(touch, 2), touch, start + Qpc.Milliseconds(100),
            null, Refresh, JoinFeedback.RoomFull));
        Assert.Equal(BoardAction.Refresh, board.Update(Frame(touch, 3), touch, start + Qpc.Milliseconds(5100),
            Other, Refresh, JoinFeedback.None));
        await Released(device, 2);
        Assert.Equal([Settled, Refresh], device.Presses.ToArray());
    }

    [Fact]
    public async Task FailureRefreshesOnceAndAnOldToastDoesNotBlockTheNextCard()
    {
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        var board = new TeamBoardJoin(30);
        Assert.Equal(BoardAction.Join, board.Update(Frame(touch, 1), touch, Qpc.Now, Settled, null, JoinFeedback.None));
        await Released(device, 1);
        Assert.Equal(BoardAction.Waiting, board.Update(Frame(touch, 2), touch, Qpc.Now, Settled, null, JoinFeedback.RoomFailed));
        Assert.False(board.Joining);
        Assert.Equal(BoardAction.Refresh, board.Update(Frame(touch, 3), touch, Qpc.Now, Settled, Refresh, JoinFeedback.None));
        await Released(device, 2);
        Assert.Equal(BoardAction.Waiting, board.Update(Frame(touch, 4), touch, Qpc.Now, null, null, JoinFeedback.Unavailable));
        Assert.Equal(BoardAction.Join, board.Update(Frame(touch, 5), touch, Qpc.Now, Other, null, JoinFeedback.None));
        await Released(device, 3);
        Assert.Equal([Settled, Refresh, Other], device.Presses.ToArray());
    }

    [Fact]
    public async Task SuccessFreezesTapsAndCanOnlyRestartWithARefresh()
    {
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        var board = new TeamBoardJoin(30);
        Assert.Equal(BoardAction.Join, board.Update(Frame(touch, 1), touch, Qpc.Now, Settled, Refresh, JoinFeedback.None));
        await Released(device, 1);
        long now = Qpc.Now;
        Assert.Equal(BoardAction.Waiting, board.Update(Frame(touch, 2), touch, now, Settled, Refresh, JoinFeedback.Joined));
        Assert.Equal(BoardAction.Waiting, board.Update(Frame(touch, 3), touch, now + Qpc.Milliseconds(800),
            Settled, Refresh, JoinFeedback.None));
        Assert.Equal(BoardAction.Refresh, board.Update(Frame(touch, 4), touch, now + Qpc.Milliseconds(5001),
            Settled, Refresh, JoinFeedback.None));
        await Released(device, 2);
        Assert.Equal([Settled, Refresh], device.Presses.ToArray());
        Assert.False(board.JoinPressed);
    }

    [Fact]
    public async Task UnconfirmedDownCannotProveRoomOwnership()
    {
        using var block = new ManualResetEventSlim();
        var device = new MockTouch { Block = block };
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        var board = new TeamBoardJoin(30);
        try
        {
            Assert.Equal(BoardAction.Join, board.Update(Frame(touch, 1), touch, Qpc.Now, Sliding, null, JoinFeedback.None));
            Assert.True(device.Entered.Wait(1000));
            Assert.False(board.JoinPressed);
            board.Reset();
        }
        finally { block.Set(); }
        await Released(device, 1);
        Assert.False(board.JoinPressed);
        Assert.False(board.Joining);
    }

    private static GameScreen Frame(TouchLoop touch, long sequence)
    {
        Assert.True(touch.TryStamp(sequence, out var stamp));
        return new(stamp, GameScene.BountyBoard);
    }

    private static async Task Released(MockTouch device, int count)
    {
        long deadline = Qpc.Now + Qpc.Milliseconds(1000);
        while (Volatile.Read(ref device.UpCount) < count && Qpc.Now < deadline) await Task.Delay(5);
        Assert.Equal(count, Volatile.Read(ref device.UpCount));
    }
}
