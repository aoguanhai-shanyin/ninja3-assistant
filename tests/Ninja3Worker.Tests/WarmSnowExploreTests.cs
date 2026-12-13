using Xunit;

namespace Ninja3Worker;

public sealed class WarmSnowExploreTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public void ClaimingDailiesStopsOnlyTheDailyMode(bool claimed, bool explore, bool leaves) =>
        Assert.Equal(leaves, WarmSnowDaily.LeaveAfterDaily(claimed, explore));

    [Theory]
    [InlineData(false, 900001, 0, 0, true)]
    [InlineData(false, 0, 18, 1, true)]
    [InlineData(true, 900001, 18, 5, false)]
    [InlineData(true, 3600001, 18, 5, true)]
    [InlineData(true, 0, 32, 11, true)]
    [InlineData(true, 0, 0, 12, true)]
    public void ExploreExtendsButDoesNotRemoveSafeBudget(bool explore, int elapsed, int rooms, int rounds, bool stopped) =>
        Assert.Equal(stopped, WarmSnowDaily.BudgetReached(Qpc.Milliseconds(elapsed), rooms, rounds, explore));
    [Theory]
    [InlineData("185-book-refresh-disabled.png", false, 315)]
    [InlineData("185-book-refresh-enabled.png", true, 772)]
    [InlineData("185-book-defense.jpg", false, 315)]
    [InlineData("185-book-confirmed.jpg", true, 640)]
    public void BookConfirmRequiresTheActualEnabledLearnButton(string fixture, bool enabled, int x)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "worker", "Ninja3Worker.csproj")))
            root = root.Parent ?? throw new DirectoryNotFoundException();
        var path = Path.Combine(root.FullName, "tests/fixtures/warm-snow", fixture);
        if (!File.Exists(path)) return;
        using var bgr = OpenCvSharp.Cv2.ImRead(path);
        using var frame = new OpenCvSharp.Mat();
        OpenCvSharp.Cv2.CvtColor(bgr, frame, OpenCvSharp.ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(Path.Combine(root.FullName, "assets"), warmSnow: true);
        var page = reader.ReadWarmSnowRun(frame, 3, 3, false, explore: true);
        Assert.Equal(enabled ? WarmSnowRunStage.BookConfirm : WarmSnowRunStage.BookSelect, page.Stage);
        if (enabled || fixture.Contains("refresh"))
            Assert.InRange(page.Point!.Value.X, x - 6, x + 6);
    }

    [Fact]
    public void RefinementLayoutUsesThePickupHandRatherThanTheBowl()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "worker", "Ninja3Worker.csproj")))
            root = root.Parent ?? throw new DirectoryNotFoundException();
        var path = Path.Combine(root.FullName, "tests/fixtures/warm-snow/185-relic-refine-and-pickup.png");
        if (!File.Exists(path)) return;
        using var bgr = OpenCvSharp.Cv2.ImRead(path);
        using var frame = new OpenCvSharp.Mat();
        OpenCvSharp.Cv2.CvtColor(bgr, frame, OpenCvSharp.ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(Path.Combine(root.FullName, "assets"), navigation: true, warmSnow: true);
        var page = reader.ReadWarmSnowFrame(frame, 3, 3, false, preferCombat: true, explore: true).Run;
        Assert.Equal(WarmSnowRunStage.RelicLoot, page.Stage);
        Assert.InRange(page.Point!.Value.X, 754, 770);
        Assert.InRange(page.Point!.Value.Y, 498, 515);
        var skipped = reader.ReadWarmSnowFrame(frame, 3, 3, false, preferCombat: true, explore: true, skipRoomRelic: true).Run;
        Assert.NotEqual(WarmSnowRunStage.RelicLoot, skipped.Stage);
    }

    [Fact]
    public void TalentUpgradePopupMayObscureReturnButNotTheTalentPanel()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "worker", "Ninja3Worker.csproj")))
            root = root.Parent ?? throw new DirectoryNotFoundException();
        var path = Path.Combine(root.FullName, "tests/fixtures/warm-snow/185-talent-popup-over-return.png");
        if (!File.Exists(path)) return;
        using var bgr = OpenCvSharp.Cv2.ImRead(path);
        using var frame = new OpenCvSharp.Mat();
        OpenCvSharp.Cv2.CvtColor(bgr, frame, OpenCvSharp.ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(Path.Combine(root.FullName, "assets"), navigation: true, warmSnow: true);
        var page = reader.ReadWarmSnowDaily(frame);
        Assert.Equal(WarmSnowPanel.Talents, page.Panel);
        Assert.Null(page.Next);
        Assert.Equal(WarmSnowTalentFlow.DismissPoint, WarmSnowReturnFlow.FindReturn(page));
    }

    [Theory]
    [InlineData(false, 0, 1, false)]
    [InlineData(false, 0, 2, false)]
    [InlineData(false, 0, 3, true)]
    [InlineData(false, 1, 1, false)]
    [InlineData(false, 1, 2, true)]
    [InlineData(false, 2, 1, true)]
    [InlineData(false, 3, 0, false)]
    [InlineData(false, null, 1, true)]
    [InlineData(true, 3, 4, false)]
    public void ConfirmTaskProgressOnlyNearTargetOrWhenBaselineIsUnknown(bool claimed, int? last, int visits, bool check) =>
        Assert.Equal(check, WarmSnowDaily.ShouldRecheckProgress(claimed, last, visits));

    [Fact]
    public void ExploreSelectsComboOnlyOnTheUnchosenPerkPage()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "worker", "Ninja3Worker.csproj")))
            root = root.Parent ?? throw new DirectoryNotFoundException();
        var fixture = Path.Combine(root.FullName, "data/evidence/2026-12-10/season-update");
        if (!File.Exists(Path.Combine(fixture, "third-school7.png"))) return;
        using var reader = new GameScreenReader(Path.Combine(root.FullName, "assets"), warmSnow: true);
        using var choices = OpenCvSharp.Cv2.ImRead(Path.Combine(fixture, "third-school7.png"));
        using var frame = new OpenCvSharp.Mat();
        OpenCvSharp.Cv2.CvtColor(choices, frame, OpenCvSharp.ColorConversionCodes.BGR2RGBA);
        var daily = reader.ReadWarmSnowRun(frame, 0, 0, false);
        var explore = reader.ReadWarmSnowRun(frame, 0, 0, false, explore: true);
        Assert.Equal(WarmSnowRunStage.ChooseSchool, daily.Stage);
        Assert.Equal(WarmSnowRunStage.ChooseSchool, explore.Stage);
        Assert.InRange(daily.Point!.Value.Y, 530, 580);
        Assert.InRange(explore.Point!.Value.Y, 342, 379);

        using var selected = OpenCvSharp.Cv2.ImRead(Path.Combine(fixture, "third-schoolconfirm.png"));
        OpenCvSharp.Cv2.CvtColor(selected, frame, OpenCvSharp.ColorConversionCodes.BGR2RGBA);
        var existing = reader.ReadWarmSnowRun(frame, 0, 0, false, explore: true);
        Assert.Equal(WarmSnowRunStage.SchoolSelected, existing.Stage);
        Assert.InRange(existing.Point!.Value.X, 1100, 1175);
    }
    [Fact]
    public void LitVesselRequiresGoldAndTealOnTheVerifiedTemplatePosition()
    {
        using var rgba = new OpenCvSharp.Mat(720, 1280, OpenCvSharp.MatType.CV_8UC4, OpenCvSharp.Scalar.All(0));
        var at = new ScreenPoint(922, 453);
        Assert.False(WarmSnowRunPage.ConfirmLitVessel(rgba, at));
        OpenCvSharp.Cv2.Rectangle(rgba, new OpenCvSharp.Rect(893, 411, 58, 85),
            new OpenCvSharp.Scalar(20, 80, 75, 255), thickness: -1);
        Assert.False(WarmSnowRunPage.ConfirmLitVessel(rgba, at));
        OpenCvSharp.Cv2.Rectangle(rgba, new OpenCvSharp.Rect(903, 445, 38, 19),
            new OpenCvSharp.Scalar(199, 153, 40, 255), thickness: -1);
        Assert.True(WarmSnowRunPage.ConfirmLitVessel(rgba, at));
        Assert.False(WarmSnowRunPage.ConfirmLitVessel(rgba, new(10, 16)));
    }

    [Fact]
    public void VivoLitVesselIsChestNotAStuckRoom()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "worker", "Ninja3Worker.csproj")))
            root = root.Parent ?? throw new DirectoryNotFoundException();
        var source = Path.Combine(root.FullName, "data/evidence/2026-12-13/daily-exploration/083020-snow185-0830-room.png");
        if (!File.Exists(source)) return;
        using var bgr = OpenCvSharp.Cv2.ImRead(source);
        using var frame = new OpenCvSharp.Mat();
        OpenCvSharp.Cv2.CvtColor(bgr, frame, OpenCvSharp.ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(Path.Combine(root.FullName, "assets"), warmSnow: true);
        var page = reader.ReadWarmSnowRun(frame, 3, 3, false, explore: true);
        Assert.Equal(WarmSnowRunStage.Chest, page.Stage);
        Assert.InRange(page.Point!.Value.X, 910, 933);
    }

    [Fact]
    public void FlickeringUnknownFramesDoNotRefreshTheNavigationWatchdog()
    {
        string confirmed = "";
        Assert.True(WarmSnowDaily.ConfirmTransition("SafeRoom", ref confirmed));
        for (int i = 0; i < 5; ++i)
        {
            Assert.False(WarmSnowDaily.ConfirmTransition("加载或未知", ref confirmed));
            Assert.False(WarmSnowDaily.ConfirmTransition("SafeRoom", ref confirmed));
        }
        Assert.True(WarmSnowDaily.ConfirmTransition("Portal", ref confirmed));
    }

    [Fact]
    public void NamedHealingPortalRecoversWhenOtherDoorIsClipped()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "worker", "Ninja3Worker.csproj")))
            root = root.Parent ?? throw new DirectoryNotFoundException();
        string source = Path.Combine(root.FullName, "tests/fixtures/warm-snow/185-healing-portal.png");
        if (!File.Exists(source)) return;
        using var reader = new GameScreenReader(Path.Combine(root.FullName, "assets"), navigation: true, warmSnow: true);
        using var bgr = OpenCvSharp.Cv2.ImRead(source);
        using var frame = new OpenCvSharp.Mat();
        OpenCvSharp.Cv2.CvtColor(bgr, frame, OpenCvSharp.ColorConversionCodes.BGR2RGBA);
        var page = reader.ReadWarmSnowFrame(frame, 3, 3, false, preferCombat: true, explore: true, skipRoomRelic: true, skipBlankPortal: true).Run;
        Assert.Equal(WarmSnowRunStage.Portal, page.Stage);
        Assert.InRange(page.Point!.Value.X, 306, 334);
        Assert.InRange(page.Point!.Value.Y, 367, 393);
        var daily = reader.ReadWarmSnowFrame(frame, 3, 3, false, preferCombat: true, explore: false, skipRoomRelic: true).Run;
        Assert.NotEqual(page.Point, daily.Point);
    }

    [Fact]
    public void UnopenedRestStatueIsApproachedOnlyDuringExploration()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "worker", "Ninja3Worker.csproj")))
            root = root.Parent ?? throw new DirectoryNotFoundException();
        string source = Path.Combine(root.FullName, "tests/fixtures/warm-snow/185-rest-statue.png");
        if (!File.Exists(source)) return;
        using var reader = new GameScreenReader(Path.Combine(root.FullName, "assets"), navigation: true, warmSnow: true);
        using var bgr = OpenCvSharp.Cv2.ImRead(source);
        using var frame = new OpenCvSharp.Mat();
        OpenCvSharp.Cv2.CvtColor(bgr, frame, OpenCvSharp.ColorConversionCodes.BGR2RGBA);
        var explore = reader.ReadWarmSnowFrame(frame, 3, 3, false, preferCombat: true, explore: true).Run;
        Assert.Equal(WarmSnowRunStage.RestStatueApproach, explore.Stage);
        Assert.InRange(explore.Point!.Value.X, 900, 930);
        var daily = reader.ReadWarmSnowFrame(frame, 3, 3, false, preferCombat: true).Run;
        Assert.Equal(WarmSnowRunStage.SafeRoom, daily.Stage);
    }

    [Theory]
    [InlineData("185-clear-guide", (int)WarmSnowRunStage.ClearGuide, 920, 955)]
    [InlineData("185-clear-confirm", (int)WarmSnowRunStage.ClearConfirm, 625, 655)]
    [InlineData("185-rest-statue", (int)WarmSnowRunStage.RestStatueApproach, 900, 930)]
    public void FinalGuideAndSettleModalUseDifferentVerifiedControls(string fixture, int stage, int x0, int x1)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "worker", "Ninja3Worker.csproj")))
            root = root.Parent ?? throw new DirectoryNotFoundException();
        var source = Path.Combine(root.FullName, "tests/fixtures/warm-snow", fixture + ".png");
        if (!File.Exists(source)) return;
        using var reader = new GameScreenReader(Path.Combine(root.FullName, "assets"), navigation: true, warmSnow: true);
        using var bgr = OpenCvSharp.Cv2.ImRead(source);
        using var frame = new OpenCvSharp.Mat();
        OpenCvSharp.Cv2.CvtColor(bgr, frame, OpenCvSharp.ColorConversionCodes.BGR2RGBA);
        var page = reader.ReadWarmSnowFrame(frame, 3, 3, false, preferCombat: true, explore: true).Run;
        Assert.Equal(stage, (int)page.Stage);
        Assert.InRange(page.Point!.Value.X, x0, x1);
    }

    [Theory]
    [InlineData("185-book-defense", true, (int)WarmSnowRunStage.BookSelect, 630, 650)]
    [InlineData("185-book-defense", false, (int)WarmSnowRunStage.BookSelect, 300, 330)]
    [InlineData("185-book-confirmed", true, (int)WarmSnowRunStage.BookConfirm, 630, 650)]
    public void DefenseChoiceIsScopedToUnconfirmedExploreBookSelection(string name, bool explore, int stage, int lo, int hi)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "worker", "Ninja3Worker.csproj")))
            root = root.Parent ?? throw new DirectoryNotFoundException();
        var source = Path.Combine(root.FullName, "tests/fixtures/warm-snow", name + ".jpg");
        if (!File.Exists(source)) return;
        using var reader = new GameScreenReader(Path.Combine(root.FullName, "assets"), warmSnow: true);
        using var bgr = OpenCvSharp.Cv2.ImRead(source);
        using var frame = new OpenCvSharp.Mat();
        OpenCvSharp.Cv2.CvtColor(bgr, frame, OpenCvSharp.ColorConversionCodes.BGR2RGBA);
        var result = reader.ReadWarmSnowRun(frame, 3, 3, false, explore: explore);
        Assert.Equal(stage, (int)result.Stage);
        Assert.InRange(result.Point!.Value.X, lo, hi);
    }
}
