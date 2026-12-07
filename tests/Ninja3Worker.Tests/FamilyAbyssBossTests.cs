using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class FamilyAbyssBossTests : IDisposable
{
    private const string Capture = "tests/fixtures/evidence/2026-11-27/family-abyss-152/";
    private const string Training = "tests/fixtures/evidence/2026-12-03/185-abyss-training/";
    private const string TrainingRelay = Training + "relay-free-one-left.png";
    private const string Ninjas = "tests/fixtures/evidence/2026-12-03/185-ninjutsu/";
    private static readonly ScreenPoint Ultimate = new(64, 68), Weapon = new(380, 628),
        Link = new(634, 669), Card = new(522, 568);
    private static readonly string? Repository = FindRepository();
    private readonly MockTouch device = new() { ExpireOnce = [] };
    private readonly List<string> notices = [];
    private readonly TouchLoop touch;
    private readonly FamilyAbyssBattle combat;
    private long sequence;

    public FamilyAbyssBossTests()
    {
        touch = new(device);
        combat = new(Path.Combine(Repository!, "assets"), notices.Add);
    }

    [LocalBossReplay(Ninjas + "weili-partial.jpg", Ninjas + "weili-almost-charged.jpg")]
    public async Task WeiliWithAPartialCornerGaugeWaitsEvenWithTheBossVisible()
    {
        await touch.Initialized;
        foreach (string name in new[] { "weili-partial.jpg", "weili-almost-charged.jpg" })
        {
            using var partial = Load(Ninjas + name);
            Assert.Null(AbyssVision.FullFamilyGauge(partial));
            await Show(partial, 4);
            Assert.DoesNotContain(device.Presses, p => p.X < 120 && p.Y < 120);
        }
    }

    [LocalBossReplay(Ninjas + "weili-relay-ready.jpg", Ninjas + "weili-swords.jpg", Ninjas + "weili-sword-firing.png",
        "assets/abyss/ninjutsu/weili.png", "assets/abyss/ninjutsu/weili-sword.png")]
    public async Task RelayedWeiliKeepsReleasingTheMiddleFlyingSwordAndStopsWhenTheIconsVanish()
    {
        await touch.Initialized;
        using var ready = Load(Ninjas + "weili-relay-ready.jpg");
        using var swords = Load(Ninjas + "weili-swords.jpg");
        using var firing = Load(Ninjas + "weili-sword-firing.png");
        var center = new ScreenPoint(82, 338);
        var sword = new ScreenPoint(218, 349);
        Assert.Equal(center, AbyssVision.FullFamilyGauge(ready));
        await Show(ready, 3);
        Assert.Contains(notices, msg => msg.Contains("卫鲤忍术"));
        Assert.Equal(center, Assert.Single(device.Presses, IsSkill));
        await Show(swords, 8);
        var presses = device.Presses.Where(IsSkill).ToArray();
        Assert.True(presses.Length >= 3);
        Assert.All(presses.Skip(1), p => Assert.Equal(sword, p));
        await Show(firing, 4);
        Assert.Equal(presses, device.Presses.Where(IsSkill).ToArray());
        await Show(swords, 3);
        Assert.Contains(sword, device.Presses.Where(IsSkill).Skip(presses.Length));

        static bool IsSkill(ScreenPoint p) => p.X < 280 && p.Y is > 150 and < 520;
    }

    [LocalBossReplay(Ninjas + "blood-relay-ready.jpg", "assets/abyss/ninjutsu/blood.png")]
    public async Task RelayedBloodShadowIsRecognizedAtTheLowerGauge()
    {
        await touch.Initialized;
        using var ready = Load(Ninjas + "blood-relay-ready.jpg");
        var center = new ScreenPoint(82, 338);
        Assert.Equal(center, AbyssVision.FullFamilyGauge(ready));
        using var policy = new CharacterNinjutsu(Path.Combine(Repository!, "assets"), new());
        Assert.True(policy.Update(new(Stamp(), GameScene.Battle), ready, touch, center, notices.Add));
        await Task.Delay(90);
        Assert.Equal(center, Assert.Single(device.Presses));
        Assert.Contains(notices, message => message.Contains("血影忍术"));
    }

    [LocalBossReplay(Ninjas + "hayabusa-relay-ready.jpg", Ninjas + "hayabusa-burst.jpg", Ninjas + "hayabusa-after.jpg",
        "assets/abyss/ninjutsu/hayabusa.png")]
    public async Task HayabusaCastsOnlyFromItsChargedRingAndLeavesTheBurstAlone()
    {
        await touch.Initialized;
        using var ready = Load(Ninjas + "hayabusa-relay-ready.jpg");
        using var burst = Load(Ninjas + "hayabusa-burst.jpg");
        using var after = Load(Ninjas + "hayabusa-after.jpg");
        var center = new ScreenPoint(82, 338);
        Assert.Equal(center, AbyssVision.FullFamilyGauge(ready));
        // A late plugin start can see a full-looking, all-white ring during the existing cast.
        using (var late = new CharacterNinjutsu(Path.Combine(Repository!, "assets"), new()))
        {
            Assert.True(late.Update(new(Stamp(), GameScene.Battle), burst, touch, center));
            await Task.Delay(100);
            Assert.Empty(device.Presses);
        }
        await Show(ready, 4);
        await Show(burst, 8);
        await Show(after, 4);
        Assert.Equal(center, Assert.Single(device.Presses, p => p.X < 290 && p.Y is > 120 and < 550));
        Assert.Contains(notices, message => message.Contains("隼白忍术"));
    }

    [LocalBossReplay(Ninjas + "pepper-lower-ready.jpg", "assets/abyss/ninjutsu/pepper.png")]
    public async Task PepperAlsoCastsFromItsLowerPrimaryGauge()
    {
        await touch.Initialized;
        using var ready = Load(Ninjas + "pepper-lower-ready.jpg");
        await Show(ready, 12);
        Assert.Single(device.Presses, p => p == new ScreenPoint(75, 374));
        Assert.Contains(notices, message => message.Contains("双椒忍术"));
    }

    [LocalBossReplay(Ninjas + "pepper-relay-ready.jpg", Ninjas + "pepper-branches.jpg", Ninjas + "pepper-transition.jpg",
        Ninjas + "pepper-dim.jpg", Ninjas + "pepper-second.jpg", Ninjas + "pepper-spent.jpg",
        "assets/abyss/ninjutsu/pepper.png", "assets/abyss/ninjutsu/pepper-upper.png")]
    public async Task PepperTapsBothUpperChoicesThenItsRelocatedPrimaryIcon()
    {
        await touch.Initialized;
        using var ready = Load(Ninjas + "pepper-relay-ready.jpg");
        using var both = Load(Ninjas + "pepper-branches.jpg");
        using var transition = Load(Ninjas + "pepper-transition.jpg");
        using var dim = Load(Ninjas + "pepper-dim.jpg");
        using var second = Load(Ninjas + "pepper-second.jpg");
        using var spent = Load(Ninjas + "pepper-spent.jpg");
        var upper = new ScreenPoint(180, 258);
        await Show(ready, 4);
        Assert.Contains(notices, message => message.Contains("双椒忍术"));
        await Show(both, 7);
        Assert.Equal(new[] { upper }, Branches());
        await Show(transition, 5);
        await Show(dim, 3);
        Assert.Equal(new[] { upper }, Branches());
        await Show(second, 8);
        Assert.DoesNotContain(device.Presses, p => p.X < 130 && p.Y > 120 && p.Y < 430);
        await Show(spent, 8);
        Assert.Equal(new[] { upper, upper }, Branches());
        Assert.Single(device.Presses, p => p.X < 130 && p.Y > 300 && p.Y < 410);
        Assert.Contains(notices, message => message.Contains("双椒忍术收尾"));

        ScreenPoint[] Branches() => device.Presses.Where(p => p.X is > 120 and < 275 && p.Y is > 130 and < 505).ToArray();
    }

    [LocalBossReplay(Ninjas + "blood-ready.png", Ninjas + "blood-branches.jpg", Ninjas + "blood-right-dim.jpg",
        Ninjas + "blood-countdown.jpg", Ninjas + "blood-right-countdown.jpg",
        Ninjas + "blood-branches-spent.png", "assets/abyss/ninjutsu/blood.png",
        "assets/abyss/ninjutsu/blood-first.png", "assets/abyss/ninjutsu/blood-second.png")]
    public async Task BloodShadowLearnsAndReusesItsTwoBranchesAcrossTrainingRuns()
    {
        await touch.Initialized;
        using var ready = Load(Ninjas + "blood-ready.png");
        using var visible = Load(Ninjas + "blood-branches.jpg");
        using var dim = Load(Ninjas + "blood-right-dim.jpg");
        using var countdown = Load(Ninjas + "blood-countdown.jpg");
        using var rightCountdown = Load(Ninjas + "blood-right-countdown.jpg");
        using var spent = Load(Ninjas + "blood-branches-spent.png");
        var left = new ScreenPoint(97, 534);
        var right = new ScreenPoint(1190, 533);
        var directory = Directory.CreateTempSubdirectory("abyss-training-layout-");
        try
        {
            for (int run = 0; run < 2; run++)
            {
                var layout = BloodShadowLayout.ForInstance(directory.FullName, 185, directory.FullName);
                if (run == 0) Assert.Empty(layout.Known);
                else Assert.Equal((left, right), Assert.Single(layout.Known));
                using var battle = new FamilyAbyssBattle(Path.Combine(Repository!, "assets"), notices.Add, layout);
                int before = device.Presses.Count(p => p == left || p == right);
                await Show(ready, 3, battle);
                if (run == 1)
                {
                    await Show(dim, 3, battle);
                    Assert.Contains(left, Branches());
                }
                for (int step = 0; step < 18 && Branches().Length < 4; step++)
                    await Show(step % 2 == 0 ? visible : dim, 1, battle);
                Assert.Equal(new[] { left, right, left, right }, Branches());
                Assert.Equal((left, right), Assert.Single(layout.Known));
                await Show(countdown, 4, battle);
                Assert.Equal(4, Branches().Length);
                await Show(rightCountdown, 5, battle);
                Assert.Equal(new[] { left, right, left, right, left }, Branches());
                await Show(spent, 4, battle);
                Assert.Equal(5, Branches().Length);

                ScreenPoint[] Branches() => device.Presses.Where(p => p == left || p == right).Skip(before).ToArray();
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [LocalBossReplay]
    public async Task OpeningSavesReadyActionsUntilTheBossAppears()
    {
        await touch.Initialized;
        using var ground = Load(Capture + "preboss-ground.png");
        using var boss = Load(FamilyAbyssBattleReplay.BossWithCards);
        using var spent = Load(Capture + "boss-spent-cards.png");
        using var equipped = Load(FamilyAbyssBattleReplay.EquippedCards);
        combat.RememberCard(equipped, new Rect(294, 170, 70, 70), percent: false);
        foreach (var frame in new[] { ground, boss })
        {
            // Replay the same ready actions before/after the real Boss health bar appears.
            // Only the full gauge is drawn. The weapon and link are ready icons from 152's spent-card HUD.
            Cv2.Circle(frame, new Point(Ultimate.X, Ultimate.Y), 50, Scalar.Black, 18);
            Cv2.Circle(frame, new Point(Ultimate.X, Ultimate.Y), 50, Scalar.All(255), 3);
            CopyIcon(spent, frame, Weapon, Weapon, 57);
            CopyIcon(spent, frame, new(634, 618), Link, 47);
        }
        await Show(ground, 5);
        Assert.Contains(new ScreenPoint(190, 620), device.Presses);
        Assert.Empty(Offense());

        for (int i = 0; i < 3 && !Offense().Contains(Ultimate); i++) await Show(boss, 1);
        Assert.Contains(Ultimate, Offense());
        // The observed Boss HUD has a partially charged ninja. Restore it after the first cast.
        using var original = Load(FamilyAbyssBattleReplay.BossWithCards);
        CopyIcon(original, boss, Ultimate, Ultimate, 60);
        await Show(boss, 12);
        Assert.Equal(new[] { Ultimate, Weapon, Link, Card }, Offense().Distinct().ToArray());
        foreach (var pressed in new[] { Ultimate, Weapon, Link }) Assert.Single(Offense(), p => p == pressed);
    }

    [LocalBossReplay(Training + "opening-low-coins.jpg", Training + "boss-without-cards.jpg", Training + "ultimate-after.png")]
    public async Task TrainingOpeningStaysLowForCoinsAndBossDoesNotInventAnAbyssCard()
    {
        await touch.Initialized;
        using var coins = Load(Training + "opening-low-coins.jpg");
        using var boss = Load(Training + "boss-without-cards.jpg");
        using var after = Load(Training + "ultimate-after.png");
        using var equipped = Load(FamilyAbyssBattleReplay.EquippedCards);
        combat.RememberCard(equipped, new Rect(294, 170, 70, 70), percent: false);
        await Show(coins, 4);
        Assert.Contains(new ScreenPoint(190, 620), device.Presses);
        Assert.DoesNotContain(new ScreenPoint(1090, 630), device.Presses);
        Assert.False(FamilyAbyssBattle.IsAbyssHud(boss));
        var ready = new ScreenPoint(75, 334);
        Assert.Equal(ready, AbyssVision.FullFamilyGauge(boss));
        Assert.Null(AbyssVision.FullFamilyGauge(after));
        await Show(boss, 5);
        Assert.Contains(ready, device.Presses);
        Assert.DoesNotContain(device.Presses, p => p.X is >= 475 and <= 800 && p.Y is >= 521 and < 600);
    }

    [LocalBossReplay(Training + "boss-without-cards.jpg", Training + "blue-dragon-no-feather.jpg",
        Training + "blue-dragon-lit-feather.jpg")]
    public async Task BlueDragonFollowUpRequiresALitFeatherEvenWhenTheWhiteRingIsFull()
    {
        await touch.Initialized;
        using var ready = Load(Training + "boss-without-cards.jpg");
        using var noFeather = Load(Training + "blue-dragon-no-feather.jpg");
        using var litFeather = Load(Training + "blue-dragon-lit-feather.jpg");
        await Show(noFeather, 4);
        Assert.DoesNotContain(device.Presses, FollowUp);
        await Show(ready, 2);
        Assert.Contains(new ScreenPoint(75, 334), device.Presses);
        await Show(noFeather, 4);
        Assert.DoesNotContain(device.Presses, FollowUp);
        await Show(litFeather, 4);
        Assert.Contains(device.Presses, FollowUp);

        static bool FollowUp(ScreenPoint p) => Math.Abs(p.X - 82) <= 3 && Math.Abs(p.Y - 340) <= 3;
    }

    [LocalBossReplay(Capture + "preboss-rope.png", Training + "preboss-rope-above.jpg", Training + "preboss-rope-below.jpg")]
    public async Task OpeningRopeStaysAboveAndOnlyFlipsWhenHangingBelow()
    {
        await touch.Initialized;
        using var abyss = Load(Capture + "preboss-rope.png");
        using var above = Load(Training + "preboss-rope-above.jpg");
        using var below = Load(Training + "preboss-rope-below.jpg");
        using var boss = Load(FamilyAbyssBattleReplay.BossWithCards);

        await Show(abyss, 3);
        await Show(above, 3);
        using (var unknown = above.Clone())
        {
            Cv2.Rectangle(unknown, new Rect(1025, 565, 130, 130), Scalar.Black, -1);
            await Show(unknown, 3);
        }
        Assert.Empty(device.Presses);
        var flip = new ScreenPoint(1090, 630);
        device.ExpireOnce!.Add(flip);
        await Show(below, 1);
        Assert.Empty(device.ExpireOnce);
        Assert.Empty(device.Presses);
        await Task.Delay(810);
        await Show(below, 1);
        Assert.Equal(flip, Assert.Single(device.Presses));
        await Show(above, 2);
        Assert.Single(device.Presses);
        await Task.Delay(810);
        await Show(below, 1);
        Assert.Equal(new[] { flip, flip }, device.Presses.ToArray());

        // Use the actual Boss bar on this rope layout, then let it disappear briefly.
        // The opening must not force a hanging ninja back up during Boss combat.
        await Show(above, 3);
        using var bossBelow = below.Clone();
        var header = new Rect(365, 15, 610, 90);
        using (var bar = new Mat(boss, header))
        using (var target = new Mat(bossBelow, header)) bar.CopyTo(target);
        await Show(bossBelow, 4);
        Assert.Contains(notices, message => message.Contains("Boss 血条"));
        using var transition = new Mat(below.Size(), below.Type(), Scalar.Black);
        Assert.False(combat.Update(Stamp(), transition, touch, usePercentCards: false));
        await Show(below, 4);
        Assert.Equal(2, device.Presses.Count(p => p == flip));
    }

    [LocalBossReplay(Training + "preboss-rope-below.jpg")]
    public async Task OpeningFlipCooldownSurvivesAHiddenControlAndAMissingHud()
    {
        await touch.Initialized;
        using var below = Load(Training + "preboss-rope-below.jpg");
        using var hidden = below.Clone();
        Cv2.Rectangle(hidden, new Rect(1025, 565, 130, 130), Scalar.Black, -1);
        using var transition = new Mat(below.Size(), below.Type(), Scalar.Black);

        await Show(below, 1);
        var flip = new ScreenPoint(1090, 630);
        Assert.Equal(flip, Assert.Single(device.Presses));
        Assert.True(combat.Update(Stamp(), hidden, touch, usePercentCards: false));
        Assert.True(combat.Update(Stamp(), below, touch, usePercentCards: false));
        Assert.False(combat.Update(Stamp(), transition, touch, usePercentCards: false));
        await Show(below, 1);
        Assert.Single(device.Presses);

        // The up arrow persists after the cooldown, so a correction is still needed.
        await Task.Delay(810);
        await Show(below, 1);
        Assert.Equal(new[] { flip, flip }, device.Presses.ToArray());
    }

    [LocalBossReplay]
    public async Task FoldedCardBeltUsesTheRecordedWeaponAndLinkPositions()
    {
        await touch.Initialized;
        using var boss = Load(Capture + "boss-spent-cards.png");
        await Show(boss, 10);
        Assert.Equal(new ScreenPoint[] { Weapon, new(634, 618) },
            device.Presses.Where(p => p.X is 380 or 522 or 634 or 748 or 900).ToArray());
    }

    [LocalBossReplay(TrainingRelay, FamilyAbyssBattleReplay.FirstRelay)]
    public async Task TrainingSelectorAndPaidAbyssSelectorsAreDistinctAndCapped()
    {
        await touch.Initialized;
        using var free = Load(TrainingRelay);
        using var paid = Load(FamilyAbyssBattleReplay.FirstRelay);
        using var ground = Load(Capture + "preboss-ground.png");
        using var training = new HayabusaTrialView(Path.Combine(Repository!, "assets"));
        Assert.Equal(new ScreenPoint(442, 350), training.FreeRelayNinja(free));
        Assert.Null(training.FreeRelayNinja(paid));

        // The 185 training selector has one free relay. It must never dispatch a paid Abyss input.
        Assert.True(combat.TryRelay(Stamp(), free, touch, 2, 1, allowPaidRelay: true));
        Assert.True(combat.TryRelay(Stamp(), paid, touch, 2, 1, allowPaidRelay: false));
        using (var zeroPrice = paid.Clone())
        using (var zero = new Mat(free, new Rect(865, 396, 13, 18))) // Final zero in the recorded third ninja's Lv.70.
        using (var cost = new Mat(zeroPrice, new Rect(650, 445, 13, 20)))
        using (var mask = new Mat())
        {
            Cv2.Rectangle(zeroPrice, new Rect(640, 439, 47, 34), Scalar.Black, -1);
            Cv2.Resize(zero, cost, cost.Size(), interpolation: InterpolationFlags.Cubic);
            Assert.True(AbyssVision.IsFreeRelay(zeroPrice, 648, mask));
            Assert.True(combat.TryRelay(Stamp(), zeroPrice, touch, 2, 1, allowPaidRelay: true));
        }
        await Task.Delay(80);
        Assert.Empty(RelayPresses());
        foreach (var (first, second, left, right, expected, hidden) in new[]
                 { (2, 1, 1, 3, 547, false), (1, 3, 3, 2, 547, false), (3, 2, 1, 2, 749, true) })
        {
            combat.Reset(Stamp(), touch);
            notices.Clear();
            int before = RelayPresses().Length;
            using var firstScreen = paid.Clone();
            int[] centers = [445, 648, 851];
            if (hidden)
                Cv2.Rectangle(firstScreen, new Rect(centers[second - 1] - 30, 315, 60, 65), Scalar.Black, -1);
            await Choose(firstScreen, first, second, before + 1);
            await Task.Delay(580);
            Assert.True(combat.TryRelay(Stamp(), firstScreen, touch, first, second, allowPaidRelay: true));
            Assert.Equal(new ScreenPoint(centers[first - 1], 350), Assert.Single(RelayPresses().Skip(before)));
            await Show(ground, 1);

            // Compose the two centered survivors using 152's portraits/prices and 185's remaining-one glyph.
            // 1→3 swaps the survivors to require portrait matching. 3→2 hides the initial portrait for the rank fallback.
            using var survivors = paid.Clone();
            Cv2.Rectangle(survivors, new Rect(250, 290, 780, 200), Scalar.Black, -1);
            var count = new Rect(688, 102, 18, 28);
            using (var digit = new Mat(free, count))
            using (var atSecond = new Mat(survivors, count)) digit.CopyTo(atSecond);
            foreach (var (slot, center) in new[] { (left, 547), (right, 749) })
            {
                var region = new Rect(centers[slot - 1] - 70, 290, 140, 200);
                using var portrait = new Mat(paid, region);
                using var dest = new Mat(survivors, new Rect(center - 70, region.Y, region.Width, region.Height));
                portrait.CopyTo(dest);
            }
            await Choose(survivors, first, second, before + 2);
            await Show(ground, 1);
            await Task.Delay(580);
            Assert.True(combat.TryRelay(Stamp(), survivors, touch, first, second, allowPaidRelay: true));
            await Task.Delay(80);
            Assert.Equal(new ScreenPoint[] { new(centers[first - 1], 350), new(expected, 350) }, RelayPresses().Skip(before));
            Assert.Contains(notices, message => message.Contains("累计 10 勾玉"));
        }

        async Task Choose(Mat frame, int first, int second, int total)
        {
            for (int i = 0; i < 6 && RelayPresses().Length < total; i++)
            {
                Assert.True(combat.TryRelay(Stamp(), frame, touch, first, second, allowPaidRelay: true));
                await Task.Delay(90);
            }
            Assert.True(RelayPresses().Length == total, string.Join(Environment.NewLine, notices));
        }

        ScreenPoint[] RelayPresses() => device.Presses.Where(p => p.Y == 350).ToArray();
    }

    private ScreenPoint[] Offense() => device.Presses
        .Select(p => Math.Abs(p.X - Card.X) <= 3 && Math.Abs(p.Y - Card.Y) <= 3 ? Card : p)
        .Where(p => p == Ultimate || p == Weapon || p == Link || p == Card).ToArray();

    private async Task Show(Mat frame, int samples, FamilyAbyssBattle? battle = null)
    {
        for (int i = 0; i < samples; i++)
        {
            Assert.True((battle ?? combat).Update(Stamp(), frame, touch, usePercentCards: true));
            await Task.Delay(90);
        }
    }

    private FrameStamp Stamp()
    {
        Assert.True(touch.TryStamp(++sequence, out var stamp));
        return stamp;
    }

    private static void CopyIcon(Mat from, Mat to, ScreenPoint source, ScreenPoint target, int radius)
    {
        using var icon = new Mat(from, new Rect(source.X - radius, source.Y - radius, 2 * radius, 2 * radius));
        using var slot = new Mat(to, new Rect(target.X - radius, target.Y - radius, icon.Width, icon.Height));
        icon.CopyTo(slot);
    }

    private static Mat Load(string relative)
    {
        using var bgr = Cv2.ImRead(Path.Combine(Repository!, relative));
        Assert.Equal(new Size(1280, 720), bgr.Size());
        return bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
    }

    private static string? FindRepository()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "worker", "Ninja3Worker.csproj"))) return dir.FullName;
        return null;
    }

    private sealed class LocalBossReplayAttribute : FactAttribute
    {
        public LocalBossReplayAttribute(params string[] additional)
        {
            string[] files = [FamilyAbyssBattleReplay.EquippedCards, FamilyAbyssBattleReplay.BossWithCards,
                Capture + "boss-spent-cards.png", Capture + "preboss-ground.png"];
            if (Repository is null || files.Concat(additional).Any(f => !File.Exists(Path.Combine(Repository, f))))
                Skip = "需要本地深渊或训练所实机截图。";
        }
    }

    public void Dispose()
    {
        combat.Dispose();
        touch.Dispose();
    }
}

public sealed class FamilyAbyssGaugeTests
{
    [Fact]
    public void BlueNinjaPrimaryRingNeedsTheReadyGoldArc()
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        Point center = new(75, 334);
        Cv2.Circle(frame, center, 57, Scalar.All(255), 3);
        Assert.Null(AbyssVision.FullFamilyGauge(frame));
        Cv2.Ellipse(frame, center, new Size(57, 57), 0, 30, 120, new Scalar(255, 195, 65, 255), 3);
        Assert.Equal(new ScreenPoint(center.X, center.Y), AbyssVision.FullFamilyGauge(frame));
    }
}
