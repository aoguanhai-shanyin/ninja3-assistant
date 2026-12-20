using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RacePierTests
{
    private static readonly Scalar Water = new(10, 174, 217, 255);

    [Theory]
    [InlineData(60)]
    [InlineData(120)]
    public void OnlyAnOccludedContinuousPierMayCancelAPit(int width)
    {
        using var pier = Pier();
        long t = Qpc.Now;
        using var race = new RaceAvoidance(multiplayer: true);
        using var other = new RaceAvoidance();
        Assert.Null(other.Dodge(pier, [], t));
        Assert.True(other.RaceGapAhead);
        Assert.Null(race.Dodge(pier, [], t));
        Assert.False(race.RaceGapAhead);
        Assert.Null(race.Dodge(pier, [], t + Qpc.Milliseconds(40)));

        // A real break has uninterrupted water through the deck.
        Cv2.Rectangle(pier, new Rect(700, 350, width, 230), Water, -1);
        Assert.Null(race.Dodge(pier, [], t + Qpc.Milliseconds(80)));
        Assert.True(race.RaceGapAhead);
        Assert.Equal(new ScreenPoint(1090, 630), race.Dodge(pier, [], t + Qpc.Milliseconds(120)));
        Assert.Equal("pit", race.LastDodge);
    }

    [Fact]
    public void AVisibleBombOnThePierStillNeedsADuck()
    {
        using var pier = Pier();
        using var race = new RaceAvoidance(multiplayer: true);
        long t = Qpc.Now;
        WeekendPeak[] peaks = [new("bomb", new Rect(725, 365, 38, 55), .98f)];
        Assert.Null(race.Dodge(pier, peaks, t));
        Assert.Equal(new ScreenPoint(190, 630), race.Dodge(pier, peaks, t + Qpc.Milliseconds(50)));
        Assert.Equal("bomb", race.LastDodge);
    }

    private static Mat Pier()
    {
        var image = new Mat(720, 1280, MatType.CV_8UC4, Water);
        Cv2.Rectangle(image, new Rect(0, 480, 1280, 38), new Scalar(0, 42, 57, 255), -1);
        Cv2.Rectangle(image, new Rect(0, 480, 1280, 23), new Scalar(4, 84, 103, 255), -1);
        Cv2.Rectangle(image, new Rect(700, 320, 60, 270), new Scalar(31, 125, 160, 255), -1);
        return image;
    }

    [LocalReplay]
    public void PalmAndControlShadowsDoNotTurnPlanksIntoGaps()
    {
        using var race = new RaceAvoidance(multiplayer: true);
        long at = Qpc.Now;
        foreach (string name in new[] { "175449-376", "175517-224", "175517-491" })
        {
            using var rgba = Read(name);
            race.Dodge(rgba, [], at += Qpc.Milliseconds(100));
            Assert.False(race.RaceGapAhead, name);
        }
    }

    [LocalReplay]
    public void ActualGapsBetweenIslandsStillRequestAJump()
    {
        using var race = new RaceAvoidance(multiplayer: true);
        long at = Qpc.Now;
        foreach (string name in new[] { "173219-799", "154209-728" })
        {
            using var rgba = Read(name);
            race.Dodge(rgba, [], at += Qpc.Milliseconds(100));
            Assert.True(race.RaceGapAhead, name);
        }
    }

    private static Mat Read(string name)
    {
        using var image = Cv2.ImRead(PathTo(name));
        return image.CvtColor(ColorConversionCodes.BGR2RGBA);
    }

    private static string PathTo(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "worker/Ninja3Worker.csproj")))
                return Path.Combine(dir.FullName, "tests/fixtures/evidence/2026-12-19/race-152", $"pier-{name}.png");
        return "";
    }

    private sealed class LocalReplayAttribute : FactAttribute
    {
        public LocalReplayAttribute()
        {
            string[] names = ["175449-376", "175517-224", "175517-491", "173219-799", "154209-728"];
            if (names.Any(name => !File.Exists(PathTo(name))))
                Skip = "需要 152 海边栈桥和悬空断面实拍。";
        }
    }
}
