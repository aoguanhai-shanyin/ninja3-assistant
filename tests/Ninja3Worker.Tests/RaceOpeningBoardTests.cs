using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceOpeningBoardTests
{
    [Theory]
    [InlineData(284)]
    [InlineData(310)]
    [InlineData(367)]
    [InlineData(397)]
    [InlineData(725)]
    [InlineData(735)]
    [InlineData(758)]
    [InlineData(843)]
    [InlineData(914)]
    public void TheLocalMarkerFollowsTheEntireCourse(int progress)
    {
        using var frame = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, Scalar.Black);
        var blue = new Scalar(47, 82, 163, 255);
        Cv2.Rectangle(frame, new Rect(progress - 21, 39, 42, 1), blue, -1);
        Assert.Equal(0, RaceSprings.ProgressX(frame));
        Cv2.Rectangle(frame, new Rect(progress - 4, 51, 9, 1), blue, -1);
        Assert.Equal(progress, RaceSprings.ProgressX(frame));
        Cv2.Rectangle(frame, new Rect(progress - 15, 51, 31, 1), blue, -1);
        Assert.Equal(0, RaceSprings.ProgressX(frame));
    }

    [Theory]
    [InlineData("120046-829", 285, true)]  // First platform, mid-flip
    [InlineData("122110-058", 285, true)]  // Feet on the first deck
    [InlineData("122118-560", 309, true)]  // Second platform, narrow silhouette
    [InlineData("115642-829", 284, false)] // Pickup arrow below a passing runner
    [InlineData("120048-329", 289, false)] // Release burst
    [InlineData("122121-562", 318, false)] // Empty board moving past the runner
    public void OpeningUsesTheVisibleRiderAndCurrentProgress(string name, int progress, bool expected)
    {
        // Preserve the mountain grid, the gold deck and all tip, rider, arrow
        // and release checks for every candidate. Progress is supplied separately.
        using var rgba = TestFrames.Read("RaceTerrain", $"board-{name}", new Rect(84, 0, 1008, 662));
        var board = new RaceBoard();
        long now = Qpc.Milliseconds(1000);
        Assert.Equal(expected, board.Active(rgba, progress, now));
        Assert.False(board.Active(rgba, 0, now + Qpc.Milliseconds(40)));
        Assert.False(board.Active(rgba, 281, now + Qpc.Milliseconds(80)));
        Assert.False(board.Active(rgba, 325, now + Qpc.Milliseconds(120)));
    }
}
