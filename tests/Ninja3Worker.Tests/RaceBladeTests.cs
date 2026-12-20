using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceBladeTests
{
    [Fact]
    public void ThreeAlignedBladesMustStillBeAheadAndInsideTheCaveSection()
    {
        using var row = DrawRow();
        Assert.False(RaceBlades.IsCaveRow(row, 444));
        Assert.True(RaceBlades.IsCaveRow(row, 445));
        Assert.True(RaceBlades.IsCaveRow(row, 457));
        Assert.False(RaceBlades.IsCaveRow(row, 458));
        using var behind = DrawRow(left: 210);
        Assert.False(RaceBlades.IsCaveRow(behind, 454));
        using var pair = DrawRow(count: 2);
        Assert.False(RaceBlades.IsCaveRow(pair, 450));
    }

    [Fact]
    public void GoldUnevenSpacingDifferentHeightsAndMissingDarkEdgesDoNotMatch()
    {
        using var gold = DrawRow(gold: true);
        using var spacing = DrawRow(spacing: 65);
        using var staggered = DrawRow(rise: 55);
        using var flat = DrawRow(edge: false);
        foreach (var image in new[] { gold, spacing, staggered, flat })
            Assert.False(RaceBlades.IsCaveRow(image, 450));
    }

    [Fact]
    public void EachRowNeedsALiveApproachAndOnlyASubmittedPairSuppressesTheRetry()
    {
        using var first = DrawRow(950);
        using var far = DrawRow(920);
        using var near = DrawRow(712);
        using var clear = DrawRow(count: 0);
        var course = new RaceBladeApproach();
        long start = Qpc.Now;
        long At(int ms) => start + Qpc.Milliseconds(ms);
        bool Read(Mat frame, int x, int ms, bool ground = true) =>
            course.Read(frame, x, At(ms), visible: true, grounded: ground);

        Assert.True(Read(first, 445, 0, false));
        Assert.True(course.WantsJump);
        Assert.True(Read(first, 445, 40, false));
        Assert.True(course.WantsJump);
        course.Submitted(445, At(40));
        Assert.True(Read(near, 446, 180));
        Assert.False(course.WantsJump);
        Assert.True(Read(clear, 448, 950));
        Assert.False(course.WantsJump);
        Assert.True(Read(far, 449, 1470));
        Assert.False(course.WantsJump);
        Assert.True(Read(near, 450, 1690, false));
        Assert.False(course.WantsJump);
        Assert.True(Read(near, 450, 1760));
        Assert.True(course.WantsJump);
        course.Submitted(450, At(1760));
        Assert.True(Read(near, 451, 2650));
        Assert.False(course.WantsJump);
        Assert.True(Read(far, 452, 3200));
        Assert.False(course.WantsJump);
        Assert.True(Read(near, 453, 3540));
        Assert.True(course.WantsJump);
        course.Submitted(453, At(3540));
        Assert.False(Read(clear, 458, 4000));
        Assert.False(course.Active);
    }

    [Fact]
    public void MissingObscuredAndRepeatedFramesNeverGrantAFreshPair()
    {
        using var row = DrawRow();
        var course = new RaceBladeApproach();
        long now = Qpc.Now;
        Assert.False(course.Read(row, 447, now, false, true));
        Assert.True(course.Read(row, 447, now, true, true));
        Assert.True(course.WantsJump);
        Assert.True(course.Read(row, 447, now, true, true));
        Assert.False(course.WantsJump);
        Assert.True(course.Read(row, 0, now + Qpc.Milliseconds(105), true, true));
        Assert.False(course.WantsJump);
        Assert.True(course.Read(row, 448, now + Qpc.Milliseconds(157), false, true));
        Assert.False(course.WantsJump);
        Assert.False(course.Read(row, 448, now + Qpc.Milliseconds(358), false, true));
        Assert.False(course.Active);
        Assert.True(course.Read(row, 452, now + Qpc.Milliseconds(400), true, true));
        Assert.True(course.WantsJump);
        course.Reset();
        Assert.False(course.Active);
        Assert.False(course.WantsJump);
    }

    private static Mat DrawRow(int left = 650, int count = 3, int spacing = 79,
        int rise = 0, bool gold = false, bool edge = true)
    {
        var image = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(117, 93, 64, 255));
        var face = gold ? new Scalar(255, 228, 185, 255) : new Scalar(224, 223, 228, 255);
        for (int i = 0; i < count; i++)
        {
            int x = left + spacing * i, y = 354 + rise * i;
            Cv2.Rectangle(image, new Rect(x, y, 9, 100), face, -1);
            if (edge) Cv2.Rectangle(image, new Rect(x + 9, y, 9, 100), Scalar.Black, -1);
        }
        return image;
    }

    private static readonly (string Name, int Progress, bool Ahead)[] Frames =
    [
        ("before", 445, false), ("185-early", 445, true), ("landing", 447, true),
        ("first", 447, true), ("second", 451, true), ("third", 452, true),
        ("past", 453, false), ("clear", 455, false), ("coins", 457, false),
        ("29-early", 446, true), ("29-second", 450, true), ("29-near", 454, true),
        ("29-past", 455, false), ("29-after", 458, false), ("gold", 725, false),
        ("45-pad", 444, false), ("45-entry", 444, true), ("45-ground", 445, true),
        ("45-far", 449, true), ("45-near", 451, true), ("45-tail", 453, false),
        ("45-third", 454, true), ("46-entry", 444, true)
    ];

    [LocalReplay]
    public void LandingAndAllThreeRowsAreDistinctFromSpringsSpentBladesAndRewards()
    {
        foreach (var (name, progress, ahead) in Frames)
        {
            using var image = Cv2.ImRead(PathTo(name));
            using var rgba = image.CvtColor(ColorConversionCodes.BGR2RGBA);
            Assert.Equal(progress, RaceSprings.ProgressX(rgba));
            Assert.True(ahead == RaceBlades.IsCaveRow(rgba, progress), $"blade-{name} at x{progress}");
            if (!ahead)
                Assert.False(RaceBlades.IsCaveRow(rgba, 450), $"blade-{name} with an in-range pointer");
        }
    }

    private static string PathTo(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "worker/Ninja3Worker.csproj")))
                return Path.Combine(dir.FullName, "tests/fixtures/evidence/2026-12-19/race-152", $"blade-{name}.png");
        return "";
    }

    private sealed class LocalReplayAttribute : FactAttribute
    {
        public LocalReplayAttribute()
        {
            if (Frames.Any(frame => !File.Exists(PathTo(frame.Name))))
                Skip = "需要 152 和 185 多人竞速洞窟刀刺实拍。";
        }
    }
}
