using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceSeaBoardTests
{
    [Theory]
    [InlineData("approach", 409)]
    [InlineData("missed", 409)]
    [InlineData("close", 409)]
    public void DescendOnlyForAnApproachingMarkedBoard(string name, int progress)
    {
        using var frame = Read(name);
        var board = new RaceSeaBoard();
        Assert.Equal(SeaBoard.Pickup, board.Read(frame, progress, At(0)));
        Assert.Equal(SeaBoard.None, board.Read(frame, 0, At(10)));
        Assert.Equal(SeaBoard.None, board.Read(frame, 404, At(20)));
        Assert.Equal(SeaBoard.None, board.Read(frame, 413, At(30)));

        // The red and white deck remains. A lost arrow cannot start a descent.
        Cv2.Rectangle(frame, new Rect(312, 352, 836, 110), new Scalar(10, 174, 217, 255), -1);
        Assert.Equal(SeaBoard.None, board.Read(frame, progress, At(40)));
    }

    [Theory]
    [InlineData("stand", 411)]
    [InlineData("tilted", 413)]
    [InlineData("poles", 416)]
    public void OnlyARiderCanStartTheJumpOnlyPlan(string name, int progress)
    {
        using var frame = Read(name);
        var board = new RaceSeaBoard();
        Assert.Equal(SeaBoard.Riding, board.Read(frame, progress, At(0)));
        Assert.Equal(SeaBoard.None, board.Read(frame, 0, At(10)));
        Assert.Equal(SeaBoard.None, board.Read(frame, 424, At(20)));
        Assert.Equal(SeaBoard.None, board.Read(frame, 407, At(30)));
    }

    [Theory]
    [InlineData("passed", 410)]
    [InlineData("released", 424)]
    [InlineData("crewless", 437)]
    [InlineData("bamboo", 396)]
    public void RejectPassedArrowsDriftingBoardsAndOtherMaps(string name, int progress)
    {
        using var frame = Read(name);
        var board = new RaceSeaBoard();
        Assert.Equal(SeaBoard.None, board.Read(frame, progress, At(0)));
        Assert.Equal(SeaBoard.None, board.Read(frame, 410, At(10)));
        using var mounted = Read("stand");
        Assert.Equal(SeaBoard.Riding, board.Read(mounted, 411, At(20)));
        Assert.Equal(SeaBoard.None, board.Read(frame, 410, At(40)));
    }

    [Fact]
    public void AirborneDeckNeverStartsOrExtendsItsOwnRide()
    {
        var board = new RaceSeaBoard();
        using var high = Read("air");
        using var pickup = Read("approach");
        using var mounted = Read("stand");
        Assert.Equal(SeaBoard.Pickup, board.Read(pickup, 409, At(0)));
        Assert.Equal(SeaBoard.None, board.Read(high, 411, At(100)));
        Assert.Equal(SeaBoard.Riding, board.Read(mounted, 411, At(200)));
        Assert.Equal(SeaBoard.Riding, board.Read(high, 411, At(534)));
        Assert.Equal(SeaBoard.Riding, board.Read(high, 412, At(890)));
        Assert.Equal(SeaBoard.None, board.Read(high, 412, At(901)));
        Assert.Equal(SeaBoard.Riding, board.Read(mounted, 411, At(1000)));
        board.Reset();
        Assert.Equal(SeaBoard.None, board.Read(high, 411, At(1100)));
    }

    [Fact]
    public void WaterArrowAndBothDeckPanelsAreIndependentRequirements()
    {
        var board = new RaceSeaBoard();
        using var sky = Read("missed");
        Cv2.Rectangle(sky, new Rect(312, 512, 800, 56), Scalar.All(0), -1);
        Assert.Equal(SeaBoard.None, board.Read(sky, 409, At(0)));

        using var broken = Read("missed");
        Cv2.Rectangle(broken, new Rect(692, 464, 124, 44), Scalar.All(0), -1);
        Assert.Equal(SeaBoard.None, board.Read(broken, 409, At(100)));

        using var bare = Read("stand");
        Cv2.Rectangle(bare, new Rect(320, 232, 400, 225), new Scalar(10, 174, 217, 255), -1);
        Assert.Equal(SeaBoard.None, board.Read(bare, 411, At(200)));
    }

    [Fact]
    public void AWhiteFlashAboveTheDeckIsNotAPickupArrow()
    {
        var board = new RaceSeaBoard();
        using var flash = Read("missed");
        Cv2.Rectangle(flash, new Rect(584, 368, 112, 92), new Scalar(10, 174, 217, 255), -1);
        Cv2.Rectangle(flash, new Rect(620, 400, 36, 44), Scalar.All(255), -1);
        Assert.Equal(SeaBoard.None, board.Read(flash, 409, At(100)));
    }

    private static long At(int ms) => Qpc.Milliseconds(1000 + ms);

    // Only the original four-pixel deck and rider grids and sea samples.
    private static Mat Read(string name)
    {
        var frame = TestFrames.Read("RaceTerrain", $"surf-{name}", new Rect(0, 0, 217, 119));
        var rows = frame.AsRows<Vec4b>();
        for (int y = 0; y < 119; y++)
        for (int x = 0; x < 217; x++)
            rows[80 + 4 * y][312 + 4 * x] = rows[y][x];
        return frame;
    }
}
