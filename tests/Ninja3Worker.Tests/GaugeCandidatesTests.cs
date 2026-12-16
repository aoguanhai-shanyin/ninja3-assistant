using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class GaugeCandidatesTests
{
    private static readonly Point[] Arc = Enumerable.Range(0, 32).Select(i => new Point(
        (int)Math.Round(100 * Math.Cos(i * Math.Tau / 32)),
        (int)Math.Round(100 * Math.Sin(i * Math.Tau / 32)))).ToArray();

    [Theory]
    [InlineData(40, 60, 48)]
    [InlineData(95, 60, 48)]
    [InlineData(96, 60, 48)]
    [InlineData(108, 98, 48)]
    [InlineData(54, 317, 54)]
    [InlineData(106, 392, 54)]
    [InlineData(62, 317, 58)]
    [InlineData(99, 353, 63)]
    public void RetainsMarginallyChargedGaugesAtSearchAndWordEdges(int x, int y, int radius)
    {
        using var storage = new Mat(510, 311, MatType.CV_8UC4, Scalar.Black);
        using var frame = new Mat(storage, new Rect(3, 11, 256, 490));
        var candidates = Create();
        int samples = 0;
        foreach (var ray in Arc)
        {
            int px = x + ray.X * (radius - 5) / 100, py = y + ray.Y * (radius - 5) / 100;
            if (px < 0) continue;
            frame.Set(py, px, samples < 8 ? new Vec4b(155, 95, 33, 255) : new Vec4b(245, 195, 195, 255));
            if (++samples == 28) break;
        }
        Assert.True(BattleNinjutsuReader.HasCharge(frame, new(x, y), radius));
        Assert.True(candidates.MayHaveButton(frame));
        frame.SetTo(Scalar.Black);
        Assert.False(BattleNinjutsuReader.HasCharge(frame, new(x, y), radius, true));
        if (System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated)
            Assert.False(candidates.MayHaveButton(frame));
    }

    [Fact]
    public void RetainsFeathersAcrossTheEntireContinuationSearch()
    {
        using var frame = new Mat(490, 256, MatType.CV_8UC4, Scalar.Black);
        var candidates = Create();
        foreach (Point origin in new Point[] { new(57, 289), new(125, 401) })
        foreach (Point offset in Feathers)
        {
            frame.SetTo(Scalar.Black);
            var center = origin + offset;
            Cv2.Rectangle(frame, new Rect(center.X - 5, center.Y - 5, 8, 6), new Scalar(125, 136, 181, 255), -1);
            Assert.True(candidates.MayHaveButton(frame));
        }
    }

    private static readonly Point[] Feathers = [new(84, -45), new(93, -18), new(87, 16), new(69, 47)];

    private static GaugeCandidates Create()
    {
        using var upper = new Mat(55, 72, MatType.CV_8UC1);
        using var lower = new Mat(70, 92, MatType.CV_8UC1);
        using var hand = new Mat(89, 92, MatType.CV_8UC1);
        using var chain = new Mat(78, 102, MatType.CV_8UC1);
        return new GaugeCandidates(Arc, new(4, 3, 140, 123), upper, new(8, 282, 144, 145), lower,
            new(68, 365, 129, 125), hand, new(6, 250, 170, 190), chain, Feathers);
    }
}
