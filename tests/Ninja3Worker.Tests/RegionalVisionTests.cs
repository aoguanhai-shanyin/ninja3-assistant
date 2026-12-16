using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RegionalVisionTests
{
    [Fact]
    public void BannersKeepAllScalesAndRequireFullResolutionConfirmation()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            using var victory = new Mat(121, 431, MatType.CV_8UC1, Scalar.All(42));
            using var defeat = new Mat(117, 221, MatType.CV_8UC1, Scalar.All(182));
            Cv2.Circle(victory, new Point(130, 70), 49, Scalar.All(230), -1);
            Cv2.Rectangle(defeat, new Rect(130, 20, 40, 85), Scalar.All(18), -1);
            Assert.True(Cv2.ImWrite(Path.Combine(root.FullName, "hayabusa-victory.png"), victory));
            Assert.True(Cv2.ImWrite(Path.Combine(root.FullName, "hayabusa-defeat.png"), defeat));
            using var reader = new RegionalBossResultReader(root.FullName);
            using var frame = new Mat(720, 1280, MatType.CV_8UC1, Scalar.All(40));
            foreach (double scale in new[] { 1d, .85, 1.15 })
            {
                frame.SetTo(Scalar.All(40));
                using var banner = victory.Resize(default, scale, scale);
                using var target = new Mat(frame, new Rect(1100 - banner.Width, 580 - banner.Height, banner.Width, banner.Height));
                banner.CopyTo(target);
                Assert.True(reader.Victory(frame, frame));
            }
            using var failed = new Mat(frame, new Rect(351, 13, defeat.Width, defeat.Height));
            defeat.CopyTo(failed);
            Assert.True(reader.Defeat(frame, frame));
            // The same broad structure stays visible, but fine detail destroys the full match.
            for (int row = 0; row < 117; row += 2)
                Cv2.Line(failed, new Point(0, row), new Point(220, row), Scalar.All(250));
            Assert.False(reader.Defeat(frame, frame));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void SingleChangedRowCanSplitAndRejoinAnOtherwiseUnchangedButton()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var assets = root.CreateSubdirectory("regional-boss");
            var gold = new Scalar(246, 174, 62, 255);
            var background = Scalar.All(230);
            using var frame = new Mat(720, 1280, MatType.CV_8UC4, background);
            var button = new Rect(415, 530, 178, 41);
            var title = new Rect(286, 394, 88, 32);
            Cv2.Rectangle(frame, button, gold, -1);
            Cv2.Rectangle(frame, new Rect(465, 535, 71, 12), Scalar.All(48), -1);
            Cv2.Rectangle(frame, new Rect(300, 404, 34, 16), Scalar.All(56), -1);
            using var gray = frame.CvtColor(ColorConversionCodes.RGBA2GRAY);
            using var label = new Mat(gray, button);
            using var caption = new Mat(gray, title);
            Assert.True(Cv2.ImWrite(Path.Combine(assets.FullName, "join-button.png"), label));
            Assert.True(Cv2.ImWrite(Path.Combine(assets.FullName, "leader-stage.png"), caption));
            using var watch = new RegionalWatch(root.FullName);
            var expected = new ScreenPoint(504, 550);
            Assert.Equal(expected, watch.Find(frame));
            var row = new Rect(415, 550, 178, 1);
            Cv2.Rectangle(frame, row, background, -1);
            using var flipped = frame.Flip(FlipMode.X);
            Assert.Null(watch.Find(flipped, bottomUp: true));
            Assert.Null(watch.Find(frame));
            Cv2.Rectangle(frame, row, gold, -1);
            Assert.Equal(expected, watch.Find(frame));
            // Same gold mask, but the title itself no longer matches.
            Cv2.Rectangle(frame, title, background, -1);
            Assert.Null(watch.Find(frame));
        }
        finally { root.Delete(recursive: true); }
    }
}
