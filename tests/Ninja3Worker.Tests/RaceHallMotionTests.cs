using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceHallMotionTests
{
    [Fact]
    public void MovingTitleAfterRankingMustBeReadAgainBeforeEntering()
    {
        var hall = new RaceHallSearch();
        hall.Arrived(WeekendPhase.Ranking);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(RaceHallAction.Swipe, hall.Choose(false, false));
            hall.Swiped();
        }

        // Three 136 x 8 grayscale strips at (1024,152) in capture order.
        // The card matches in all three frames, but its title moves by 10 px.
        using var sheet = TestFrames.Read("RaceSpectator", "hall-title-motion", new Rect(0, 0, 136, 24));
        using var moving = sheet.SubMat(new Rect(0, 0, 136, 8));   // 14:08:10.274
        using var stopped = sheet.SubMat(new Rect(0, 8, 136, 8));  // 14:08:10.605
        using var current = sheet.SubMat(new Rect(0, 16, 136, 8)); // 14:08:11.246
        var area = new Rect(0, 0, 136, 8);
        bool Confirmed(Mat before) => OcrLabels.SameGlyphs(before, current, area, 8) ||
            OcrLabels.SameGlyphs(before, current, area, 5, dark: true);

        Assert.False(Confirmed(moving));
        Assert.True(Confirmed(stopped));
        Assert.Equal(RaceHallAction.Recheck, hall.Choose(true, Confirmed(moving)));
        Assert.Equal(RaceHallAction.Enter, hall.Choose(true, Confirmed(stopped)));
        // A suggested press alone does not prove that the card opened.
        Assert.Equal(RaceHallAction.Stop, hall.Choose(false, false));
        hall.Arrived(WeekendPhase.Ranking);
        Assert.Equal(RaceHallAction.Swipe, hall.Choose(false, false));
    }
}
