using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceSpectatorTests
{
    [Fact]
    public void WatchingSuppressesGameplayButLeavesResultsAndNavigationAlone()
    {
        foreach (var phase in new[] { WeekendPhase.Race, WeekendPhase.Respawn, WeekendPhase.Relay,
            WeekendPhase.Ready, WeekendPhase.Unknown })
            Assert.True(RaceSpectator.IsPlayback(phase));
        foreach (var phase in new[] { WeekendPhase.Finish, WeekendPhase.Result, WeekendPhase.ResultProfile,
            WeekendPhase.Lobby, WeekendPhase.Ranking, WeekendPhase.Summary })
            Assert.False(RaceSpectator.IsPlayback(phase));
    }

    [Theory]
    [InlineData("bamboo", 994, 576)]
    [InlineData("cave", 888, 500)]
    [InlineData("last", 1056, 576)]
    public void RightmostActivePlayButtonFollowsDistanceInsteadOfRowOrder(string name, int x, int y)
    {
        using var frame = Read(name);
        Assert.True(RaceSpectator.TryLeader(frame, out var point));
        Assert.Equal(new ScreenPoint(x, y), point);
    }

    [Theory]
    [InlineData("racing")]
    [InlineData("podium")]
    [InlineData("lobby")]
    [InlineData("opening")]
    public void OtherPagesAndAnUnsettledBoardCannotEnterSpectatorMode(string name)
    {
        using var frame = Read(name);
        Assert.False(RaceSpectator.TryLeader(frame, out var point));
        Assert.Equal(default(ScreenPoint), point);
    }

    [Fact]
    public void AllGreyCardsLeaveNoTarget()
    {
        using var frame = Read("last");
        using var grey = frame.SubMat(new Rect(0, 492, 1280, 17));
        using var last = frame.SubMat(new Rect(0, 568, 1280, 17));
        grey.CopyTo(last);
        Assert.False(RaceSpectator.TryLeader(frame, out _));
    }

    [Fact]
    public void AnActiveLocalRunnerCannotSwitchViews()
    {
        using var frame = Read("bamboo");
        Cv2.Rectangle(frame, new Rect(624, 65, 294, 1), new Scalar(236, 129, 33, 255), -1);
        Assert.False(RaceSpectator.TryLeader(frame, out _));
    }

    [Fact]
    public void MissingTheTriangleOrOrangeFlanksInvalidatesEvenTheFurthestButton()
    {
        using var frame = Read("cave");
        Cv2.Rectangle(frame, new Rect(880, 492, 24, 17), Scalar.All(255), -1);
        Assert.True(RaceSpectator.TryLeader(frame, out var point));
        Assert.Equal(new ScreenPoint(882, 576), point);
        Cv2.Rectangle(frame, new Rect(910, 576, 8, 1), Scalar.All(128), -1);
        Assert.True(RaceSpectator.TryLeader(frame, out point));
        Assert.Equal(new ScreenPoint(871, 424), point);
    }

    // Sparse board anchors and three scan lines per play button.
    // No player names or portraits are part of the fixture.
    private static Mat Read(string name)
    {
        var frame = TestFrames.Read("RaceSpectator", name, new Rect(0, 0, 1280, 19));
        var rows = frame.AsRows<Vec4b>();
        int source = 0;
        foreach (int y in new[] { 65, 146, 160, 265, 273, 281, 341, 349, 357,
            416, 424, 432, 492, 500, 508, 568, 576, 584, 665 })
            rows[source++].CopyTo(rows[y]);
        return frame;
    }
}
