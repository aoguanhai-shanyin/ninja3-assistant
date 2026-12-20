using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceSpectatorTests
{
    [Fact]
    public void SpectateLobbyHasNoGenericContinueTarget()
    {
        var ranking = new WeekendScreen(default, WeekendPhase.Ranking, default!);
        Assert.Null(ranking.ContinueAfterRace);
    }

    [Theory]
    [InlineData("bamboo")]
    [InlineData("cave")]
    [InlineData("last")]
    public void OnlyBackCanLeaveAnEliminationBoard(string name)
    {
        using var frame = Read(name);
        var summary = new WeekendScreen(default, WeekendPhase.Summary, default!);
        Assert.True(RaceSpectator.HasSummaryBack(frame));
        Assert.Equal(new ScreenPoint(640, 667), summary.ContinueAfterRace);
        Cv2.Rectangle(frame, new Rect(0, 200, 1280, 400), Scalar.All(128), -1);
        Assert.True(RaceSpectator.HasSummaryBack(frame));
    }

    [Theory]
    [InlineData("racing")]
    [InlineData("podium")]
    [InlineData("lobby")]
    [InlineData("opening")]
    public void OtherPagesAndAnUnsettledBoardCannotAuthorizeBack(string name)
    {
        using var frame = Read(name);
        Assert.False(RaceSpectator.HasSummaryBack(frame));
    }

    [Theory]
    [InlineData(146)]
    [InlineData(160)]
    [InlineData(665)]
    public void MissingAnchorsDoNotAllowAPress(int y)
    {
        using var frame = Read("last");
        Cv2.Rectangle(frame, new Rect(0, y, 1280, 1), Scalar.Black, -1);
        Assert.False(RaceSpectator.HasSummaryBack(frame));
    }

    [Fact]
    public void AnActiveLocalRunnerCannotSwitchViews()
    {
        using var frame = Read("bamboo");
        Cv2.Rectangle(frame, new Rect(624, 65, 294, 1), new Scalar(236, 129, 33, 255), -1);
        Assert.False(RaceSpectator.HasSummaryBack(frame));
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
