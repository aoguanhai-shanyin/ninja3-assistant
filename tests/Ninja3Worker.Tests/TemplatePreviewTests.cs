using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class TemplatePreviewTests
{
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void BlockSumsRespectInputAndOutputStridesAndIgnoreIncompleteEdges(int block)
    {
        var bytes = new byte[47 * 59];
        new Random(123).NextBytes(bytes);
        using var source = Mat.FromPixelData(47, 59, MatType.CV_8UC1, bytes);
        using var patch = new Mat(source, new Rect(3, 5, 53, 37));
        using var output = new Mat(32, 32, MatType.CV_32FC1, Scalar.All(-1));
        int width = patch.Width / block, height = patch.Height / block;
        using var small = new Mat(output, new Rect(1, 1, width, height));
        TemplatePreview.Prepare(patch, small, block);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            using var tile = new Mat(patch, new Rect(x * block, y * block, block, block));
            Assert.Equal((float)Cv2.Sum(tile).Val0, output.At<float>(y + 1, x + 1));
        }
        Assert.Equal(-1f, output.At<float>(height + 1, width + 1));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public void AlignedGridRetainsFullMatchesAtEveryOffset(int block)
    {
        // Non-divisible dimensions, non-contiguous ROI, and very low input contrast.
        using var image = new Mat(53, 79, MatType.CV_8UC1, Scalar.All(35));
        Cv2.Rectangle(image, new Rect(12, 8, 28, 27), Scalar.All(225), -1);
        Cv2.Circle(image, new Point(60, 35), 9, Scalar.All(225), -1);
        using var preview = new TemplatePreview(image, block);
        using var small = new Mat();
        using var scores = new Mat();
        using var frame = new Mat(78, 103, MatType.CV_8UC1, Scalar.All(0));
        const double threshold = .90;
        Assert.True(preview.Minimum(threshold) > 0);
        TemplatePreview.Prepare(frame, small, block);
        Assert.False(preview.MayMatch(small, new Rect(0, 0, frame.Width, frame.Height), scores, threshold));

        for (int y = 0; y < block; y++)
        for (int x = 0; x < block; x++)
        {
            var bounds = new Rect(frame.Width - image.Width - x, frame.Height - image.Height - y, image.Width, image.Height);
            frame.SetTo(Scalar.All(0));
            using var candidate = new Mat(frame, bounds);
            image.ConvertTo(candidate, MatType.CV_8U, 1d / 190, 109);
            Cv2.Rectangle(candidate, new Rect(57, 31, 10, 9), Scalar.All(109), -1);
            Cv2.MatchTemplate(candidate, image, scores, TemplateMatchModes.CCoeffNormed);
            double score = scores.At<float>(0, 0);
            Assert.True(score >= threshold);
            TemplatePreview.Prepare(frame, small, block);
            Assert.True(preview.MayMatch(small, bounds, scores, score));
        }
    }

    [Fact]
    public void MenuSearchRetainsEveryOffsetAtVectorAndRemainderBoundaries()
    {
        const int block = 3;
        using var icon = new Mat(53, 79, MatType.CV_8UC1, Scalar.All(35));
        Cv2.Rectangle(icon, new Rect(12, 8, 28, 27), Scalar.All(225), -1);
        Cv2.Circle(icon, new Point(60, 35), 9, Scalar.All(225), -1);
        using var preview = new TemplatePreview(icon, block);
        using var frame = new Mat(97, 205, MatType.CV_8UC1);
        using var small = new Mat();
        using var scores = new Mat();
        Assert.True(preview.Minimum(.94) > .18);
        int width = (icon.Width - block + 1) / block;
        foreach (int columns in new[] { 7, 8, 9, 15, 16, 17, 33 })
        {
            var area = new Rect(6, 9, block * (width + columns - 1), 75);
            frame.SetTo(Scalar.All(109));
            TemplatePreview.Prepare(frame, small, block);
            Assert.False(preview.MayMatch(small, area, scores, .94));
            for (int dy = 0; dy < block; dy++)
            for (int dx = 0; dx < block; dx++)
            {
                frame.SetTo(Scalar.All(109));
                var edge = new Rect(area.Right - dx - icon.Width, area.Bottom - dy - icon.Height,
                    icon.Width, icon.Height);
                using var candidate = new Mat(frame, edge);
                icon.ConvertTo(candidate, MatType.CV_8U, 1d / 190, 109);
                Cv2.Rectangle(candidate, new Rect(57, 31, 10, 9), Scalar.All(109), -1);
                Cv2.MatchTemplate(candidate, icon, scores, TemplateMatchModes.CCoeffNormed);
                double score = scores.At<float>(0, 0);
                Assert.True(score >= .94);
                TemplatePreview.Prepare(frame, small, block);
                Assert.True(preview.MayMatch(small, area, scores, score));
            }
        }
    }

    [Fact]
    public void FlatAndSmallTemplatesFallBackToFullSearch()
    {
        using var flat = new Mat(27, 42, MatType.CV_8UC1, Scalar.All(51));
        using var tiny = new Mat(flat, new Rect(0, 0, 7, 7));
        tiny.Set(0, 0, (byte)43);
        using var detail = new TemplatePreview(tiny, 5);
        tiny.SetTo(Scalar.All(51));
        using var constant = new TemplatePreview(flat, 5);
        Assert.Equal(0, detail.Minimum(.99));
        Assert.Equal(0, constant.Minimum(.99));
    }
}
