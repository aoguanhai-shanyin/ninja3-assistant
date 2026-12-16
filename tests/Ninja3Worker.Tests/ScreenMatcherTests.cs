using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class ScreenMatcherTests
{
    [Fact]
    public void ReusedCaptureAndSkippedQueriesCannotReviveOldControls()
    {
        using var reader = new ScreenMatcher();
        using var other = new ScreenMatcher();
        var area = new Rect(7, 13, 91, 59);
        using var image = new Mat(90, 132, MatType.CV_8UC4, Scalar.All(45));
        using var control = new ScreenTemplate(Pattern(), area, .95, 0);
        var size = control.Image.Size();
        var bounds = new Rect(area.Right - size.Width, area.Bottom - size.Height, size.Width, size.Height);
        using var corner = new Mat(image, bounds);
        Cv2.CvtColor(control.Image, corner, ColorConversionCodes.GRAY2RGBA);
        var expected = new ScreenPoint(bounds.X + size.Width / 2, bounds.Y + size.Height / 2);
        reader.Prepare(image);
        Assert.Equal(expected, reader.Match(control, area));
        image.Set(0, 0, new Vec4b(150, 0, 0, 255));
        reader.Prepare(image);
        Assert.Equal(expected, reader.Match(control, area));

        // One changed pixel at the very end must fail the zero-error check.
        image.Set(area.Bottom - 1, area.Right - 1, new Vec4b(0, 0, 0, 255));
        reader.Prepare(image);
        Assert.Null(reader.Match(control, area));
        Assert.Equal(expected, reader.Match(control, area, dimmed: true));
        Assert.Null(reader.Match(control, area, threshold: 1, dimmed: true));
        Assert.Null(reader.Match(control, area));
        Cv2.CvtColor(control.Image, corner, ColorConversionCodes.GRAY2RGBA);
        reader.Prepare(image);
        reader.Prepare(image);
        Assert.Equal(expected, reader.Match(control, area));
        Assert.Null(reader.Match(control, area with { X = 0 }));
        Assert.Equal(expected, reader.Match(control, area));
        image.SetTo(Scalar.All(0));
        for (int i = 0; i < 5; i++) other.Prepare(image);
        Assert.Null(other.Match(control, area));
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.Match(control, area with { X = 100 }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OptimizedSearchAgreesWithOriginalAcrossMovingAndDimmedFrames(bool masked)
    {
        using var reader = new ScreenMatcher();
        var area = new Rect(6, 3, 141, 98);
        Mat pattern = Pattern();
        Mat? mask = masked ? new Mat(pattern.Size(), MatType.CV_8UC1, Scalar.All(255)) : null;
        if (mask is not null) Cv2.Circle(mask, new(10, 12), 7, Scalar.Black, -1);
        using var control = new ScreenTemplate(pattern, area, .91, 15, mask);
        using var frame = new Mat(110, 153, MatType.CV_8UC3);
        using var icon = pattern.CvtColor(ColorConversionCodes.GRAY2BGR);
        for (int i = 0; i < 18; i++)
        {
            frame.SetTo(Scalar.All(i * 9));
            using var patch = new Mat(frame, new Rect(8 + i * 5, 5 + i * 3, icon.Width, icon.Height));
            if (i % 3 != 0) icon.ConvertTo(patch, icon.Type(), i % 3 == 1 ? .5 : 1);
            Mat gray = reader.Prepare(frame, rgba: false);
            foreach (bool dimmed in new[] { false, true })
                Assert.Equal(reader.MatchOriginal(gray, control, area, dimmed: dimmed),
                    reader.Match(control, area, dimmed: dimmed));
        }
    }

    [Fact]
    public void LargeMaskedPreviewKeepsDimmedMatchesEvenAtTheLastOffset()
    {
        const int width = 97, height = 39;
        var random = new Random(71);
        var area = new Rect(3, 4, width + 22, height + 16);
        using var reader = new ScreenMatcher();
        var pattern = new Mat(height, width, MatType.CV_8UC1);
        var mask = new Mat(height, width, MatType.CV_8UC1, Scalar.Black);
        using var control = new ScreenTemplate(pattern, area, .72, 25, mask);
        using var image = new Mat(67, 135, MatType.CV_8UC1);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            pattern.Set(y, x, (byte)random.Next(256));
            if ((x + y) % 3 != 0) mask.Set(y, x, (byte)255);
        }
        var preview = new ForegroundPreview(pattern, mask, (int)image.Step());
        image.SetTo(Scalar.All(22));
        Assert.True(preview.MayMatch(image, area, .72));
        for (int i = 0; i < 32; i++)
        {
            for (int y = 0; y < 67; y++)
            for (int x = 0; x < 135; x++)
                image.Set(y, x, (byte)random.Next(256));
            if (i % 3 != 0)
            {
                int x = i == 1 ? 22 : i % 23, y = i == 1 ? 16 : i % 17;
                using var patch = image.SubMat(new Rect(area.X + x, area.Y + y, width, height));
                Cv2.AddWeighted(pattern, i % 3 == 1 ? .5 : .34, patch, .32, 0, patch);
            }
            using var rgba = image.CvtColor(ColorConversionCodes.GRAY2RGBA);
            var gray = reader.Prepare(rgba);
            var expected = reader.MatchOriginal(gray, control, area, dimmed: true);
            if (i == 1) Assert.NotNull(expected);
            if (i == 0 && System.Runtime.Intrinsics.X86.Avx2.IsSupported)
                Assert.False(preview.MayMatch(image, area, .72));
            Assert.Equal(expected, reader.Match(control, area, dimmed: true));
        }
    }

    [Fact]
    public void MaskedErrorBoundKeepsLastPlacementAndExactTolerance()
    {
        using var reader = new ScreenMatcher();
        var area = new Rect(11, 8, 100, 40);
        var pattern = new Mat(21, 73, MatType.CV_8UC1, Scalar.All(26));
        Cv2.Circle(pattern, new(19, 12), 7, Scalar.All(210), -1);
        var mask = new Mat(pattern.Size(), MatType.CV_8UC1, Scalar.Black);
        Cv2.Rectangle(mask, new Rect(0, 0, 64, 21), Scalar.White, -1);
        using var control = new ScreenTemplate(pattern, area, .94, 22, mask);
        using var frame = new Mat(56, 126, MatType.CV_8UC3, Scalar.All(251));
        using var patch = new Mat(frame, new Rect(area.Right - 73, area.Bottom - 21, 73, 21));
        using var icon = pattern.CvtColor(ColorConversionCodes.GRAY2BGR);
        foreach (int error in new[] { 23, 22, 0, 23 })
        {
            icon.ConvertTo(patch, icon.Type(), 1, error);
            using var ignored = new Mat(patch, new Rect(64, 0, 9, 21));
            ignored.SetTo(Scalar.White);
            var gray = reader.Prepare(frame, rgba: false);
            foreach (bool dimmed in new[] { false, true })
            {
                var expected = reader.MatchOriginal(gray, control, area, dimmed: dimmed);
                Assert.Equal(dimmed || error <= 22, expected.HasValue);
                Assert.Equal(expected, reader.Match(control, area, dimmed: dimmed));
            }
        }
    }

    private static Mat Pattern()
    {
        var pattern = new Mat(32, 45, MatType.CV_8UC1, Scalar.All(35));
        Cv2.Rectangle(pattern, new Rect(3, 4, 19, 16), Scalar.All(225), -1);
        Cv2.Circle(pattern, new(31, 22), 7, Scalar.All(175), -1);
        return pattern;
    }
}
