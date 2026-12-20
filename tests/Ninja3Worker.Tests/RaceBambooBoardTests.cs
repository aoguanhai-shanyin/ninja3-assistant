using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceBambooBoardTests
{
    [Theory]
    [InlineData("left", 771, true)]
    [InlineData("light", 760, true)]
    [InlineData("stand", 761, true)]
    [InlineData("turn", 777, true)]
    [InlineData("late", 782, true)]
    [InlineData("pickup", 769, false)]
    [InlineData("loose", 779, false)]
    [InlineData("released", 762, false)]
    [InlineData("far", 771, false)]
    public void ReuseTheBoardChecksAfterTheBambooSlope(string name, int progress, bool expected)
    {
        using var rgba = Read(name);
        var board = new RaceBoard();
        long now = Qpc.Milliseconds(1000);
        Assert.Equal(expected, board.Active(rgba, progress, now));
        Assert.False(board.Active(rgba, 0, now + Qpc.Milliseconds(50)));
        Assert.False(board.Active(rgba, 751, now + Qpc.Milliseconds(100)));
        Assert.False(board.Active(rgba, 786, now + Qpc.Milliseconds(150)));
        Assert.False(board.Active(rgba, 590, now + Qpc.Milliseconds(200)));
    }

    [Fact]
    public void AWhiteReleaseOrAnEmptyDeckEndsTheRide()
    {
        using var rider = Read("stand");
        using var released = Read("released");
        using var empty = Read("loose");
        var board = new RaceBoard();
        Assert.True(board.Active(rider, 761, Qpc.Milliseconds(1000)));
        Assert.False(board.Active(released, 762, Qpc.Milliseconds(1333)));
        Assert.False(board.Active(empty, 779, Qpc.Milliseconds(1500)));
    }

    private static Mat Read(string name) =>
        TestFrames.Read("RaceTerrain", $"board-bamboo-{name}", new Rect(84, 0, 1008, 662));
}
