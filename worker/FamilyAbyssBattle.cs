using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class FamilyAbyssBattle(string assets, Action<string>? status = null) : IDisposable
{
    private readonly BountyBattleReader reader = new(assets, readGroundCoins: true);
    private readonly BattleMovement movement = new();
    private readonly RaceAvoidance avoidance = new();
    private readonly RopeBossAvoidance ropeAvoidance = new(assets);
    private readonly HayabusaWeapons weapons = new();
    private readonly Mat relayPrice = new();
    private readonly Mat portraitScores = new();
    private Mat? nextPortrait;
    private long generation, lowCoinsUntil, dodgeUntil, lastSkill, lastWeapon, lastRelay;
    private int relays, submittedRemaining, spent, pendingPrice, originalRelayChoices;
    private string relayNotice = "";
    private Task<bool>? relayPress;
    private bool fighting;
    private BountyTerrain terrain;

    public static bool IsAbyssHud(Mat rgba)
    {
        // The two small arrows by the six-card belt sit below the playfield in both ground and rope layouts.
        if (Bright(820, 477) && Bright(806, 481) && Bright(828, 481) &&
            Bright(802, 489) && Bright(824, 489) && Bright(810, 494) &&
            !Bright(807, 476) && !Bright(824, 494) && !Bright(815, 485)) return true;
        // The arrows disappear as cards are used. Abyss still shows multiple teammates side by side.
        int memberBars = 0;
        foreach (int x in new[] { 1097, 1156, 1214 })
        {
            if (MemberHealth(x, 115) || MemberHealth(x, 162)) memberBars++;
            if (memberBars >= 2) return true;
        }
        return false;

        bool Bright(int x, int y) => WeekendVision.Minimum(rgba.At<Vec4b>(y, x)) >= 190;
        bool MemberHealth(int x, int y)
        {
            int red = 0;
            for (int i = 0; i < 8; i++)
            {
                var p = rgba.At<Vec4b>(y + i * 4, x);
                if (p is { Item0: >= 157 and <= 161, Item1: >= 51 and <= 55, Item2: >= 51 and <= 55 }) red++;
            }
            return red >= 3;
        }
    }

    public bool TryRelay(FrameStamp frame, Mat rgba, TouchLoop touch, int first, int second, bool allowPaidRelay = false)
    {
        if (!XumiVision.RelayVisible(rgba)) return false;
        ExitCombat(frame, touch);
        int slot = relays switch { 0 => first, 1 => second, _ => 0 };
        if (slot is < 1 or > 3 || relayPress is { IsCompleted: false } ||
            frame.CapturedAt - lastRelay < Qpc.Milliseconds(550)) return true;
        int remaining = ReadRelayDigit(rgba, new Rect(688, 102, 18, 28), tries: true);
        if (remaining is not (1 or 2)) return RelayWait("等待确认本局剩余接力次数。");
        if (relayPress is { IsCompletedSuccessfully: true, Result: false })
        {
            // No physical down occurred. Retrying the same selector is safe.
            relayPress = null;
            submittedRemaining = 0;
            pendingPrice = 0;
        }
        if ((submittedRemaining != 0 && remaining >= submittedRemaining) || relayPress is not null) return true;
        // Fewer than three deployed teammates may be centered differently. Each price has a green coin.
        using var priceRow = new Mat(rgba, new Rect(250, 425, 780, 52));
        Cv2.InRange(priceRow, new Scalar(0, 115, 30, 0), new Scalar(140, 255, 175, 255), relayPrice);
        Cv2.FindContours(relayPrice, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var centers = contours.Where(c => Cv2.ContourArea(c) is >= 230 and <= 570).Select(Cv2.BoundingRect)
            .Where(r => r.Width is >= 19 and <= 29 && r.Height is >= 23 and <= 33)
            .Select(r => 250 + r.X + 35).Order().ToArray();
        if (centers.Length is 0 or > 3) return RelayWait("等待确认接力候选人数。");
        int x;
        if (relays == 1)
        {
            if (nextPortrait is null) return RelayWait("首轮候选中未找到配置的第二接力位置。");
            // The first ninja may disappear from the lineup. Follow the second ninja's portrait.
            using var lineup = new Mat(rgba, new Rect(250, 306, 780, 78));
            Cv2.MatchTemplate(lineup, nextPortrait, portraitScores, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(portraitScores, out _, out double score, out _, out var at);
            int found = 250 + at.X + nextPortrait.Width / 2;
            x = centers.FirstOrDefault(center => Math.Abs(center - found) < 12);
            if (score < .88 || x == 0)
            {
                // After a relay the used ninja is removed. Remaining portraits are centered in their original order.
                int shifted = second - (second > first ? 1 : 0);
                bool centered = Math.Abs((centers[0] + centers[^1]) / 2 - 648) < 12 &&
                    (centers.Length == 1 || centers[1] - centers[0] is >= 195 and <= 210);
                if (!centered || centers.Length != originalRelayChoices - 1 || shifted < 1 || shifted > centers.Length)
                    return RelayWait("等待确认第二接力忍者头像或剩余候选顺序。");
                x = centers[shifted - 1];
            }
        }
        else
        {
            if (slot > centers.Length) return true;
            x = centers[slot - 1];
            if (relays == 0 && second > 0 && second <= centers.Length && first != 0)
            {
                using var next = new Mat(rgba, new Rect(centers[second - 1] - 28, 320, 56, 55));
                next.CopyTo(nextPortrait ??= new Mat());
            }
        }
        int price = ReadRelayDigit(rgba, new Rect(x - 8, 439, 47, 34), tries: false);
        if (price < 0) return RelayWait("等待确认接力价格为0或5勾玉。");
        if (price != 0 && !(allowPaidRelay && price == 5 && spent + price <= 10))
            return RelayWait("当前接力价格超出本场授权。");
        var pressed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (new GameScreen(frame, GameScene.Unknown).TapAt(new(x, 350), touch, holdMs: 55, pressed: pressed))
        {
            relayPress = pressed.Task;
            submittedRemaining = remaining;
            if (relays == 0) originalRelayChoices = centers.Length;
            pendingPrice = price;
            lastRelay = frame.CapturedAt;
            status?.Invoke($"家族深渊已提交第 {relays + 1} 次接力，选择位置 {slot}，价格 {price} 勾玉。");
        }
        return true;

        bool RelayWait(string reason)
        {
            if (relayNotice != reason) status?.Invoke(reason);
            relayNotice = reason;
            return true;
        }
    }

    public bool Update(FrameStamp frame, Mat rgba, TouchLoop touch, bool usePercentCards)
    {
        if (generation != frame.Generation)
        {
            ExitCombat(frame, touch);
            generation = frame.Generation;
        }
        // The bounty reader remembers the boss across missing frames. Cards need the bar on this frame.
        reader.Reset();
        var state = reader.Read(frame, rgba, chargeThroughoutBattle: true);
        if (!state.Active)
        {
            ExitCombat(frame, touch);
            return false;
        }
        if (relayPress is { IsCompletedSuccessfully: true, Result: true })
        {
            relays++;
            spent += pendingPrice;
            pendingPrice = 0;
            status?.Invoke($"已确认家族深渊第 {relays} 次接力进入战斗，本场累计 {spent} 勾玉。");
            relayPress = null;
            relayNotice = "";
        }
        fighting = true;
        var screen = new GameScreen(frame, GameScene.Battle);
        bool barVisible = state.Terrain == BountyTerrain.Boss;
        if (!barVisible && terrain == BountyTerrain.Boss)
            state = state with { Terrain = BountyTerrain.Boss };
        bool boss = state.Terrain == BountyTerrain.Boss;
        long now = frame.CapturedAt;
        if (terrain != state.Terrain)
        {
            terrain = state.Terrain;
            status?.Invoke(terrain switch
            {
                BountyTerrain.Ground => "家族深渊已识别地面跑道。",
                BountyTerrain.Rope => "家族深渊已识别绳索。",
                _ => "家族深渊已识别 Boss 血条。"
            });
        }
        if (state.OnRope)
        {
            movement.Stop(frame, touch);
            avoidance.Reset();
            dodgeUntil = lowCoinsUntil = 0;
        }
        // On the rope the character stays still unless a supported boss attack has been confirmed.
        bool dodgingBoss = ropeAvoidance.Update(state, rgba, touch);
        if (!state.OnRope)
        {
            if (state.LowCoinBand) lowCoinsUntil = now + Qpc.Milliseconds(300);
            if (now >= dodgeUntil && avoidance.Dodge(rgba, [], now) is { } dodge)
            {
                movement.Stop(frame, touch);
                if (screen.TapAt(dodge, touch, finger: 5, holdMs: 35))
                    dodgeUntil = now + Qpc.Milliseconds(280);
            }
            else if (!boss && now >= dodgeUntil)
                movement.GroundSkate(frame, touch, stayLow: now < lowCoinsUntil);
            else if (boss)
                movement.Stop(frame, touch);
        }
        if (dodgingBoss) return true;
        var skill = state.FollowUpNinjutsu ?? AbyssVision.FullFamilyGauge(rgba, state.Ninjutsu is { Y: > 350 });
        if (skill is { } point && now - lastSkill >= Qpc.Milliseconds(230) && screen.TapAt(point, touch))
        {
            if (now - lastSkill > Qpc.Milliseconds(1000)) status?.Invoke($"家族深渊已提交忍术 ({point.X},{point.Y})。");
            lastSkill = now;
        }
        var weapon = weapons.Observe(rgba, null, now, outerSlotsOnly: true);
        if (weapon is { } ready && now - lastWeapon >= Qpc.Milliseconds(75))
        {
            var pressed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (screen.TapAt(ready, touch, finger: 4, pressed: pressed))
            {
                weapons.Accepted(ready, pressed.Task);
                lastWeapon = now;
                status?.Invoke($"家族深渊已提交就绪武器 ({ready.X},{ready.Y})。");
            }
        }
        if (barVisible) UseCards(screen, rgba, touch, usePercentCards);
        return true;
    }

    private void ExitCombat(FrameStamp frame, TouchLoop touch)
    {
        if (!fighting) return;
        fighting = false;
        terrain = BountyTerrain.Unconfirmed;
        movement.Stop(frame, touch);
        for (int id = 3; id <= 5; id++) touch.Revoke(frame, id);
        avoidance.Reset();
        ropeAvoidance.Reset();
        weapons.Reset();
        lowCoinsUntil = dodgeUntil = lastWeapon = lastSkill = 0;
    }

    public void Reset(FrameStamp frame, TouchLoop touch)
    {
        ExitCombat(frame, touch);
        relayPress = null;
        relays = submittedRemaining = spent = pendingPrice = 0;
        originalRelayChoices = 0;
        relayNotice = "";
        nextPortrait?.Dispose();
        nextPortrait = null;
        lastRelay = 0;
        ClearCards();
    }

    private static readonly byte[] Zero = [60,126,102,227,195,195,195,195,227,102,126,28];
    private static readonly byte[] Five = [124,124,4,6,62,126,96,192,224,98,127,28];
    private static readonly byte[] NarrowFive = [252,252,12,6,62,126,224,192,192,227,127,60];
    private static readonly byte[] One = [254,255,240,240,240,240,240,240,240,240,240,240];
    private static readonly byte[] Two = [8,126,119,99,99,112,56,28,30,14,255,127];

    private int ReadRelayDigit(Mat rgba, Rect area, bool tries)
    {
        using var crop = new Mat(rgba, area);
        Cv2.InRange(crop, new Scalar(213, 213, 213, 0), Scalar.All(255), relayPrice);
        Cv2.FindContours(relayPrice, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var digits = contours.Where(c => Cv2.ContourArea(c) > 7).Select(Cv2.BoundingRect).ToArray();
        if (digits.Length != 1 || digits[0] is not { Height: >= 19 and <= 25, Width: >= 7 and <= 19 } bounds)
            return -1;
        using var glyph = new Mat(relayPrice, bounds);
        using var bits = glyph.Resize(new Size(8, 12), interpolation: InterpolationFlags.Area);
        Span<byte> signature = stackalloc byte[12];
        signature.Clear();
        for (int y = 0; y < 12; y++)
            for (int x = 0; x < 8; x++)
                if (bits.At<byte>(y, x) > 125) signature[y] |= (byte)(1 << x);
        int first = Distance(signature, tries ? One : Zero);
        int second = tries ? Distance(signature, Two) :
            Math.Min(Distance(signature, Five), Distance(signature, NarrowFive));
        if (Math.Abs(first - second) < 10) return -1;
        if (tries) return first <= 9 ? 1 : second <= 14 ? 2 : -1;
        Cv2.FindContours(glyph, out Point[][] outlines, out HierarchyIndex[] tree, RetrievalModes.CComp,
            ContourApproximationModes.ApproxSimple);
        int holes = Enumerable.Range(0, outlines.Length).Count(i => tree[i].Parent >= 0 && Cv2.ContourArea(outlines[i]) >= 5);
        return first <= 7 && holes == 1 ? 0 : second <= 6 && holes == 0 ? 5 : -1;

        static int Distance(ReadOnlySpan<byte> actual, ReadOnlySpan<byte> expected)
        {
            int distance = 0;
            for (int y = 0; y < actual.Length; y++)
                distance += System.Numerics.BitOperations.PopCount((uint)(actual[y] ^ expected[y]));
            return distance;
        }
    }

    private sealed record Card(Mat[] Templates, bool Percent)
    {
        internal ScreenPoint? Seen;
        internal long LastAttempt;
    }
    private readonly List<Card> cards = [];
    private readonly Mat cardGray = new(), cardHud = new(), cardScores = new();
    private long lastCardScan;
    private int cardIndex;

    public void RememberCard(Mat rgba, Rect artwork, bool percent)
    {
        using var icon = new Mat(rgba, artwork);
        using var gray = icon.CvtColor(ColorConversionCodes.RGBA2GRAY);
        Cv2.MeanStdDev(gray, out _, out var deviation);
        if (deviation.Val0 < 12) return;
        var templates = new List<Mat>();
        foreach (int width in new[] { 23, 24, 25 })
        {
            int height = Math.Max(1, gray.Height * width / gray.Width);
            templates.Add(gray.Resize(new Size(width, height), interpolation: InterpolationFlags.Area));
        }
        cards.Add(new(templates.ToArray(), percent));
    }

    private void UseCards(GameScreen screen, Mat rgba, TouchLoop touch, bool usePercentCards)
    {
        long now = screen.Frame.CapturedAt;
        if (cards.Count == 0 || now - lastCardScan < Qpc.Milliseconds(80)) return;
        lastCardScan = now;
        // Scan the two action rows only. Passive effects also show the card artwork beside the timer.
        for (int i = 0; i < cards.Count; i++)
        {
            int selected = cardIndex;
            var card = cards[selected];
            cardIndex = (cardIndex + 1) % cards.Count;
            if (card.Percent && !usePercentCards || now - card.LastAttempt < Qpc.Milliseconds(800)) continue;
            var belt = new Rect(475, 521, 325, 198);
            using var hud = new Mat(rgba, belt);
            Cv2.CvtColor(hud, cardGray, ColorConversionCodes.RGBA2GRAY);
            Cv2.Resize(cardGray, cardHud, default, .5, .5, InterpolationFlags.Area);
            double best = .84;
            ScreenPoint? found = null;
            foreach (var template in card.Templates)
            {
                Cv2.MatchTemplate(cardHud, template, cardScores, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(cardScores, out _, out double score, out _, out var at);
                if (score <= best) continue;
                best = score;
                found = new(belt.X + at.X * 2 + template.Width, belt.Y + at.Y * 2 + template.Height);
            }
            bool stable = found is { } p && card.Seen is { } q && Math.Abs(p.X - q.X) <= 5 && Math.Abs(p.Y - q.Y) <= 5;
            card.Seen = found;
            if (found is not null && !stable) cardIndex = selected;
            if (stable && now - lastWeapon >= Qpc.Milliseconds(80) &&
                screen.TapAt(found!.Value, touch, finger: 4, holdMs: 55))
            {
                card.LastAttempt = now;
                status?.Invoke($"家族深渊已提交{(card.Percent ? "百分比" : "装备")}卡牌 ({found.Value.X},{found.Value.Y})。");
            }
            return;
        }
    }

    private void ClearCards()
    {
        foreach (var card in cards)
            foreach (var template in card.Templates)
                template.Dispose();
        cards.Clear();
        cardIndex = 0;
        lastCardScan = 0;
    }

    public void Dispose()
    {
        ClearCards();
        cardScores.Dispose();
        cardHud.Dispose();
        cardGray.Dispose();
        relayPrice.Dispose();
        nextPortrait?.Dispose();
        portraitScores.Dispose();
        avoidance.Dispose();
        ropeAvoidance.Dispose();
        reader.Dispose();
    }
}
