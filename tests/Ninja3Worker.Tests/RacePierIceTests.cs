using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RacePierIceTests
{
    // The pulse at x465 in 185, 18:25:37–38. Only the ice-covered
    // approach and the near deck are needed. There is no sky ring yet.
    private static Mat Burst(int y = 498)
    {
        var image = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(72, 96, 144, 255));
        Paint(image, 120, y - 50, 620, 120, new Scalar(15, 156, 205, 255));
        Paint(image, 120, y - 1, 620, 10, new Scalar(16, 84, 103, 255));
        Paint(image, 120, y + 13, 620, 10, new Scalar(15, 48, 70, 255));
        Paint(image, 825, 236, 206, 360, new Scalar(138, 159, 225, 255));
        Paint(image, 932, 238, 48, 360, Scalar.All(255));
        return image;
    }

    private static void Paint(Mat image, int x, int y, int width, int height, Scalar color)
    {
        using var area = image.SubMat(new Rect(x, y, width, height));
        area.SetTo(color);
    }

    [Theory]
    [InlineData(498, 465)]
    [InlineData(434, 466)]
    [InlineData(530, 467)]
    [InlineData(474, 463)]
    public void ClearIceApproachPreservesTheJumpBeforeTheRingIsVisible(int y, int x)
    {
        using var image = Burst(y);
        Assert.Equal(-1, RaceSeaObstacles.PierEdge(image, x, true, out _));
        Assert.True(RaceSeaObstacles.HasPierLaunch(image, x));
        Assert.False(RaceSeaObstacles.HasPierLaunch(image, 462));
        Assert.False(RaceSeaObstacles.HasPierLaunch(image, 468));
    }

    [Theory]
    [InlineData("gap")]
    [InlineData("forward-gap")]
    [InlineData("raised-poles")]
    [InlineData("rope")]
    [InlineData("charge")]
    [InlineData("poles")]
    [InlineData("no-sea")]
    [InlineData("flash")]
    [InlineData("no-core")]
    [InlineData("particle")]
    public void AnUnsafeOrUnrelatedBurstDoesNotLaunch(string variation)
    {
        using var image = Burst(variation == "raised-poles" ? 434 : 498);
        var water = new Scalar(15, 156, 205, 255);
        var neutral = new Scalar(72, 96, 144, 255);
        switch (variation)
        {
            case "forward-gap": Paint(image, 790, 470, 42, 80, water); break;
            case "raised-poles":
                Paint(image, 558, 316, 12, 104, Scalar.All(0));
                Paint(image, 678, 316, 12, 104, Scalar.All(0));
                break;
            case "gap": Paint(image, 370, 470, 48, 80, water); break;
            case "rope": Paint(image, 120, 510, 620, 20, water); break;
            case "charge": Paint(image, 622, 245, 24, 40, new Scalar(177, 12, 22, 255)); break;
            case "poles":
                Paint(image, 558, 380, 12, 104, Scalar.All(0));
                Paint(image, 678, 380, 12, 104, Scalar.All(0));
                break;
            case "no-sea": Paint(image, 120, 530, 620, 40, neutral); break;
            case "flash": Paint(image, 825, 235, 206, 368, Scalar.All(255)); break;
            case "no-core": Paint(image, 928, 235, 54, 368, neutral); break;
            case "particle": Paint(image, 815, 348, 248, 142, neutral); break;
        }
        Assert.False(RaceSeaObstacles.HasPierLaunch(image, 465));
    }
}
