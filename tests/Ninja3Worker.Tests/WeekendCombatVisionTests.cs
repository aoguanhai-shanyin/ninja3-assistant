using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WeekendCombatVisionTests
{
    [Theory]
    [InlineData(.88, true)]
    [InlineData(.92, false)]
    public void HudButtonsAgreeWithFullSearchAcrossMovementOcclusionAndDisappearance(double threshold, bool flip)
    {
        var icon = new Mat(65, 73, MatType.CV_8UC1, Scalar.Black);
        Cv2.Rectangle(icon, new Rect(11, 10, 48, 12), Scalar.White, -1);
        Cv2.Rectangle(icon, new Rect(30, 20, 16, 38), Scalar.White, -1);
        var alternate = flip ? icon.Flip(FlipMode.X) : icon.Resize(default, .94, .94);
        using var button = new BountyBattleReader.HudButton(icon, threshold, alternate);
        using var frame = new Mat(117, 159, MatType.CV_8UC1, Scalar.White);
        var bounds = new Rect(13, 8, 131, 103);
        using var area = new Mat(frame, bounds);
        using var mask = new Mat();
        using var scores = new Mat();
        area.SetTo(Scalar.All(199));
        Assert.False(Check());
        foreach (var template in new[] { icon, alternate })
        {
            int width = template.Width, height = template.Height;
            foreach (var position in new[] { new Point(0, 0), new Point(7, 5), new Point(131 - width, 103 - height) })
            {
                area.SetTo(Scalar.All(199));
                using var placed = new Mat(area, new Rect(position.X, position.Y, width, height));
                template.CopyTo(placed);
                Assert.True(Check());
                // Vary a previously successful position across the acceptance threshold.
                for (int y = 0; y <= height; y += 4)
                {
                    using var hidden = placed.RowRange(0, y);
                    hidden.SetTo(Scalar.All(199));
                    Check();
                }
                area.SetTo(Scalar.All(200));
                Assert.False(Check());
            }
        }

        bool Check()
        {
            Cv2.InRange(area, new Scalar(200), new Scalar(255), mask);
            bool expected = FullSearch(icon) || FullSearch(alternate);
            Assert.Equal(expected, button.Visible(frame, bounds, scores));
            return expected;
        }

        bool FullSearch(Mat template)
        {
            Cv2.MatchTemplate(mask, template, scores, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(scores, out _, out double score);
            return score >= threshold;
        }
    }

    [Theory]
    [InlineData(218)]
    [InlineData(546)]
    public void RopeRequiresBothSampledRowsAndThinEdgesAtTheOriginalThresholds(int y)
    {
        using var full = new Mat(560, 1200, MatType.CV_8UC1, Scalar.Black);
        using var gray = new Mat(full, new Rect(2, 0, 1145, 560));
        // The background and the skipped columns stay dark. Only sampled columns count.
        var rows = gray.AsRows<byte>();
        for (int i = 0; i < 560; i++)
        for (int x = 135; x < 1145; x += 7)
            rows[i][x] = 45;
        SetDark(y, 99);
        SetDark(y + 2, 98);
        SetDark(y - 12, 50);
        SetDark(y + 12, 50);
        Assert.False(WeekendRopeTraversal.HasRope(gray));
        SetDark(y + 2, 99);
        Assert.True(WeekendRopeTraversal.HasRope(gray));
        SetDark(y + 12, 51);
        Assert.False(WeekendRopeTraversal.HasRope(gray));

        void SetDark(int row, int count)
        {
            for (int i = 0; i < count; i++)
                gray.Set(row, 1143 - i * 7, (byte)44);
        }
    }

    [Theory]
    [InlineData(51, 16)]
    [InlineData(64, 13)]
    [InlineData(75, 15)]
    [InlineData(86, 17)]
    public void PlatformFilterIncludesLastColumnAndExactMeanErrorBoundary(int width, int height)
    {
        using var image = new Mat(height, width, MatType.CV_8UC1, Scalar.All(80));
        Cv2.Rectangle(image, new Rect(0, 0, width, height / 3), Scalar.All(175), -1);
        var platform = new WeekendRopeTraversal.Platform(image);
        using var frame = new Mat(height + 23, width + 27, MatType.CV_8UC1, Scalar.Black);
        using var sums = new Mat();
        Cv2.Integral(frame, sums, MatType.CV_32S);
        if (System.Numerics.Vector.IsHardwareAccelerated)
            Assert.False(platform.MayMatch(frame, sums));
        for (int x = 0; x <= 27; x++)
        {
            frame.SetTo(Scalar.Black);
            using var placed = new Mat(frame, new Rect(x, 23, width, height));
            Cv2.Add(image, Scalar.All(23), placed);
            Cv2.Integral(frame, sums, MatType.CV_32S);
            Assert.True(platform.MayMatch(frame, sums));
        }
    }

    [Fact]
    public void ShopUsesOnlyRgbForGoldBadges()
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        Cv2.Rectangle(frame, new Rect(220, 237, 34, 44), new Scalar(240, 173, 25, 0), -1);
        Cv2.Rectangle(frame, new Rect(400, 237, 34, 44), Scalar.All(200), -1);
        Cv2.Rectangle(frame, new Rect(580, 237, 34, 44), new Scalar(240, 173, 25, 255), -1);
        Assert.Equal(new[] { 315, 675 }, WeekendBrawl.ShopOffers(frame));
    }
}
