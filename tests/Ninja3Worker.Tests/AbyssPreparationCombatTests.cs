using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

[Collection(nameof(ReplayDeviceTiming))]
public sealed class AbyssPreparationCombatTests
{
    private static readonly ScreenPoint Left = new(380, 628), Right = new(900, 628);
    private const string Frames = "tests/fixtures/evidence/2026-12-20/abyss-185/";
    private const string Ground = "084511-152", NarrowGold = "084533-367", Rope = "084729-433", Cooling = "084659-225";
    private const string Relay = "084930-270", HeldRelay = "084940-846";

    [Fact]
    public void OnlyDeliveredFreeRelayPressesConsumeTheSingleRetry()
    {
        long start = Qpc.Now;
        long At(int ms) => start + Qpc.Milliseconds(ms);
        ScreenPoint choice = new(646, 350);
        var waiting = new TaskCompletionSource<bool>();
        var first = new AbyssPreparation.FreeRelayPress(choice, start, waiting.Task, 0);
        Assert.False(first.MaySubmit(choice, At(3000)));
        waiting.SetResult(false);
        Assert.True(first.MaySubmit(choice, At(700)));
        first = first with { Receipt = Task.FromResult(true) };
        Assert.False(first.MaySubmit(choice, At(2499)));
        Assert.False(first.MaySubmit(null, At(2500)));
        Assert.False(first.MaySubmit(new(850, 350), At(2500)));
        Assert.True(first.MaySubmit(choice, At(2500)));
        var retry = new AbyssPreparation.FreeRelayPress(choice, At(2500), Task.FromResult(false), first.Delivered);
        Assert.True(retry.MaySubmit(choice, At(3200)));
        retry = retry with { Receipt = Task.FromResult(true) };
        Assert.False(retry.MaySubmit(choice, At(15_000)));
    }

    [Local185(Frames + Relay + ".png", Frames + HeldRelay + ".png", FamilyAbyssBattleReplay.FirstRelay)]
    public async Task FrozenFreeRelayRechecksTheCurrentPriceAndStopsAfterOneRetry()
    {
        using var battle = Load(Cooling);
        using var relay = Load(Relay);
        using var held = Load(HeldRelay);
        using var paid = Cv2.ImRead(Path.Combine(Root!, FamilyAbyssBattleReplay.FirstRelay));
        var fight = SimulationReplay.ToCapture(battle);
        var first = SimulationReplay.ToCapture(relay);
        var frozen = SimulationReplay.ToCapture(held);
        var priced = SimulationReplay.ToCapture(paid);
        var black = new byte[FrameLoop.BufferSize];
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var preparation = new AbyssPreparation(Assets, ocr);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        Tick(fight);
        Tick(fight);
        Assert.Equal(CaptureContext.Combat, preparation.CaptureMode);
        Tick(first);
        Tick(first);
        await Task.Delay(800);
        Tick(frozen);
        Tick(black);
        Tick(black);
        Tick(frozen);
        Tick(frozen);
        await Task.Delay(1800);
        Tick(priced);
        Tick(priced);
        await Task.Delay(100);
        Assert.Equal([new ScreenPoint(445, 350)], RelayTaps());
        Tick(frozen);
        await Task.Delay(800);
        Tick(frozen);
        Assert.Equal([new ScreenPoint(445, 350), new ScreenPoint(445, 350)], RelayTaps());
        Tick(fight);
        Tick(fight);
        Tick(first);
        Tick(first);
        await Task.Delay(100);
        Assert.Equal(3, RelayTaps().Length);
        Assert.False(preparation.Completion.IsCompleted);

        ScreenPoint[] RelayTaps() => device.Presses.Where(p => p.Y == 350).ToArray();
        void Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++sequence, out var frame));
            preparation.Recognize(frame, pixels);
            preparation.Decide(frame, touch);
        }
    }

    [Fact]
    public async Task PreparationOnlySpendsAStableReadyWeaponInBattle()
    {
        using var rgba = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(14, 14, 14, 255));
        Cv2.Circle(rgba, new Point(Left.X, Left.Y), 50, Scalar.All(245), 5);
        Cv2.Circle(rgba, new Point(Right.X, Right.Y), 50, Scalar.All(245), 5);
        Cv2.Line(rgba, new Point(873, 655), new Point(927, 601), Scalar.White, 5);
        Assert.True(TeamBattleHud.DisabledWeapon(rgba, Right));
        Assert.False(TeamBattleHud.HasBossBar(rgba));
        using var preparation = new AbyssDungeonCombat(preparation: true);
        using var field = new AbyssDungeonCombat();
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        foreach (var phase in Enum.GetValues<AbyssPhase>().Where(p => p != AbyssPhase.Battle))
            for (int i = 0; i < 2; i++) Tick(preparation, phase);
        for (int i = 0; i < 3; i++) Tick(field, AbyssPhase.Battle);
        Tick(preparation, AbyssPhase.Battle);
        Assert.False(device.Entered.Wait(40));
        Tick(preparation, AbyssPhase.Battle);
        Assert.True(device.Entered.Wait(500));
        Assert.Equal(Left, Assert.Single(device.Presses));

        void Tick(AbyssDungeonCombat combat, AbyssPhase phase)
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            combat.Update(new(stamp, phase), rgba, touch, stamp.CapturedAt, coinDungeon: false);
        }
    }

    [Local185]
    public async Task PufferTrackCastsTheLowerNinjutsuAndBothWeaponsWithoutABoss()
    {
        using var image = Load(Ground);
        using var rgba = image.CvtColor(ColorConversionCodes.BGR2RGBA);
        Assert.False(TeamBattleHud.HasBossBar(rgba));
        Assert.True(HayabusaWeapons.HasReadyLargeSlot(rgba, Left));
        Assert.True(HayabusaWeapons.HasReadyLargeSlot(rgba, Right));
        byte[] pixels = SimulationReplay.ToCapture(image);
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var preparation = new AbyssPreparation(Assets, ocr);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        long end = Qpc.Now + Qpc.Milliseconds(3000);
        // The second outer weapon has a one-second lockout after the first.
        while (Qpc.Now < end && !(device.Presses.Contains(Left) && device.Presses.Contains(Right) &&
            device.Presses.Any(Lower)))
        {
            Assert.True(touch.TryStamp(++sequence, out var frame));
            preparation.Recognize(frame, pixels);
            preparation.Decide(frame, touch);
            await Task.Delay(32);
        }
        await touch.Pause();
        Assert.Contains(Left, device.Presses);
        Assert.Contains(Right, device.Presses);
        Assert.Contains(device.Presses, Lower);
        Assert.DoesNotContain(device.Presses, p => p.X < 145 && !Lower(p));
        Assert.False(preparation.Completion.IsCompleted);
    }

    [Local185]
    public async Task AfterRelayTheLowerButtonWorksOnGroundAndRopeWithoutCastingCoolingWeapons()
    {
        foreach (string name in new[] { Cooling, NarrowGold, Rope })
        {
            using var image = Load(name);
            using var rgba = image.CvtColor(ColorConversionCodes.BGR2RGBA);
            using var vision = new AbyssVision(new BountyBattleReader(Assets));
            using var combat = new AbyssDungeonCombat(Assets, preparation: true);
            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            for (int i = 1; i <= 7; i++)
            {
                Assert.True(touch.TryStamp(i, out var frame));
                var screen = vision.Read(frame, rgba, inRound: true);
                Assert.Equal(AbyssPhase.Battle, screen.Phase);
                combat.Update(screen, rgba, touch, frame.CapturedAt, coinDungeon: false, useCourseAvoidance: false);
                await Task.Delay(32);
            }
            await touch.Pause();
            if (name == Cooling)
            {
                Assert.DoesNotContain(Left, device.Presses);
                Assert.DoesNotContain(Right, device.Presses);
                Assert.DoesNotContain(device.Presses, p => p.X < 145);
                continue;
            }
            Assert.Contains(device.Presses, Lower);
            Assert.Contains(Left, device.Presses);
        }
    }

    private static bool Lower(ScreenPoint p) => Math.Abs(p.X - 75) <= 5 && Math.Abs(p.Y - 374) <= 5;
    private static Mat Load(string name) => Cv2.ImRead(Path.Combine(Root!, Frames, name + ".png"));
    private static string Assets => Path.Combine(Root!, "assets");
    private static string? Root
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "Ninja3Assistant.slnx"))) return dir.FullName;
            return null;
        }
    }

    private sealed class Local185Attribute : FactAttribute
    {
        public Local185Attribute(params string[] extra)
        {
            if (Root is not { } root || !File.Exists(Path.Combine(Assets, "abyss/result-continue.png")) ||
                extra.Any(file => !File.Exists(Path.Combine(root, file))) ||
                new[] { Ground, NarrowGold, Rope, Cooling }.Any(f => !File.Exists(Path.Combine(root, Frames, f + ".png"))))
                Skip = "需要本地 185 深渊备战实拍和识别资源。";
        }
    }
}
