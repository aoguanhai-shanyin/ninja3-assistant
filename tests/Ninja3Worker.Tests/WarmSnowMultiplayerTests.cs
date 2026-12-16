using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WarmSnowMultiplayerTests
{
    [Theory]
    [InlineData("0", 0)]
    [InlineData("1,711,613", 1711613)]
    [InlineData("399.99 万", 3999900)]
    [InlineData("400万", 4000000)]
    [InlineData("4，000，010", 4000010)]
    [InlineData("400.10萬", 4001000)]
    [InlineData("40O万", null)]
    [InlineData("4.00", null)]
    [InlineData("暂无公开房间", null)]
    public void ParsesOnlyThePersonalCounter(string value, int? expected) =>
        Assert.Equal(expected, WarmSnowMultiplayer.ParseDamage(value));

    [Fact]
    public void AReachedTierIsClaimedOnlyOnceAndTheLastTierNeedsFourMillion()
    {
        Assert.Null(WarmSnowMultiplayer.NextClaim(999999, 0, 0));
        Assert.Equal(0, WarmSnowMultiplayer.NextClaim(1000000, 0, 0));
        Assert.Equal(1, WarmSnowMultiplayer.NextClaim(1711613, 1, 0));
        Assert.Null(WarmSnowMultiplayer.NextClaim(3999999, 15, 0));
        Assert.Equal(4, WarmSnowMultiplayer.NextClaim(4000000, 15, 0));
        Assert.Null(WarmSnowMultiplayer.NextClaim(4000000, 15, 16));
        Assert.Null(WarmSnowMultiplayer.NextClaim(4000000, 31, 0));
    }

    [Fact]
    public void ClaimTextIsBoundToItsOwnRewardColumn()
    {
        OcrQueue.Word[] words =
        [
            new("已", 1049, 174, 20, 24),
            new("领", 1070, 173, 20, 24),
            new("取", 1091, 175, 20, 24),
            new("已领取", 106, 176, 70, 24),
            new("400万", 1051, 224, 65, 22),
            new("点击领取", 633, 174, 64, 24),
        ];
        Assert.Equal(16, WarmSnowMultiplayer.ReadClaimed(words));
    }

    [Fact]
    public void LobbyPrefersAnOpenThreePlayerRoomAndSkipsRejectedRows()
    {
        var list = new WarmSnowMultiScreen(WarmSnowMultiPanel.List,
            Join: [new(1063, 345), new(1063, 437), new(1063, 531)],
            ThreePlayerRooms: 2, FourPlayerRooms: 1);
        Assert.Equal(1, WarmSnowMultiplayer.ChooseRoom(list, 0));
        Assert.Equal(2, WarmSnowMultiplayer.ChooseRoom(list, 2));
        Assert.Equal(0, WarmSnowMultiplayer.ChooseRoom(list, 6));
        Assert.Null(WarmSnowMultiplayer.ChooseRoom(list, 7));
        long sent = Qpc.Milliseconds(10000);
        Assert.False(WarmSnowMultiplayer.LobbyResponseExpired(sent, sent - 1));
        Assert.False(WarmSnowMultiplayer.LobbyResponseExpired(sent, sent + Qpc.Milliseconds(1000)));
        Assert.True(WarmSnowMultiplayer.LobbyResponseExpired(sent, sent + Qpc.Milliseconds(1450)));
    }

    [Theory]
    [InlineData("185-book-defense.jpg", true)]
    [InlineData("185-book-refresh-enabled.png", true)]
    [InlineData("real-buff-choice.png", false)]
    public void RealMultiplayerBuffUsesItsOwnButtonAndOnlyInActiveRound(string file, bool solo)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "global.json"))) root = root.Parent;
        if (root is null) return;
        string path = Path.Combine(root.FullName, solo ? "tests/fixtures/warm-snow" :
            "tests/fixtures/evidence/2026-12-14/snow-multi", file);
        if (!File.Exists(path)) return;
        using var bgr = Cv2.ImRead(path);
        Assert.False(bgr.Empty());
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(Path.Combine(root.FullName, "assets"), navigation: true, warmSnow: true);
        var (inactive, _) = reader.ReadWarmSnowMultiplayer(rgba);
        Assert.NotEqual(WarmSnowMultiPanel.BuffPick, inactive.Panel);
        var (buff, hud) = reader.ReadWarmSnowMultiplayer(rgba, mayChooseBook: true);
        if (solo)
        {
            Assert.NotEqual(WarmSnowMultiPanel.BuffPick, buff.Panel);
            return;
        }
        Assert.Null(hud);
        Assert.Equal(WarmSnowMultiPanel.BuffPick, buff.Panel);
        Assert.Equal("蓄养术", buff.Buff);
        Assert.InRange(buff.Action!.Value.X, 270, 302);
        Assert.InRange(buff.Action.Value.Y, 545, 592);

        // Same live frame, but hide the first card button. Fall back to the
        // verified third card, never the HP-cost card sitting in the middle.
        Cv2.Rectangle(rgba, new Rect(178, 535, 205, 66), Scalar.Black, -1);
        var (fallback, _) = reader.ReadWarmSnowMultiplayer(rgba, mayChooseBook: true);
        Assert.Equal("疾风骤雨", fallback.Buff);
        Assert.InRange(fallback.Action!.Value.X, 982, 1015);
        Cv2.Rectangle(rgba, new Rect(884, 535, 205, 66), Scalar.Black, -1);
        var (unknown, _) = reader.ReadWarmSnowMultiplayer(rgba, mayChooseBook: true);
        Assert.Equal(WarmSnowMultiPanel.BuffPick, unknown.Panel);
        Assert.Null(unknown.Action);
    }

    [Fact]
    public void FinalBossGateSurvivesAnOccludedHudButResetsForTheNextRound()
    {
        var gate = new WarmSnowFinalBossGate();
        Assert.False(gate.Observe(false));
        Assert.False(gate.Active);
        Assert.True(gate.Observe(true));
        Assert.True(gate.Active);
        Assert.False(gate.Observe(false));
        Assert.True(gate.Active);
        Assert.False(gate.Observe(true));
        gate.Reset();
        Assert.False(gate.Observe(false));
        Assert.False(gate.Active);
    }

    [Fact]
    public void WeaponNeedsVisibleCooldownInAdditionToTouchReceipt()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "global.json"))) root = root.Parent;
        if (root is null) return;
        string path = Path.Combine(root.FullName, "tests/fixtures/evidence/2026-12-14/snow-multi/weapon-cooling.png");
        if (!File.Exists(path)) return;
        using var bgr = Cv2.ImRead(path);
        Assert.False(bgr.Empty());
        using var cooling = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        var point = new ScreenPoint(380, 628);
        Assert.True(HayabusaWeapons.HasCenteredCooldown(cooling, point));
        using var ready = new Mat(720, 1280, MatType.CV_8UC4, Scalar.All(0));
        Cv2.Rectangle(ready, new Rect(450, 67, 350, 12), new Scalar(245, 18, 12, 255), -1);
        Cv2.Circle(ready, new Point(point.X, point.Y), 49, new Scalar(235, 235, 235, 255), 4);
        var weapons = new HayabusaWeapons(allowSecondStage: true) { RetryUnspent = true };
        long t = Qpc.Now;
        Assert.Null(weapons.Observe(ready, null, t, 618, confirmCooldown: true));
        Assert.Equal(point, weapons.Observe(ready, null, t + Qpc.Milliseconds(100), 618, confirmCooldown: true));
        weapons.Accepted(point, Task.FromResult(true));
        weapons.Observe(ready, null, t + Qpc.Milliseconds(200), 618, confirmCooldown: true);
        Assert.Null(weapons.CooldownConfirmed);
        weapons.Observe(cooling, null, t + Qpc.Milliseconds(300), 618, confirmCooldown: true);
        Assert.Equal(point, weapons.CooldownConfirmed);
        weapons.Observe(cooling, null, t + Qpc.Milliseconds(400), 618, confirmCooldown: true);
        Assert.Null(weapons.CooldownConfirmed);
    }

    [Theory]
    [InlineData("rewards-525w-claimed.png", true, 31, 5_250_000, null)]
    [InlineData("rewards-221w-mixed.png", true, 3, 2_210_000, 2)]
    [InlineData("rewards-hint-not-list.png", false, 0, 2_210_000, 0)]
    public void RewardTilesUseTheirClaimedAppearanceOnVerifiedList(string file, bool isList,
        int expected, int damage, int? next)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "global.json"))) root = root.Parent;
        Assert.NotNull(root);
        var path = Path.Combine(root.FullName, "tests/fixtures/evidence/2026-12-14/snow-multi", file);
        if (!File.Exists(path)) return;
        using var bgr = Cv2.ImRead(path);
        Assert.False(bgr.Empty());
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(Path.Combine(root.FullName, "assets"), navigation: true, warmSnow: true);
        var (screen, _) = reader.ReadWarmSnowMultiplayer(rgba);
        Assert.Equal(isList ? WarmSnowMultiPanel.List : WarmSnowMultiPanel.Tooltip, screen.Panel);
        Assert.Equal(expected, screen.ClaimedTiles);
        Assert.Equal(next, WarmSnowMultiplayer.NextClaim(damage,
            WarmSnowMultiplayer.EligibleClaimedTiles(damage, screen.ClaimedTiles), 0));
        Assert.Equal(0, WarmSnowMultiplayer.EligibleClaimedTiles(0, 31));
    }

    [Theory]
    [InlineData("right-weapon-first-ready.png", false)]
    [InlineData("right-weapon-cooling.png", false)]
    [InlineData("right-weapon-orange-followup.png", true)]
    public void RightWeaponRecastUsesItsOwnTimerRegardlessOfHue(string file, bool expected)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "global.json"))) root = root.Parent;
        Assert.NotNull(root);
        var path = Path.Combine(root.FullName, "tests/fixtures/evidence/2026-12-14/snow-multi", file);
        if (!File.Exists(path)) return;
        using var bgr = Cv2.ImRead(path);
        Assert.False(bgr.Empty());
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        var right = new ScreenPoint(900, 628);
        Assert.Equal(expected, HayabusaWeapons.HasSecondStageCue(rgba, right));
        if (file == "right-weapon-cooling.png")
        {
            using var flash = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
            using var from = new Mat(rgba, new Rect(right.X - 30, right.Y - 23, 61, 47));
            using var to = new Mat(flash, new Rect(right.X - 30, right.Y - 23, 61, 47));
            from.CopyTo(to);
            Cv2.Circle(flash, new Point(right.X, right.Y), 49, new Scalar(235, 235, 235, 255), 4);
            Assert.True(HayabusaWeapons.HasReadyLargeSlot(flash, right));
            Assert.True(HayabusaWeapons.HasCenteredCooldown(flash, right));
            var controller = new HayabusaWeapons(allowSecondStage: true, requireBossBar: false);
            Assert.Null(controller.Observe(flash, null, Qpc.Now, 618, confirmCooldown: true, singleReadyFrame: true));
        }
        if (!expected) return;
        using var removedTimer = rgba.Clone();
        using (var patch = new Mat(removedTimer, new Rect(853, 548, 90, 29)))
            patch.SetTo(Scalar.Black);
        Assert.False(HayabusaWeapons.HasSecondStageCue(removedTimer, right));
    }

    [Theory]
    [InlineData("he-luo-ninjutsu-expanded.png", true)]
    [InlineData("he-luo-dim-right-weapon.png", true)]
    [InlineData("he-luo-dim-round-result.png", false)]
    [InlineData("he-luo-relay-selection.png", false)]
    [InlineData("spectator.png", false)]
    [InlineData("rope-relay-overlay.png", false)]
    public void KnownRoundKeepsSkillsWithoutUnrelatedHudAndStopsOnExit(string file, bool active)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "global.json"))) root = root.Parent;
        Assert.NotNull(root);
        var path = Path.Combine(root.FullName, "tests/fixtures/evidence/2026-12-14/snow-multi", file);
        if (!File.Exists(path)) return;
        using var bgr = Cv2.ImRead(path);
        Assert.False(bgr.Empty());
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(Path.Combine(root.FullName, "assets"), navigation: true, warmSnow: true);
        var (unlatched, noRound) = reader.ReadWarmSnowMultiplayer(rgba);
        Assert.Null(noRound);
        Assert.NotEqual(WarmSnowMultiPanel.Combat, unlatched.Panel);
        var (latched, controls) = reader.ReadWarmSnowMultiplayer(rgba, mayChooseBook: true,
            readFinalBoss: false, confirmedFinalBoss: true);
        Assert.Equal(active, controls.HasValue);
        Assert.Equal(active, latched.Panel == WarmSnowMultiPanel.Combat);
        if (file == "he-luo-dim-right-weapon.png")
        {
            var right = new ScreenPoint(900, 628);
            Assert.True(HayabusaWeapons.HasReadyLargeSlot(rgba, right));
            Assert.False(TeamBattleHud.DisabledWeapon(rgba, right));
            using var buttons = rgba.Clone();
            foreach (var box in new[] { new Rect(108, 575, 177, 145), new Rect(1020, 560, 160, 160),
                new Rect(1178, 388, 102, 115), new Rect(328, 577, 363, 109) })
            {
                using var obscured = new Mat(buttons, box);
                obscured.SetTo(Scalar.Black);
            }
            var (hidden, stillLive) = reader.ReadWarmSnowMultiplayer(buttons, mayChooseBook: true,
                readFinalBoss: false, confirmedFinalBoss: true);
            Assert.Equal(WarmSnowMultiPanel.Combat, hidden.Panel);
            Assert.NotNull(stillLive);
            var weapons = new HayabusaWeapons(allowSecondStage: true);
            using var empty = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
            long time = Qpc.Now;
            Assert.Null(weapons.Observe(empty, null, time, 618, singleReadyFrame: true));
            Assert.Equal(right, weapons.Observe(buttons, null, time + Qpc.Milliseconds(1000), 618,
                singleReadyFrame: true));
        }
    }

    [Theory]
    [InlineData("he-luo-ninjutsu-before.png", false)]
    [InlineData("he-luo-ninjutsu-cutin.png", false)]
    [InlineData("he-luo-ninjutsu-expanded.png", true)]
    public void ExpandedNinjutsuWithWhiteArcUsesDisplacementAndArtwork(string file, bool expected)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "global.json"))) root = root.Parent;
        Assert.NotNull(root);
        var path = Path.Combine(root.FullName, "tests/fixtures/evidence/2026-12-14/snow-multi", file);
        if (!File.Exists(path)) return;
        using var bgr = Cv2.ImRead(path);
        Assert.False(bgr.Empty());
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var combat = new WarmSnowCombat(Path.Combine(root.FullName, "assets"), multiplayer: true);
        var controls = new WarmSnowBattleControls(false, default, default, default);
        if (!expected) Assert.Null(combat.Read(rgba, controls).FollowUp);
        var controlled = combat.Read(rgba, controls, chaining: true);
        if (expected)
        {
            Assert.Null(controlled.Ready);
            Assert.Equal(new ScreenPoint(84, 342), controlled.FollowUp);
            using var noFeathers = rgba.Clone();
            using (var outside = new Mat(noFeathers, new Rect(153, 250, 65, 195)))
                outside.SetTo(Scalar.Black);
            Assert.Null(combat.Read(noFeathers, controls).FollowUp);
            Assert.Equal(controlled, combat.Read(noFeathers, controls, chaining: true));
        }
        else Assert.Null(controlled.FollowUp);
    }

    [Theory]
    [InlineData("tooltip-100w.png", true)]
    [InlineData("tooltip-150w.png", true)]
    [InlineData("no-tooltip-tiers.png", false)]
    public void RewardHintCanFollowTheClaimedTier(string file, bool expected)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "global.json"))) root = root.Parent;
        Assert.NotNull(root);
        var path = Path.Combine(root.FullName, "tests/fixtures/evidence/2026-12-14/snow-multi", file);
        if (!File.Exists(path)) return; // Local live-frame fixtures are not in public builds.
        using var bgr = Cv2.ImRead(path);
        Assert.False(bgr.Empty());
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(Path.Combine(root.FullName, "assets"), navigation: true, warmSnow: true);
        var (page, _) = reader.ReadWarmSnowMultiplayer(rgba);
        Assert.Equal(expected ? WarmSnowMultiPanel.Tooltip : WarmSnowMultiPanel.List, page.Panel);
        if (expected) Assert.Equal(new ScreenPoint(320, 674), page.Action);
    }

    [Theory]
    [InlineData("he-luo-blue.png", true)]
    [InlineData("he-luo-red.png", true)]
    [InlineData("first-boss.png", false)]
    [InlineData("pre-boss.png", false)]
    [InlineData("spectator.png", false)]
    public void FinalBossNeedsRecognizedHeLuoAndBattleHud(string file, bool expected)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "global.json"))) root = root.Parent;
        if (root is null) return;
        string path = Path.Combine(root.FullName, "tests/fixtures/evidence/2026-12-14/snow-multi", file);
        if (!File.Exists(path)) return;
        using var bgr = Cv2.ImRead(path);
        Assert.False(bgr.Empty());
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(Path.Combine(root.FullName, "assets"), navigation: true, warmSnow: true);
        var (page, _) = reader.ReadWarmSnowMultiplayer(rgba);
        Assert.Equal(expected, WarmSnowMultiplayer.ReadFinalBossHud(reader, rgba));
        Assert.False(page.FinalBoss); // Both genuine He Luo frames were taken in spectator mode.
        if (!expected) return;

        // Build a controlled positive with the real boss HUD and the real local movement HUD.
        using var localBgr = Cv2.ImRead(Path.Combine(Path.GetDirectoryName(path)!, "battle.png"));
        using var local = localBgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var boss = new Mat(rgba, new Rect(365, 16, 520, 90));
        using var target = new Mat(local, new Rect(365, 16, 520, 90));
        boss.CopyTo(target);
        var (controlled, liveControls) = reader.ReadWarmSnowMultiplayer(local);
        Assert.NotNull(liveControls);
        Assert.True(controlled.FinalBoss);
        var (afterConfirmation, stillInCombat) = reader.ReadWarmSnowMultiplayer(local, readFinalBoss: false);
        Assert.NotNull(stillInCombat);
        Assert.Equal(controlled.Panel, afterConfirmation.Panel);
        Assert.False(afterConfirmation.FinalBoss);
    }

    [Theory]
    [InlineData("rope-transition-below.png", true, true)]
    [InlineData("rope-combat-above.png", true, false)]
    [InlineData("rope-relay-overlay.png", false, false)]
    public void OnlyConfirmedBelowInActiveMultiplayerCanFlipUp(string file, bool active, bool flip)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "global.json"))) root = root.Parent;
        if (root is null) return;
        string path = Path.Combine(root.FullName, "tests/fixtures/evidence/2026-12-14/snow-multi", file);
        if (!File.Exists(path)) return;
        using var bgr = Cv2.ImRead(path);
        Assert.False(bgr.Empty());
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(Path.Combine(root.FullName, "assets"), navigation: true, warmSnow: true);
        if (file == "rope-transition-below.png")
        {
            var (_, outsideCombat) = reader.ReadWarmSnowMultiplayer(rgba);
            Assert.Null(WarmSnowRopeDodge.KeepAboveTarget(outsideCombat));
        }
        var (_, controls) = reader.ReadWarmSnowMultiplayer(rgba, mayChooseBook: true);
        Assert.Equal(active, controls.HasValue);
        var target = WarmSnowRopeDodge.KeepAboveTarget(controls);
        Assert.Equal(flip, target.HasValue);
        if (flip) Assert.InRange(target!.Value.X, 1045, 1139);
    }

    [Theory]
    [InlineData("list-empty.png", "List", false, false)]
    [InlineData("list-open.png", "List", false, false)]
    [InlineData("join-full.png", "List", false, false)]
    [InlineData("join-failed.png", "List", false, false)]
    [InlineData("refresh-cooldown.png", "List", false, false)]
    [InlineData("list-with-3-and-4.png", "List", false, false)]
    [InlineData("room-join.png", "Room", true, false)]
    [InlineData("room-ready.png", "Room", false, true)]
    [InlineData("battle.png", "Combat", false, false)]
    [InlineData("spectator.png", "Spectator", false, false)]
    [InlineData("result.png", "Results", true, false)]
    [InlineData("tooltip.png", "Tooltip", true, false)]
    [InlineData("solo.png", "Unknown", false, false)]
    public void RealMultiplayerScreensDoNotTreatBattleOrSettlementAsDailyProgress(
        string file, string expected, bool hasAction, bool ready)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "global.json"))) root = root.Parent;
        if (root is null) return;
        string dir = Path.Combine(root.FullName, "tests/fixtures/evidence/2026-12-14/snow-multi");
        if (!Directory.Exists(dir)) return;
        using var bgr = Cv2.ImRead(Path.Combine(dir, file));
        Assert.False(bgr.Empty());
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(Path.Combine(root.FullName, "assets"), navigation: true, warmSnow: true);
        var (page, controls) = reader.ReadWarmSnowMultiplayer(rgba);
        Assert.Equal(expected, page.Panel.ToString());
        Assert.Equal(ready, page.Ready);
        if (expected != "List") Assert.Equal(hasAction, page.Action.HasValue);
        if (file == "list-open.png") Assert.Contains(page.Join!, p => p.HasValue);
        if (file == "list-empty.png") Assert.DoesNotContain(page.Join!, p => p.HasValue);
        if (file is "join-full.png" or "join-failed.png")
        {
            Assert.True(page.JoinRejected);
            Assert.Null(page.Action);
        }
        if (file == "refresh-cooldown.png")
        {
            Assert.True(page.RefreshCooling);
            Assert.Null(page.Action);
            Assert.Contains(page.Join!, p => p.HasValue);
        }
        if (file == "list-with-3-and-4.png")
        {
            Assert.Equal(2, page.ThreePlayerRooms);
            Assert.Equal(1, page.FourPlayerRooms);
            Assert.Equal(1, WarmSnowMultiplayer.ChooseRoom(page, 0));
        }
        Assert.Equal(expected == "Combat", controls.HasValue);
    }
}
