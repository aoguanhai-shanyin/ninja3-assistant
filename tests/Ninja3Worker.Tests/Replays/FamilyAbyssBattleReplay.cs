using OpenCvSharp;

namespace Ninja3Worker;

internal static class FamilyAbyssBattleReplay
{
    private const string CaptureDirectory = "tests/fixtures/evidence/2026-11-27/";
    internal const string EquippedCards = CaptureDirectory + "daily-exploration/194254-abyss152-quickequip.png";
    internal const string BossWithCards = CaptureDirectory + "family-abyss-152/boss-cards.png";
    internal const string FirstRelay = CaptureDirectory + "family-abyss-152/relay-5-two-left.png";

    public static Task<object> Verify(string repository, string assets, bool guardOnly = false) =>
        Replay(assets, guardOnly, path =>
        {
            using var image = Cv2.ImRead(Path.Combine(repository, path));
            if (image.Size() != new Size(1280, 720))
                throw new InvalidOperationException($"家族深渊战斗回放：{path}");
            return image.CvtColor(ColorConversionCodes.BGR2RGBA);
        });

    internal static async Task<object> Replay(string assets, bool guardOnly, Func<string, Mat> read)
    {
        using var cardPage = read(EquippedCards);
        using var boss = read(BossWithCards);
        using var paid = read(FirstRelay);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        var events = new List<string>();
        using var combat = new FamilyAbyssBattle(assets, events.Add);
        await touch.Initialized;
        long sequence = 0;
        FrameStamp Stamp()
        {
            if (!touch.TryStamp(++sequence, out var stamp)) throw new InvalidOperationException("无法生成回放帧。");
            return stamp;
        }
        // Exercise both card policies on the same battle frame.
        Rect artwork = new(294, 170, 70, 70);
        if (guardOnly)
        {
            await CheckFirstRelayGuard();
            return new { verified = true, guardAfterRelay = true };
        }

        const string fixture = "tests/fixtures/evidence/2026-11-27/family-abyss-152/";
        using var ground = read(fixture + "preboss-ground.png");
        using var rope = read(fixture + "preboss-rope.png");
        using var relay = read("tests/fixtures/experiments/abyss/2026-11-20/run-30.png");
        using var room = read("tests/fixtures/evidence/2026-11-27/daily-exploration/194152-abyss152-room.png");
        using var spentCards = read(fixture + "boss-spent-cards.png");
        using var bounty = read("tests/fixtures/runtime/daily-cleanup/runs/20261119-144753-036000-bounty-S/0037-battle.png");
        using var darkPaid = read(fixture + "relay-5-two-left-dark.png");
        using var threeChoices = read(fixture + "relay-three-choices.png");
        using var twoChoices = read(fixture + "relay-two-choices.png");
        using var middle = read(fixture + "relay-partial-skill.png");
        using var charged = read("tests/fixtures/runtime/daily-cleanup/runs/20261117-101325-011400-bounty-A/0006-battle.png");
        using var nearlyCharged = read(fixture + "blue-nearly-full.png");
        using var nearRelay = read(fixture + "relay-nearly-full.png");
        using var fullThird = read(fixture + "third-relay-full.png");
        bool CardTapped() => device.Presses.Any(p => Math.Abs(p.X - 522) < 4 && Math.Abs(p.Y - 568) < 4);
        Check(new[] { ground, rope, boss, spentCards }.All(FamilyAbyssBattle.IsAbyssHud) &&
              !new[] { room, paid, cardPage, bounty }.Any(FamilyAbyssBattle.IsAbyssHud), "深渊战斗 HUD 判定错误");
        Check(new[] { middle, spentCards, nearlyCharged, nearRelay }.All(im => NinjutsuGauge.FindFull(im) is null),
            "上位或中位忍术的光环仍有缺口");
        foreach (var (sourceFrame, center) in new[] {
            (fullThird, new ScreenPoint(82, 338)), (charged, new ScreenPoint(75, 374)) })
        {
            // Both layouts can charge on the approach. Only a Boss HUD should actually spend the charge.
            using var bossReady = sourceFrame.Clone();
            var header = new Rect(365, 15, 610, 90);
            using var bar = new Mat(boss, header);
            using var atBoss = new Mat(bossReady, header);
            bar.CopyTo(atBoss);
            combat.Update(Stamp(), bossReady, touch, false);
            Check(SpinWait.SpinUntil(() => device.Presses.Any(p => Math.Abs(p.X - center.X) <= 4 &&
                Math.Abs(p.Y - center.Y) <= 6), 700), "Boss 出现后未释放真实满环忍术");
            combat.Reset(Stamp(), touch);
        }
        using (var fullMiddle = middle.Clone())
        using (var source = new Mat(charged, new Rect(5, 304, 140, 140)))
        using (var target = new Mat(fullMiddle, new Rect(4, 160, 120, 120)))
        {
            Cv2.Resize(source, target, target.Size());
            Check(NinjutsuGauge.FindFull(fullMiddle) == new ScreenPoint(64, 220), "中位忍术满环未识别");
        }

        Check(combat.Update(Stamp(), ground, touch, false), "未识别地面");
        Check(SpinWait.SpinUntil(() => device.Presses.Any(p => p == new ScreenPoint(190, 620)), 800), "地面未发起滑板");
        Check(combat.Update(Stamp(), rope, touch, false), "未识别绳索");
        await Task.Delay(30);
        int movement = Moves();
        await Task.Delay(200);
        Check(movement == Moves(), "绳索上仍有移动输入");
        Check(!combat.Update(Stamp(), room, touch, false), "误将组队页识别为战斗");
        combat.RememberCard(cardPage, artwork, true);
        for (int i = 0; i < 3; i++)
        {
            Check(combat.Update(Stamp(), boss, touch, false), "未识别 Boss");
            await Task.Delay(240);
        }
        Check(!CardTapped(), "条件未到已释放百分比卡");
        for (int i = 0; i < 4 && !CardTapped(); i++)
        {
            combat.Update(Stamp(), boss, touch, true);
            await Task.Delay(250);
        }
        Check(CardTapped(), "达到条件后未点击卡牌");
        combat.Reset(Stamp(), touch);
        using (var talent = read("tests/fixtures/evidence/2026-11-27/daily-exploration/203650-abyss152-pet-final-talent.png"))
        using (var icon = new Mat(talent, new Rect(472, 563, 70, 70)))
        using (var equipped = cardPage.Clone())
        using (var equippedIcon = new Mat(equipped, artwork))
        using (var withBoss = boss.Clone())
        using (var beforeBoss = ground.Clone())
        {
            // 152 has not learned this talent. Put the observed talent art into the real equipment and HUD layouts.
            icon.CopyTo(equippedIcon);
            var action = new Rect(611, 544, 48, 48);
            using (var inBattle = new Mat(withBoss, action)) Cv2.Resize(icon, inBattle, action.Size);
            using (var onTrack = new Mat(beforeBoss, action)) Cv2.Resize(icon, onTrack, action.Size);
            combat.RememberCard(equipped, artwork, percent: true);
            bool Released() => device.Presses.Any(p => Math.Abs(p.X - 635) < 4 && Math.Abs(p.Y - 568) < 4);
            for (int i = 0; i < 3; i++)
            {
                combat.Update(Stamp(), beforeBoss, touch, true);
                await Task.Delay(110);
            }
            Check(!Released(), "未见Boss血条已释放顽爆全场");
            for (int i = 0; i < 3; i++)
            {
                combat.Update(Stamp(), withBoss, touch, false);
                await Task.Delay(110);
            }
            Check(!Released(), "条件未到已释放顽爆全场");
            for (int i = 0; i < 5 && !Released(); i++)
            {
                combat.Update(Stamp(), withBoss, touch, true);
                await Task.Delay(110);
            }
            Check(Released(), "Boss血条与条件满足后未释放顽爆全场");
        }
        combat.Reset(Stamp(), touch);
        await CheckFirstRelayGuard();
        var count = new Rect(688, 102, 18, 28);
        using (var firstLeft = new Mat(relay, count))
        using (var onSecond = new Mat(paid, count)) firstLeft.CopyTo(onSecond);
        combat.TryRelay(Stamp(), paid, touch, 2, 1, true);
        combat.TryRelay(Stamp(), paid, touch, 2, 1, true);
        Check(SpinWait.SpinUntil(() => device.Presses.Contains(new(445, 350)), 700), "未按第二接力位置1");
        combat.Update(Stamp(), rope, touch, false);
        await Task.Delay(600);
        combat.TryRelay(Stamp(), paid, touch, 2, 1, true);
        Check(device.Presses.Count(p => p.Y == 350) == 2, "超出本场两次接力");
        combat.Reset(Stamp(), touch);
        combat.TryRelay(Stamp(), darkPaid, touch, 1, 2, true);
        Check(SpinWait.SpinUntil(() => device.Presses.Count(p => p.Y == 350 && p.X == 445) == 2, 700),
            "深色背景下未确认剩余两次与第一位价格5");
        combat.Reset(Stamp(), touch);
        // The first render can catch a portrait fading in. The next selector has exactly two centered choices.
        Cv2.Rectangle(threeChoices, new Rect(610, 308, 82, 81), Scalar.Black, -1);
        int before = device.Presses.Count(p => p.Y == 350);
        combat.TryRelay(Stamp(), threeChoices, touch, 1, 2, true);
        Check(SpinWait.SpinUntil(() => device.Presses.Count(p => p.Y == 350) == before + 1, 700), "首位未接力");
        combat.Update(Stamp(), rope, touch, false);
        await Task.Delay(600);
        combat.TryRelay(Stamp(), twoChoices, touch, 1, 2, true);
        combat.TryRelay(Stamp(), twoChoices, touch, 1, 2, true);
        Check(SpinWait.SpinUntil(() => device.Presses.Contains(new(547, 350)), 700), "左移后的第二接力位置错误");
        return new { verified = true, groundSkate = true, ropeStill = true, chargedSkill = true,
            percentCardGate = true, guardAfterRelay = true, seasonTalentReplay = true, paidLimit = 10, relayOrder = new[] { 2, 1 } };

        async Task CheckFirstRelayGuard()
        {
            combat.RememberCard(cardPage, artwork, percent: false, guard: true);
            int GuardPresses() => device.Presses.Count(p => Math.Abs(p.X - 522) < 4 && Math.Abs(p.Y - 568) < 4);
            int beforeRelay = GuardPresses();
            for (int i = 0; i < 4; i++)
            {
                Check(combat.Update(Stamp(), boss, touch, true), "未识别接力前的 Boss 画面");
                await Task.Delay(110);
            }
            Check(GuardPresses() == beforeRelay, "普通 Boss 帧提前释放了保命卡");
            int logStart = events.Count;
            Check(combat.TryRelay(Stamp(), paid, touch, 2, 1), "未识别接力页");
            using (var obscuredPrice = paid.Clone())
            {
                Cv2.Rectangle(obscuredPrice, new Rect(250, 425, 780, 52), Scalar.Black, -1);
                Check(combat.TryRelay(Stamp(), obscuredPrice, touch, 2, 1), "价格被遮时未保持接力页保护");
                Check(combat.TryRelay(Stamp(), paid, touch, 2, 1), "价格恢复后未保持接力页保护");
            }
            Check(events.Skip(logStart).SequenceEqual(new[] { "未授权付费接力，等待接力页结束。" }),
                "未授权接力不应重复识别价签或刷屏");
            await Task.Delay(80);
            Check(!device.Presses.Any(p => p.Y == 350), "未授权时已购买接力");
            using (var unknown = paid.Clone())
            {
                Cv2.Rectangle(unknown, new Rect(635, 439, 47, 34), Scalar.Black, -1);
                combat.TryRelay(Stamp(), unknown, touch, 2, 1, true);
                await Task.Delay(80);
                Check(!device.Presses.Any(p => p.Y == 350), "价格未知时已购买接力");
                using var five = new Mat(paid, new Rect(645, 444, 14, 22));
                using var tens = new Mat(unknown, new Rect(640, 444, 14, 22));
                using var units = new Mat(unknown, new Rect(657, 444, 14, 22));
                five.CopyTo(tens);
                five.CopyTo(units);
                combat.TryRelay(Stamp(), unknown, touch, 2, 1, true);
                await Task.Delay(80);
                Check(!device.Presses.Any(p => p.Y == 350), "两位数价格已购买接力");
            }
            combat.TryRelay(Stamp(), paid, touch, 2, 1, true);
            Check(SpinWait.SpinUntil(() => device.Presses.Any(p => p.Y == 350 && Math.Abs(p.X - 646) < 5), 700), "未按首选接力位置2");
            await Task.Delay(600);
            combat.TryRelay(Stamp(), paid, touch, 2, 1, true);
            Check(device.Presses.Count(p => p.Y == 350) == 1, "同一接力页重复购买");
            Check(GuardPresses() == beforeRelay, "接力选择页提前释放了保命卡");
            for (int i = 0; i < 9; i++)
            {
                combat.Update(Stamp(), boss, touch, false);
                await Task.Delay(180);
            }
            Check(GuardPresses() == beforeRelay + 1, "接力回到战斗 HUD 后应仅释放一次保命卡");
        }

        int Moves() => device.Presses.Count(p => p.X is 190 or 1090);
        static void Check(bool valid, string label)
        {
            if (!valid) throw new InvalidOperationException("家族深渊战斗回放：" + label);
        }
    }
}
