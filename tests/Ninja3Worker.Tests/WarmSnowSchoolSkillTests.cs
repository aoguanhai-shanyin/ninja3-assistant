using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WarmSnowSchoolSkillTests : IDisposable
{
    private static readonly ScreenPoint SchoolButton = new(970, 535);
    private static readonly WarmSnowBattleControls Ready = new(true, new(188, 629), new(1093, 623),
        SchoolButton, SchoolReady: true);
    private static readonly WarmSnowBattleControls Cooling = Ready with { SchoolReady = false, SchoolCooling = true };
    private DirectoryInfo? combatAssets;

    private static long At(int ms) => Qpc.Milliseconds(ms);

    private WarmSnowCombat CreateCombat(bool multiplayer = false)
    {
        combatAssets = Directory.CreateTempSubdirectory("snow-school-");
        SyntheticNinjutsuIcons.Write(combatAssets);
        return new WarmSnowCombat(combatAssets.FullName, multiplayer);
    }

    public void Dispose() => combatAssets?.Delete(recursive: true);

    [Fact]
    public void RecognizedBossAndReadySlotAreRequiredAndFullNinjutsuTakesPriority()
    {
        var skills = new WarmSnowSchoolSkills();
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, Scalar.All(0));
        Assert.Null(skills.Observe(frame, Ready, false, At(0), null));
        PaintBossBar(frame);
        Assert.Null(skills.Observe(frame, Ready, true, At(100), null));
        Assert.Null(skills.Observe(frame, Cooling, false, At(200), null));
        Assert.Equal(SchoolButton, skills.Observe(frame, Ready, false, At(300), null)?.Point);
    }

    [Fact]
    public void NativeReceiptCannotCauseFastRepeatAndAllowsOnlyOneStableReadyRetry()
    {
        var skills = new WarmSnowSchoolSkills();
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, Scalar.All(0));
        PaintBossBar(frame);
        var pending = new TaskCompletionSource<bool>();
        var slot = WarmSnowSchoolSkills.SlotId.Counter;
        skills.Submitted(slot, At(0), pending.Task);
        Assert.True(skills.HasPendingInput);
        Assert.Null(skills.Observe(frame, Ready, false, At(100), null));
        pending.SetResult(true);
        Assert.Null(skills.Observe(frame, Ready, false, At(120), null));
        Assert.Null(skills.Observe(frame, Ready with { SchoolReady = false }, false, At(260), null));
        Assert.Null(skills.Observe(frame, Ready, false, At(980), null));
        Assert.Null(skills.Observe(frame, Ready, false, At(1080), null));
        Assert.Equal(SchoolButton, skills.Observe(frame, Ready, false, At(1230), null)?.Point);
        skills.Submitted(slot, At(1230), Task.FromResult(true));
        Assert.Null(skills.Observe(frame, Ready, false, At(2500), null));
        Assert.Null(skills.Observe(frame, Ready, false, At(2700), null));
        var reports = new List<string>();
        Assert.Null(skills.Observe(frame, Cooling, false, At(2800), reports.Add));
        Assert.Single(reports);
        Assert.Equal(SchoolButton, skills.Observe(frame, Ready, false, At(3200), null)?.Point);
        skills.Submitted(slot, At(3200), Task.FromResult(false));
        Assert.Equal(SchoolButton, skills.Observe(frame, Ready, false, At(3450), null)?.Point);
    }

    [Fact]
    public void FlightAndCounterAreIndependentlyAcknowledgedAndSpaced()
    {
        var skills = new WarmSnowSchoolSkills();
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, Scalar.All(0));
        PaintBossBar(frame);
        var both = Ready with { FlightReady = new(310, 535) };
        var flight = WarmSnowSchoolSkills.SlotId.Flight;
        var counter = WarmSnowSchoolSkills.SlotId.Counter;
        var reports = new List<string>();
        Assert.Equal(flight, skills.Observe(frame, both, false, At(0), reports.Add)?.Slot);
        skills.Submitted(flight, At(0), Task.FromResult(true));
        var dark = Ready with { FlightDark = true };
        Assert.Null(skills.Observe(frame, dark, false, At(120), reports.Add));
        Assert.Contains("左侧飞剑", Assert.Single(reports));
        Assert.Equal(counter, skills.Observe(frame, both, false, At(210), reports.Add)?.Slot);
        skills.Submitted(counter, At(210), Task.FromResult(true));
        var rightCooling = both with { SchoolReady = false, SchoolCooling = true };
        Assert.Null(skills.Observe(frame, rightCooling, false, At(410), reports.Add));
        Assert.Equal(flight, skills.Observe(frame, rightCooling, false, At(445), reports.Add)?.Slot);
        Assert.Contains("右侧剑反", reports[1]);
        Assert.Null(skills.Observe(frame, both, true, At(500), reports.Add));
    }

    [Fact]
    public async Task HoldingNinjutsuAllowsFlightButNotCounter()
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, Scalar.All(0));
        PaintBossBar(frame);
        using var combat = CreateCombat(multiplayer: true);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        Assert.True(touch.TryStamp(1, out var first));
        var point = new ScreenPoint(310, 535);
        combat.Decide(new GameScreen(first, GameScene.Battle), touch, frame,
            Ready with { FlightReady = point }, holdNinjutsu: true);
        Assert.True(SpinWait.SpinUntil(() => device.Presses.Count == 1, 1000));
        Assert.Equal(point, Assert.Single(device.Presses));
        Assert.True(touch.TryStamp(2, out var next));
        combat.Decide(new GameScreen(next, GameScene.Battle), touch, frame,
            Ready with { FlightDark = true }, holdNinjutsu: true);
        Assert.DoesNotContain(SchoolButton, device.Presses);
        combat.Stop(next, touch);
    }

    [Fact]
    public async Task FlightWinsWeaponRevisionWhileRopeDodgeStillDispatches()
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(50, 66, 83, 255));
        Cv2.Rectangle(frame, new Rect(450, 61, 350, 26), Scalar.Black, thickness: -1);
        PaintBossBar(frame);
        Cv2.Line(frame, new(480, 440), new(776, 440), Scalar.Black, 3);
        Cv2.Rectangle(frame, new Rect(310, 500, 120, 16), new Scalar(245, 205, 75, 255), -1);
        Cv2.Circle(frame, new(380, 628), 49, new Scalar(235, 235, 235, 255), 4);
        var probe = new HayabusaWeapons();
        Assert.Null(probe.Observe(frame, null, At(100)));
        Assert.Equal(new ScreenPoint(380, 628), probe.Observe(frame, null, At(200)));
        var hud = Ready with { BelowRope = true, FlightReady = new(310, 535) };
        using var combat = CreateCombat();
        var dodge = new WarmSnowRopeDodge();
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        Assert.True(touch.TryStamp(1, out var first));
        combat.Decide(new GameScreen(first, GameScene.Battle), touch, frame, hud with
        {
            FlightReady = null,
            SchoolReady = false
        });
        Assert.True(touch.TryStamp(2, out var next));
        var game = new GameScreen(next, GameScene.Battle);
        Assert.True(dodge.Update(game, touch, frame, hud));
        combat.Decide(game, touch, frame, hud);
        Assert.True(SpinWait.SpinUntil(() => device.Presses.Count >= 2, 1000));
        Assert.Contains(hud.Right, device.Presses);
        Assert.Contains(hud.FlightReady.Value, device.Presses);
        Assert.DoesNotContain(new ScreenPoint(380, 628), device.Presses);
        combat.Stop(next, touch);
        dodge.Stop(next, touch);
    }

    [LocalFrames]
    [InlineData("185-school-cast-ready", true, true, false)]
    [InlineData("185-school-cast-cooldown", true, false, true)]
    [InlineData("152-school-ungated-portal", false, false, false)]
    [InlineData("152-school-ready-boss", true, true, false)]
    public void DistinguishesLiveBossSkillReadyCooldownAndNonBattle(string name, bool boss, bool ready, bool cooling)
    {
        using var bgr = Cv2.ImRead(Path.Combine(FindRoot()!, Frames, name + ".png"));
        Assert.False(bgr.Empty());
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(Path.Combine(FindRoot()!, "assets"), warmSnow: true);
        var controls = reader.ReadWarmSnowBattle(rgba);
        Assert.Equal(boss, TeamBattleHud.HasBossBar(rgba));
        Assert.Equal(ready, controls?.SchoolReady == true);
        Assert.Equal(cooling, controls?.SchoolCooling == true);
        var action = controls is { } hud ? new WarmSnowSchoolSkills().Observe(rgba, hud, false, At(0), null) : null;
        Assert.Equal(ready, action.HasValue);
        if (action is { Point: var point })
        {
            Assert.InRange(point.X, 955, 985);
            Assert.InRange(point.Y, 519, 553);
        }
    }

    [LocalFrames]
    [InlineData("185-flight-both-intro", false, true, false)]
    [InlineData("185-flight-boss-right-cooldown", true, true, false)]
    [InlineData("185-flight-tap-before", true, true, false)]
    [InlineData("185-flight-tap-dark", true, false, true)]
    [InlineData("185-flight-tap-ready", true, true, false)]
    [InlineData("185-school-cast-ready", true, false, false)]
    [InlineData("152-school-ungated-portal", false, false, false)]
    public void LiveLianjiFramesSeparateFlightReadyDarkAndNoFlight(string name, bool boss, bool ready, bool dark)
    {
        using var bgr = Cv2.ImRead(Path.Combine(FindRoot()!, Frames, name + ".png"));
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(Path.Combine(FindRoot()!, "assets"), warmSnow: true);
        var controls = reader.ReadWarmSnowBattle(rgba);
        Assert.Equal(boss, TeamBattleHud.HasBossBar(rgba));
        Assert.Equal(ready, controls?.FlightReady.HasValue == true);
        Assert.Equal(dark, controls?.FlightDark == true);
        var action = controls is { } hud ? new WarmSnowSchoolSkills().Observe(rgba, hud, false, At(0), null) : null;
        if (action is { Slot: WarmSnowSchoolSkills.SlotId.Flight, Point: var point })
        {
            Assert.True(boss && ready);
            Assert.InRange(point.X, 304, 316);
            Assert.InRange(point.Y, 529, 541);
        }
        else Assert.False(boss && ready);
    }

    [LocalFrames]
    [InlineData("third-schoolconfirm")]
    public void ExistingShadowBranchIsAlreadySelectedAndDoesNotOfferAnotherSelection(string name)
    {
        string root = FindRoot()!;
        using var bgr = Cv2.ImRead(Path.Combine(root, "tests/fixtures/evidence/2026-12-10/season-update", name + ".png"));
        Assert.False(bgr.Empty());
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(Path.Combine(root, "assets"), warmSnow: true);
        var state = reader.ReadWarmSnowRun(rgba, 0, 0, false);
        Assert.Equal(WarmSnowRunStage.SchoolSelected, state.Stage);
        Assert.InRange(state.Point!.Value.X, 1100, 1175);
        Assert.InRange(state.Point!.Value.Y, 110, 206);
    }

    private static void PaintBossBar(Mat frame) =>
        Cv2.Rectangle(frame, new Rect(450, 67, 350, 12), new Scalar(245, 18, 12, 255), thickness: -1);

    private const string Frames = "tests/fixtures/evidence/2026-12-12/warm-snow-school";

    private static string? FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "worker", "Ninja3Worker.csproj"))) return dir.FullName;
        return null;
    }

    private sealed class LocalFramesAttribute : TheoryAttribute
    {
        public LocalFramesAttribute()
        {
            if (FindRoot() is not { } root || !Directory.Exists(Path.Combine(root, Frames)))
                Skip = "需要本地雪落忍界宗派技能实拍。";
        }
    }
}
