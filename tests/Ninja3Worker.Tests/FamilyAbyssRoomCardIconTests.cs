using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class FamilyAbyssRoomCardIconTests : IDisposable
{
    private readonly DirectoryInfo assets = Directory.CreateTempSubdirectory("abyss-room-card-");
    private readonly Mat icon = new(44, 67, MatType.CV_8UC4, Scalar.All(20));
    private readonly Mat collapse = new(44, 30, MatType.CV_8UC4, Scalar.All(20));
    private readonly FamilyAbyssCardVision vision;

    public FamilyAbyssRoomCardIconTests()
    {
        Cv2.Rectangle(icon, new Rect(26, 3, 30, 32), new Scalar(205, 105, 58, 255), -1);
        Cv2.Rectangle(icon, new Rect(9, 8, 32, 33), new Scalar(245, 218, 173, 255), -1);
        var cards = assets.CreateSubdirectory(Path.Combine("abyss", "cards"));
        Assert.True(Cv2.ImWrite(Path.Combine(cards.FullName, "room-cards.png"), icon));
        Cv2.Line(collapse, new(21, 7), new(8, 22), Scalar.White, 4);
        Cv2.Line(collapse, new(8, 22), new(21, 37), Scalar.White, 4);
        Assert.True(Cv2.ImWrite(Path.Combine(cards.FullName, "collapse-deployment.png"), collapse));
        vision = new FamilyAbyssCardVision(assets.FullName);
    }

    [Theory]
    [InlineData(862, 624)] // November 27 room layout, with the caption omitted.
    [InlineData(841, 610)]
    [InlineData(895, 644)]
    public void VisibleIconWithoutCaptionReturnsATapOnThatButton(int x, int y)
    {
        using var frame = RoomWithIcon(x, y);
        var button = Assert.IsType<ScreenPoint>(vision.RoomCardButton(frame));
        Assert.InRange(button.X, x + 8, x + icon.Width - 8);
        Assert.InRange(button.Y, y, y + icon.Height - 1);
    }

    [Fact]
    public void LeaveTeamOverlayMakesTheRoomIconIneligible()
    {
        using var frame = RoomWithIcon(862, 624);
        Assert.NotNull(vision.RoomCardButton(frame));
        frame.ConvertTo(frame, -1, .55);
        Assert.Null(vision.RoomCardButton(frame));
    }

    [Fact]
    public void TopEntryAndExpandedDeploymentControlDoNotOpenRoomCards()
    {
        using var frame = RoomWithIcon(900, 15); // Pre-start adventure entry on the top bar.
        Assert.Null(vision.RoomCardButton(frame));
        // The expanded deployment bar puts a different control in the room card position.
        Cv2.Circle(frame, new Point(895, 657), 26, new Scalar(205, 105, 58, 255), -1);
        Assert.Null(vision.RoomCardButton(frame));
    }

    [Fact]
    public void OnlyTheExpandedAndUnshadedDeploymentBarOffersACollapseButton()
    {
        using var frame = RoomWithIcon(862, 624);
        Assert.Null(vision.CollapseDeploymentButton(frame));
        frame.SetTo(Scalar.All(20));
        using var arrow = new Mat(frame, new Rect(994, 638, collapse.Width, collapse.Height));
        collapse.CopyTo(arrow);
        Assert.Null(vision.RoomCardButton(frame));
        var button = Assert.IsType<ScreenPoint>(vision.CollapseDeploymentButton(frame));
        Assert.InRange(button.X, 994, 1023);
        Assert.InRange(button.Y, 638, 681);
        frame.ConvertTo(frame, -1, .55);
        Assert.Null(vision.CollapseDeploymentButton(frame));
    }

    private Mat RoomWithIcon(int x, int y)
    {
        var frame = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, Scalar.All(20));
        using var button = new Mat(frame, new Rect(x, y, icon.Width, icon.Height));
        icon.CopyTo(button);
        return frame;
    }

    public void Dispose()
    {
        vision.Dispose();
        icon.Dispose();
        collapse.Dispose();
        assets.Delete(recursive: true);
    }
}
