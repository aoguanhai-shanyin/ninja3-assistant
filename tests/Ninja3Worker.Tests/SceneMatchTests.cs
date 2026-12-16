using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class SceneMatchTests
{
    [Fact]
    public void HistoryEvictionNeverReusesAnOverwrittenCrop()
    {
        using var matcher = new ScreenMatcher();
        using var frame = new Mat(244, 445, MatType.CV_8UC4);
        var area = new Rect(0, 0, 440, 240);
        var icon = new Mat(17, 21, MatType.CV_8UC1, Scalar.All(43));
        Cv2.Circle(icon, new(7, 9), 5, Scalar.White, -1);
        using var template = new ScreenTemplate(icon, area, .86, 3);
        using var patch = frame.SubMat(new Rect(180, 93, icon.Width, icon.Height));
        for (int i = 0; i <= 25; i++)
        {
            frame.SetTo(Scalar.All(i % 25 * 8));
            if (i % 5 == 0 && i < 25) Cv2.CvtColor(icon, patch, ColorConversionCodes.GRAY2RGBA);
            var gray = matcher.Prepare(frame);
            Assert.Equal(matcher.MatchOriginal(gray, template, area), matcher.Match(template, area));
        }
    }

    [Fact]
    public void ReturningPageRechecksEveryPixelAndNeverReportsAnOldScore()
    {
        using var matcher = new ScreenMatcher();
        var area = new Rect(11, 17, 96, 67);
        var icon = new Mat(26, 32, MatType.CV_8UC1, Scalar.All(38));
        Cv2.Circle(icon, new Point(12, 12), 9, Scalar.White, -1);
        using var template = new ScreenTemplate(icon, area, .87, 0);
        using var image = new Mat(125, 149, MatType.CV_8UC4, Scalar.Black);
        using var target = image.SubMat(new Rect(area.Right - icon.Width, area.Bottom - icon.Height,
            icon.Width, icon.Height));
        var center = new ScreenPoint(area.Right - icon.Width / 2, area.Bottom - icon.Height / 2);

        void Page()
        {
            image.SetTo(Scalar.Black);
            Cv2.CvtColor(icon, target, ColorConversionCodes.GRAY2RGBA);
            matcher.Prepare(image);
        }
        void Dialog()
        {
            image.SetTo(Scalar.All(88));
            matcher.Prepare(image);
            Assert.Null(matcher.Match(template, area));
        }
        Page();
        Assert.Equal(center, matcher.Match(template, area));
        Assert.True(matcher.LastScore > .99);
        Dialog();
        Page();
        Assert.Equal(center, matcher.Match(template, area));
        Assert.Null(matcher.LastScore);
        Dialog();
        Assert.Null(matcher.LastScore);

        // Deliberately collide with the original lookup sample.
        Page();
        image.Set(area.Bottom - 1, area.Right - 1, new Vec4b(0, 0, 0, 255));
        matcher.Prepare(image);
        Assert.Null(matcher.Match(template, area));
        Assert.NotNull(matcher.LastScore);
        Assert.Equal(center, matcher.Match(template, area, dimmed: true));
        Assert.NotNull(matcher.LastScore);
        Assert.Null(matcher.Match(template, area, threshold: 1, dimmed: true));
        Assert.Null(matcher.Match(template, area with { X = 0 }));
        Page();
        Assert.Equal(center, matcher.Match(template, area));
    }

    [Fact]
    public void LocalPreviewKeepsGlobalAlignmentBeforeTheFullFrameSearch()
    {
        using var matcher = new ScreenMatcher();
        using var storage = new Mat(300, 524, MatType.CV_8UC4, Scalar.Black);
        using var frame = storage.SubMat(new Rect(7, 0, 500, 300));
        var icon = new Mat(28, 44, MatType.CV_8UC1, Scalar.All(85));
        Cv2.Rectangle(icon, new Rect(4, 6, 22, 15), Scalar.White, -1);
        using var template = new ScreenTemplate(icon, default, .95, 12);
        using var rgba = icon.CvtColor(ColorConversionCodes.GRAY2RGBA);
        for (int dy = 0; dy < 3; dy++)
        for (int dx = 0; dx < 3; dx++)
        {
            frame.SetTo(Scalar.Black);
            var area = new Rect(21 + dx, 9 + dy, 126, 76);
            using var roi = frame.SubMat(new Rect(area.Right - icon.Width, area.Bottom - icon.Height,
                icon.Width, icon.Height));
            rgba.CopyTo(roi);
            var gray = matcher.Prepare(frame);
            Assert.Equal(new ScreenPoint(area.Right - 22, area.Bottom - 14), matcher.Match(template, area));
            var larger = new Rect(9, 8, 392, 230);
            Assert.Equal(matcher.MatchOriginal(gray, template, larger), matcher.Match(template, larger));
        }
    }
}
