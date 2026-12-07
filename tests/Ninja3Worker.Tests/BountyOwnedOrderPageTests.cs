using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class BountyOwnedOrderPageTests
{
    [Fact]
    public void ScansPersonalCardsWithoutSelectingHigherGrades()
    {
        OcrQueue.Word higher = new("SS+级悬赏令", 155, 178, 160, 30);
        OcrQueue.Word normal = new("S级悬赏令", 435, 178, 155, 30);
        using var frame = Evidence(higher, normal);
        Assert.False(BountyOwnedOrderPage.IsList(frame));
        Cv2.Rectangle(frame, new Rect(1030, 642, 32, 10), new Scalar(51, 157, 231, 255), -1);
        Assert.True(BountyOwnedOrderPage.IsList(frame));
        Assert.Equal((new ScreenPoint(512, 338), 0), BountyOwnedOrderPage.ReadCards([higher, normal], frame, frame));
        Assert.Equal((null, 1), BountyOwnedOrderPage.ReadCards([higher], frame, frame));
        using var changed = new Mat(frame.Size(), frame.Type(), Scalar.All(0));
        Assert.Equal((null, 0), BountyOwnedOrderPage.ReadCards([normal], frame, changed));
    }

    [Fact]
    public void CreateRequiresTheNearestMatchingSTitleOnTheCurrentFrame()
    {
        OcrQueue.Word normal = new("S级悬赏令", 480, 150, 160, 30);
        OcrQueue.Word higher = new("SS+级悬赏令", 480, 230, 160, 30);
        OcrQueue.Word button = new("创建队伍", 500, 480, 120, 45);
        using var frame = Evidence(normal, higher, button);
        Assert.Equal(button.Center, BountyOwnedOrderPage.FindCreate([normal, button], frame, frame));
        Assert.Null(BountyOwnedOrderPage.FindCreate([normal, higher, button], frame, frame));
        Assert.Null(BountyOwnedOrderPage.FindCreate([button], frame, frame));
        using var different = frame.Clone();
        Cv2.Rectangle(different, new Rect(button.X, button.Y, button.Width, button.Height), Scalar.White, -1);
        Assert.Null(BountyOwnedOrderPage.FindCreate([normal, button], frame, different));
    }

    private static Mat Evidence(params OcrQueue.Word[] words)
    {
        var image = new Mat(720, 1280, MatType.CV_8UC4, Scalar.White);
        foreach (var word in words)
            Cv2.Rectangle(image, new Rect(word.X + 4, word.Y + 4, word.Width - 8, word.Height - 8), Scalar.Black, 3);
        return image;
    }
}
