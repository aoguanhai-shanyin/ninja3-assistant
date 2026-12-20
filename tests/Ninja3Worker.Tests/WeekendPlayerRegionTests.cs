using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WeekendPlayerRegionTests
{
    private static readonly Scalar Amber = new(228, 150, 30, 255);

    [Fact]
    public void ForegroundBoundsRespectPaddedRowsAndOddEdges()
    {
        using var storage = new Mat(429, 607, MatType.CV_8UC1, Scalar.White);
        using var mask = storage.SubMat(new Rect(5, 0, 579, 429));
        mask.SetTo(Scalar.Black);
        Assert.Equal(default(Rect), RaceAvoidance.PlayerRegion(mask));
        Cv2.Rectangle(mask, new Rect(151, 131, 6, 2), Scalar.White, -1);
        Assert.Equal(new Rect(150, 130, 8, 4), RaceAvoidance.PlayerRegion(mask));
        mask.Set(428, 578, (byte)255);
        Assert.Equal(new Rect(150, 130, 429, 299), RaceAvoidance.PlayerRegion(mask));
        mask.Set(0, 0, (byte)255);
        Assert.Equal(new Rect(0, 0, 579, 429), RaceAvoidance.PlayerRegion(mask));
    }

    [Fact]
    public void MovingAndMissingBarsPreserveCoordinatesAndLastPosition()
    {
        using var storage = new Mat(720, 1302, MatType.CV_8UC4, Scalar.Black);
        using var frame = storage.SubMat(new Rect(11, 0, 1280, 720));
        using var tracker = new RaceAvoidance();
        foreach (var bar in new[] { new Rect(371, 291, 6, 2), new Rect(220, 161, 30, 5),
                     new Rect(794, 587, 6, 2), new Rect(442, 296, 10, 2) })
        {
            Cv2.Rectangle(frame, bar, Amber, -1);
            var expected = new ScreenPoint(bar.X + 14, bar.Y);
            Assert.Equal(expected, tracker.ReadPlayer(frame));
            frame.SetTo(Scalar.Black);
            Assert.Equal(expected, tracker.ReadPlayer(frame));
        }
        foreach (var invalid in new[] { new Rect(300, 160, 6, 2), new Rect(300, 588, 6, 2),
                     new Rect(300, 200, 5, 2), new Rect(300, 201, 6, 1),
                     new Rect(300, 300, 31, 5), new Rect(300, 300, 10, 6) })
        {
            Cv2.Rectangle(frame, invalid, Amber, -1);
            Assert.Equal(new ScreenPoint(456, 296), tracker.ReadPlayer(frame));
            frame.SetTo(Scalar.Black);
        }
    }

    [Theory]
    [InlineData(299, 4, true)]
    [InlineData(299, 5, false)]
    [InlineData(302, 4, true)]
    [InlineData(302, 5, false)]
    public void DarkRowsAreReadOutsideTheCroppedMask(int row, int bright, bool accepted)
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        using var tracker = new RaceAvoidance();
        Cv2.Rectangle(frame, new Rect(400, 300, 10, 2), Amber, -1);
        Cv2.Rectangle(frame, new Rect(400, row, bright, 1), Scalar.White, -1);
        Assert.Equal(accepted ? new ScreenPoint(414, 300) : new ScreenPoint(600, 350), tracker.ReadPlayer(frame));
    }

    [Fact]
    public void EqualCostsUseTheFirstOriginalFullMaskLabel()
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        using var tracker = new RaceAvoidance();
        Cv2.Rectangle(frame, new Rect(545, 349, 10, 2), Amber, -1);
        Cv2.Rectangle(frame, new Rect(627, 351, 10, 2), Amber, -1);
        using var roi = frame.SubMat(new Rect(220, 160, 580, 430));
        using var mask = new Mat();
        using var labels = new Mat();
        using var stats = new Mat();
        using var centers = new Mat();
        RaceAvoidance.PlayerMask(roi, mask, false);
        Assert.Equal(3, Cv2.ConnectedComponentsWithStats(mask, labels, stats, centers));
        var first = new ScreenPoint(220 + stats.At<int>(1, 0) + 14, 160 + stats.At<int>(1, 1));
        Assert.Equal(first, tracker.ReadPlayer(frame));
    }

    [Fact]
    public void BrawlKeepsItsLimeBarsWiderLimitsAndHorizontalDistanceCheck()
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        using var tracker = new RaceAvoidance(brawl: true);
        var lime = new Scalar(170, 205, 45, 255);
        Cv2.Rectangle(frame, new Rect(410, 117, 56, 10), lime, -1);
        Assert.Equal(new ScreenPoint(431, 117), tracker.ReadPlayer(frame));
        frame.SetTo(Scalar.Black);
        Cv2.Rectangle(frame, new Rect(650, 189, 56, 10), lime, -1);
        Assert.Equal(new ScreenPoint(431, 117), tracker.ReadPlayer(frame));
    }

    private static readonly Scalar Sky = new(45, 160, 206, 255);

    private static void DrawBar(Mat frame, int x, int y)
    {
        Cv2.Rectangle(frame, new Rect(x, y, 50, 10), Scalar.Black, -1);
        Cv2.Rectangle(frame, new Rect(x + 1, y + 1, 48, 8), new Scalar(217, 245, 70, 255), -1);
    }

    [Fact]
    public void OnlyMultiplayerUsesOneUnambiguousHealthBarBeforeTheAmberFallback()
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, Sky);
        using var multiplayer = new RaceAvoidance(multiplayer: true);
        using var normal = new RaceAvoidance();
        using var brawl = new RaceAvoidance(brawl: true, multiplayer: true);
        using var camera = new RaceAvoidance(cameraTerrain: true, multiplayer: true);
        Cv2.Rectangle(frame, new Rect(450, 401, 16, 8), Scalar.Black, -1);
        Cv2.Rectangle(frame, new Rect(452, 403, 12, 4), Amber, -1);
        DrawBar(frame, 690, 321);
        Assert.Equal(new ScreenPoint(714, 321), multiplayer.ReadPlayer(frame));
        Assert.Equal(new ScreenPoint(466, 403), normal.ReadPlayer(frame));
        Assert.Equal(new ScreenPoint(473, 403), brawl.ReadPlayer(frame));
        Assert.Equal(new ScreenPoint(600, 350), camera.ReadPlayer(frame));

        DrawBar(frame, 270, 211);
        Assert.Null(RaceAvoidance.FindRaceHealthBar(frame));
        Assert.Equal(new ScreenPoint(466, 403), multiplayer.ReadPlayer(frame));
        Cv2.Rectangle(frame, new Rect(220, 160, 580, 200), Sky, -1);
        multiplayer.Reset();
        Assert.Equal(new ScreenPoint(466, 403), multiplayer.ReadPlayer(frame));
    }

    [Theory]
    [InlineData(174, 110)]
    [InlineData(850, 585)]
    public void SparseSeedsCanVerifyBordersOutsideTheSearchGridOnPaddedRows(int left, int top)
    {
        using var storage = new Mat(720, 1302, MatType.CV_8UC4, Sky);
        using var frame = storage.SubMat(new Rect(9, 0, 1280, 720));
        DrawBar(frame, left, top);
        Assert.Equal(new ScreenPoint(left + 24, top), RaceAvoidance.FindRaceHealthBar(frame));
        using var shortFrame = frame.SubMat(new Rect(0, 0, 800, 450));
        Assert.Null(RaceAvoidance.FindRaceHealthBar(shortFrame));
        using var gray = frame.CvtColor(ColorConversionCodes.RGBA2GRAY);
        Assert.Null(RaceAvoidance.FindRaceHealthBar(gray));
    }

    [Fact]
    public void CoreAllowsOneBrightStreakButRequiresBothHorizontalEdgesAndTheRightSide()
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, Sky);
        DrawBar(frame, 690, 321);
        Cv2.Rectangle(frame, new Rect(710, 322, 2, 8), Scalar.White, -1);
        Assert.Equal(new ScreenPoint(714, 321), RaceAvoidance.FindRaceHealthBar(frame));
        Cv2.Rectangle(frame, new Rect(710, 322, 6, 8), Scalar.White, -1);
        Assert.Null(RaceAvoidance.FindRaceHealthBar(frame));
        foreach (var missing in new[] { new Rect(690, 321, 50, 1), new Rect(690, 330, 50, 1),
                     new Rect(739, 321, 1, 10) })
        {
            DrawBar(frame, 690, 321);
            Cv2.Rectangle(frame, missing, Sky, -1);
            Assert.Null(RaceAvoidance.FindRaceHealthBar(frame));
        }
    }

    private static readonly (string Name, ScreenPoint? Bar)[] Captures =
    [
        ("race-152/bar-145716-553", new ScreenPoint(348, 339)),
        ("race-152/bar-145817-594", new ScreenPoint(329, 135)),
        ("race-152/bar-145819-021", new ScreenPoint(365, 190)),
        ("race-152/bar-145642-116", null), // Lit window
        ("weekend-185/bar-143716-712", new ScreenPoint(694, 295)),
        ("weekend-185/bar-143748-248", new ScreenPoint(396, 229)),
        ("weekend-185/bar-145109-214", new ScreenPoint(694, 246)),
        ("weekend-185/bar-144710-875", new ScreenPoint(845, 325)),
        ("weekend-185/bar-143945-733", null), // Placement text
        ("weekend-185/bar-144810-577", null), // Projectile
        ("weekend-185/bar-144710-522", null), // Glare obscures the outline
    ];

    [RaceBars]
    public void RecordedRaceBarsSurviveHitEffectsAndNearbyPlayers()
    {
        using var tracker = new RaceAvoidance(multiplayer: true);
        foreach (var (name, expected) in Captures)
        {
            using var bgr = Cv2.ImRead(CapturePath(name));
            using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
            var found = RaceAvoidance.FindRaceHealthBar(rgba);
            Assert.True(expected == found, $"{name} expected {expected}, got {found}");
            if (expected is { } bar) Assert.Equal(bar, tracker.ReadPlayer(rgba));
        }
    }

    private static string CapturePath(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "worker/Ninja3Worker.csproj")))
                return Path.Combine(dir.FullName, "tests/fixtures/evidence/2026-12-19", name + ".png");
        return "";
    }

    private sealed class RaceBarsAttribute : FactAttribute
    {
        public RaceBarsAttribute()
        {
            if (Captures.Any(c => !File.Exists(CapturePath(c.Name))))
                Skip = "需要 152 和 185 多人竞速血条实拍。";
        }
    }
}
