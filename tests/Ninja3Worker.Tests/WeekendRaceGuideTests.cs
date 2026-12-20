using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WeekendRaceGuideTests
{
    [LocalGuide]
    public void OnlyTheFirstGuideHasAReplyWithOrWithoutTheAnimatedHand()
    {
        using var guide = Frame("guide");
        using var quiet = Frame("guide-quiet");
        using var introduction = Frame("intro");
        var expected = new ScreenPoint(1081, 653);
        Assert.Equal(expected, WeekendRaceGuide.Read(guide));
        Assert.Equal(expected, WeekendRaceGuide.Read(quiet));
        Assert.Null(WeekendRaceGuide.Read(introduction));

        // A dialogue over the normal, undimmed introduction is insufficient.
        using var background = new Mat(introduction, new Rect(325, 120, 900, 245));
        using var target = new Mat(guide, new Rect(325, 120, 900, 245));
        background.CopyTo(target);
        Assert.Null(WeekendRaceGuide.Read(guide));
    }

    [LocalGuide]
    public void APartialGuideOrAnotherDialogueCannotAuthorizeTheTap()
    {
        using var guide = Frame("guide-quiet");
        Assert.NotNull(WeekendRaceGuide.Read(guide));
        Missing(new(340, 125, 393, 170)); // title
        Missing(new(900, 135, 260, 215)); // flag
        Missing(new(960, 615, 290, 90)); // reply
        Missing(new(1052, 640, 26, 31)); // 我
        Missing(new(608, 496, 25, 25)); // first line
        Missing(new(555, 528, 25, 25)); // second line

        // Replace 一 with another full-width character while preserving both line lengths.
        using var other = new Mat(guide, new Rect(608, 496, 25, 25));
        using var one = new Mat(guide, new Rect(715, 496, 25, 25));
        other.CopyTo(one);
        Assert.Null(WeekendRaceGuide.Read(guide));

        void Missing(Rect area)
        {
            using var obscured = guide.Clone();
            Cv2.Rectangle(obscured, area, Scalar.All(255), -1);
            Assert.Null(WeekendRaceGuide.Read(obscured));
        }
    }

    private static Mat Frame(string name)
    {
        using var image = Cv2.ImRead(PathFor(name)!);
        return image.CvtColor(ColorConversionCodes.BGR2RGBA);
    }

    private static string? PathFor(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "tests/fixtures/evidence/2026-12-19/weekend-185",
                $"race-first-{name}.png");
            if (File.Exists(path)) return path;
        }
        return null;
    }

    private sealed class LocalGuideAttribute : FactAttribute
    {
        public LocalGuideAttribute()
        {
            if (PathFor("guide") is null || PathFor("guide-quiet") is null || PathFor("intro") is null)
                Skip = "需要 185 多人竞速首次引导和介绍页实拍。";
        }
    }
}
