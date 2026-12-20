using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceSpringApproachTests
{
    [Fact]
    public void CaveStepCanScrollOffTheLeftBeforeThePointerAdvances()
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(176, 135, 70, 255));
        Cv2.Rectangle(frame, new Rect(0, 395, 1280, 325), new Scalar(28, 16, 13, 255), -1);
        Assert.Equal(SpringSection.None, RaceSprings.Section(frame, 425, SpringSection.None, true));

        Cv2.Rectangle(frame, new Rect(0, 335, 1280, 60), new Scalar(108, 64, 49, 255), -1);
        Assert.Equal(SpringSection.None, RaceSprings.Section(frame, 424, SpringSection.None, true));
        Assert.Equal(SpringSection.Cave, RaceSprings.Section(frame, 425, SpringSection.None, true));
        Assert.Equal(SpringSection.Cave, RaceSprings.Section(frame, 425, SpringSection.Cave, true));

        Cv2.Rectangle(frame, new Rect(0, 0, 300, 480), new Scalar(176, 135, 70, 255), -1);
        Assert.Equal(SpringSection.None, RaceSprings.Section(frame, 425, SpringSection.None, true));
    }

    [Theory]
    [InlineData(428, 1240, false, false, false)]
    [InlineData(429, 904, false, false, false)]
    [InlineData(431, 584, false, false, false)]
    [InlineData(429, 240, false, true, false)]
    [InlineData(426, 368, false, false, true)]
    [InlineData(425, 664, true, false, true)]
    [InlineData(425, 664, false, false, false)]
    [InlineData(427, 504, false, false, false)]
    public void CaveStepTracksTheVisibleLedge(int progress, int face, bool rising, bool blocked, bool walk)
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(176, 135, 70, 255));
        Cv2.Rectangle(frame, new Rect(face, 260, 1280 - face, 55), new Scalar(108, 64, 49, 255), -1);
        Cv2.Rectangle(frame, new Rect(face, 315, 1280 - face, 405), new Scalar(28, 16, 13, 255), -1);
        if (rising)
            Cv2.Line(frame, new Point(335, 170), new Point(469, 222), Scalar.Black, 17);
        if (blocked)
            Cv2.Circle(frame, new Point(face - 68, 414), 35, Scalar.White, -1);

        var section = RaceSprings.Section(frame, progress, SpringSection.None, confirmed: true);
        Assert.Equal(walk ? SpringSection.Cave : SpringSection.None, section);
        Assert.Equal(!walk, section == SpringSection.None && RaceSprings.BeforeCaveStep(frame, progress));
        Assert.Equal(SpringSection.Cave, RaceSprings.Section(frame, 432, SpringSection.None, true));
        Assert.Equal(SpringSection.Cave, RaceSprings.Section(frame, 429, SpringSection.Cave, true));
    }

    [Theory]
    [InlineData("coins", 422, true)]
    [InlineData("air", 425, true)]
    [InlineData("clear", 426, true)]
    [InlineData("mountain", 425, false)]
    [InlineData("bamboo", 425, false)]
    [InlineData("sea", 425, false)]
    public void OnlyTheApproachToTheSecondCaveStepNeedsAJump(string name, int progress, bool expected)
    {
        // Restore only the background samples used by CaveShare.
        using var frame = TestFrames.Read("RaceTerrain", "step-" + name, new Rect(0, 0, 80, 26));
        var rows = frame.AsRows<Vec4b>();
        for (int y = 0; y < 26; y++)
            for (int x = 0; x < 80; x++)
                rows[124 + 12 * y][135 + 12 * x] = rows[y][x];
        Assert.Equal(expected, RaceSprings.BeforeCaveStep(frame, progress));
        Assert.False(RaceSprings.BeforeCaveStep(frame, 421));
        Assert.False(RaceSprings.BeforeCaveStep(frame, 428));
    }

    [Fact]
    public void LightningHidesTheCaveButDoesNotMoveTheCrestEarlier()
    {
        using var first = Load(185, "150653-985");
        using var second = Load(185, "150654-162");
        using var before = Load(185, "150654-751");
        using var crest = Load(185, "150654-935");
        var approach = new RaceSpringApproach();
        long start = Qpc.Now;
        SpringSection Read(Mat image, int ms) =>
            approach.Read(image, SpringSection.None, false, start + Qpc.Milliseconds(ms));

        Assert.Equal(SpringSection.None, RaceSprings.Read(crest));
        Assert.Equal(SpringSection.None, Read(first, 0));
        Assert.Equal(SpringSection.None, Read(second, 177));
        Assert.Equal(SpringSection.None, Read(before, 766));
        Assert.Equal(427, approach.Progress);
        Assert.Equal(SpringSection.Cave, Read(crest, 950));
        Assert.Equal(428, approach.Progress);
        Assert.Equal(SpringSection.None, Read(crest, 8178));
    }

    [Fact]
    public void NinjutsuHidesTheBambooButOnlyTheLiveBackWallMarkerCanStartTheWalk()
    {
        using var top = Load(152, "150817-633");
        using var first = Load(152, "150819-291");
        using var second = Load(152, "150819-532");
        using var cutscene = Load(152, "150820-967");
        using var wall = Load(152, "150824-681");
        var approach = new RaceSpringApproach();
        long start = Qpc.Now;
        SpringSection Read(Mat image, int ms, bool obscured = false) =>
            approach.Read(image, SpringSection.None, obscured, start + Qpc.Milliseconds(ms));

        Assert.Equal(SpringSection.None, RaceSprings.Read(wall));
        Assert.Equal(SpringSection.None, Read(top, 0));
        Assert.Equal(SpringSection.None, Read(first, 1658));
        Assert.Equal(SpringSection.None, Read(second, 1899));
        Assert.Equal(SpringSection.None, Read(cutscene, 3334));
        Assert.Equal(0, approach.Progress);
        Assert.Equal(SpringSection.BambooLast, Read(wall, 7048, obscured: true));
        Assert.Equal(725, approach.Progress);
        approach.Reset();
        Assert.Equal(SpringSection.None, Read(wall, 7100, obscured: true));
    }

    [Fact]
    public void AnIsolatedFlashOrWidelySpacedMapSamplesCannotStartTheWalk()
    {
        using var first = Load(185, "150653-985");
        using var second = Load(185, "150654-162");
        using var crest = Load(185, "150654-935");
        var approach = new RaceSpringApproach();
        long start = Qpc.Now;
        foreach (var (image, ms) in new[] { (crest, 0), (first, 100), (second, 601), (crest, 800) })
            Assert.Equal(SpringSection.None, approach.Read(image, SpringSection.None, false, start + Qpc.Milliseconds(ms)));
    }

    [Fact]
    public void EarlyCaveWalkStartsBeforeTheHorizontalLauncherAndLastsPastTheSlopedPad()
    {
        using var before = Load(152, "174807-061");
        using var start = Load(152, "174807-351");
        using var launch = Load(152, "174809-724");
        using var slope = Load(152, "174810-629");
        using var wall = Load(152, "174810-939");
        using var black = Load(152, "174811-874");
        Assert.Equal(SpringSection.None, RaceSprings.Read(before));
        Assert.Equal(SpringSection.Cave, RaceSprings.Read(start));
        Assert.Equal(SpringSection.Cave, RaceSprings.Read(launch));
        Assert.Equal(SpringSection.Cave, RaceSprings.Read(slope));
        Assert.Equal(SpringSection.Cave, RaceSprings.Read(wall, SpringSection.Cave));
        Assert.Equal(SpringSection.Cave, RaceSprings.Read(black, SpringSection.Cave));
        Assert.Equal(SpringSection.None, RaceSprings.Read(black));
        using var inside = Load(152, "174813-374");
        Assert.Equal(405, RaceSprings.ProgressX(inside));
        Assert.Equal(SpringSection.Cave, RaceSprings.Read(inside, SpringSection.Cave));
        Assert.Equal(SpringSection.None, RaceSprings.Read(inside));
        var approach = new RaceSpringApproach();
        Assert.Equal(SpringSection.Cave, approach.Read(inside, SpringSection.Cave, false));
        Assert.Equal(SpringSection.None, approach.Read(inside, SpringSection.None, false));
    }

    [Fact]
    public void EarlyCaveVariantsExitOnClearGroundAndNeverStopTheSeaOrMountainCourse()
    {
        foreach (var name in new[] { "170111-295", "170113-115", "170114-656", "170115-705",
            "151458-742", "151459-678", "151500-149" })
        {
            using var frame = Load(152, name);
            Assert.True(RaceSprings.Read(frame) == SpringSection.Cave, name);
        }
        foreach (var name in new[] { "170116-219", "151501-087", "154205-129", "154206-478",
            "175926-304", "175929-538" })
        {
            using var frame = Load(152, name);
            Assert.True(RaceSprings.Read(frame) == SpringSection.None, name);
        }
    }

    [Fact]
    public void FirstCaveAndLaterStepHaveSeparateApproaches()
    {
        var cave = new Scalar(148, 108, 61, 255);
        using var sample = new Mat(720, 1280, MatType.CV_8UC4, cave);
        Assert.Equal(SpringSection.None, RaceSprings.Section(sample, 383, SpringSection.None));
        Assert.Equal(SpringSection.Cave, RaceSprings.Section(sample, 384, SpringSection.None));
        Assert.Equal(SpringSection.Cave, RaceSprings.Section(sample, 401, SpringSection.Cave));
        Assert.Equal(SpringSection.None, RaceSprings.Section(sample, 402, SpringSection.Cave, true));
        Assert.Equal(SpringSection.None, RaceSprings.Section(sample, 425, SpringSection.Cave, true));
        sample.SetTo(new Scalar(14, 160, 211, 255));
        Assert.Equal(SpringSection.None, RaceSprings.Section(sample, 397, SpringSection.None));
        sample.SetTo(Scalar.Black);
        Assert.Equal(SpringSection.None, RaceSprings.Section(sample, 397, SpringSection.None));
        Assert.Equal(SpringSection.Cave, RaceSprings.Section(sample, 397, SpringSection.Cave));
    }

    [Fact]
    public void StopBeforeAWeaponDashCanCarryTheRunnerOverTheFirstBambooLauncher()
    {
        using var approach = Load(152, "182746-083");
        using var pause = Load(152, "182746-382");
        using var dash = Load(152, "182747-245");
        using var pad = Load(152, "182748-927");
        Assert.Equal(694, RaceSprings.ProgressX(approach));
        Assert.Equal(SpringSection.BambooFirst, RaceSprings.Read(approach));
        Assert.Equal(696, RaceSprings.ProgressX(pause));
        Assert.Equal(SpringSection.BambooFirst, RaceSprings.Read(pause));
        Assert.Equal(SpringSection.BambooFirst, RaceSprings.Read(dash));
        Assert.Equal(SpringSection.BambooFirst, RaceSprings.Read(pad));
    }

    [Fact]
    public void BambooApproachCoversTheFirstActionableFrameAfterAutomaticFlight()
    {
        using var before = Load(152, "183645-602");
        using var lowerBound = Load(152, "183646-073");
        using var recovery = Load(152, "150811-433");
        using var flight = Load(152, "183646-535");
        using var attack = Load(152, "183646-775");
        Assert.Equal(692, RaceSprings.ProgressX(before));
        Assert.Equal(SpringSection.None, RaceSprings.Read(before));
        Assert.Equal(693, RaceSprings.ProgressX(lowerBound));
        Assert.Equal(SpringSection.BambooFirst, RaceSprings.Read(lowerBound));
        Assert.Equal(694, RaceSprings.ProgressX(recovery));
        // An early return of the controls must work without a previous map lock.
        Assert.Equal(SpringSection.BambooFirst, new RaceSpringApproach().Read(
            recovery, SpringSection.None, obscured: false));
        Assert.Equal(695, RaceSprings.ProgressX(flight));
        Assert.Equal(SpringSection.BambooFirst, RaceSprings.Read(flight));
        Assert.Equal(697, RaceSprings.ProgressX(attack));
        Assert.Equal(SpringSection.BambooFirst, RaceSprings.Read(attack));
    }

    private static Mat Load(int instance, string stamp) =>
        TestFrames.ReadSpring($"{instance}-{stamp}");
}
