using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class ChannelPromotionTests
{
    [LocalPromotionReplay]
    [InlineData("sign-in-gift.png", true)]
    [InlineData("benefits-center.png", true)]
    [InlineData("login.png", false)]
    public void RecognizesOnlyTheBannerCloseButton(string file, bool hasPromotion)
    {
        using var image = Cv2.ImRead(Path.Combine(Fixtures!, file));
        using var rgba = new Mat();
        Cv2.CvtColor(image, rgba, ColorConversionCodes.BGR2RGBA);
        Cv2.Flip(rgba, rgba, FlipMode.X);
        if (hasPromotion)
        {
            Assert.Equal(new ScreenPoint(640, 655), LoginPage.ChannelPromotionClose(rgba));
            Cv2.Rectangle(rgba, new Rect(615, FrameLoop.Height - 680, 50, 48), Scalar.Black, -1);
        }
        Assert.Null(LoginPage.ChannelPromotionClose(rgba));
    }

    private static string? Fixtures
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                var path = Path.Combine(dir.FullName, "tests/fixtures/evidence/2026-12-04/family-abyss-4399");
                if (Directory.Exists(path)) return path;
            }
            return null;
        }
    }

    private sealed class LocalPromotionReplayAttribute : TheoryAttribute
    {
        public LocalPromotionReplayAttribute()
        {
            if (Fixtures is not { } path || new[] { "sign-in-gift.png", "benefits-center.png", "login.png" }
                .Any(file => !File.Exists(Path.Combine(path, file))))
                Skip = "Requires local 4399 startup replay frames.";
        }
    }
}
