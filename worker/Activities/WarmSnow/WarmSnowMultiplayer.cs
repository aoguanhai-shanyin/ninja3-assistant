using System.Globalization;
using System.Text.RegularExpressions;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed partial class WarmSnowMultiplayer(string assets, OcrQueue ocr, Action<string> status)
    : IActivityStatus, IDeferredActivityHandoff
{
    public static IActivityStatus Create(string assets, OcrQueue ocr, Action<string> status) =>
        new WarmSnowMultiplayer(assets, ocr, status);

    internal const int Target = 4_000_000;
    internal static readonly int[] Targets = [1_000_000, 1_500_000, 2_000_000, 3_000_000, Target];
    private static readonly Rect DamageAndTiers = new(499, 152, 631, 95);
    private readonly GameScreenReader reader = new(assets, navigation: true, warmSnow: true);
    private readonly WarmSnowCombat combat = new(assets, multiplayer: true);
    private readonly WarmSnowRopeDodge dodge = new();
    private readonly ActivityHandoff handoff = new();
    private readonly Mat rgba = new(), ocrCrop = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WarmSnowMultiScreen screen, previous;
    private WarmSnowBattleControls? controls;
    private FrameStamp? request;
    private int? sample, dailyDamage, beforeRound;
    private int claimed, attemptedClaims, triedRooms, noGainRounds, pendingClaim = -1;
    private long nextTap, nextRead, listSince, roomSince, sceneSince, lastCombat, generation, unknownSince;
    private long joinSentAt, refreshSentAt, refreshNotBefore;
    private bool verified, sawResults, completed, wasInRound, waitingReward;
    private bool mayChooseBook;
    private WarmSnowFinalBossGate finalBoss;
    private int buffPickAttempts;
    private string? submittedBuff;
    private string? retry;
    private const string OcrRegion = "warm-snow-multi-daily";

    public Task Completion => completion.Task;
    public string CompletionStatus => "雪落多人：今日何罗神累计伤害已达 400 万，五档奖励均确认已领取。";
    public int CaptureRate => FrameLoop.MenuRate;
    public CaptureContext CaptureMode => controls.HasValue ||
        lastCombat != 0 && Qpc.Now - lastCombat < Qpc.Milliseconds(3000) ? CaptureContext.Combat : CaptureContext.Work;
    public bool IsExtra => false;
    public bool Parked => handoff.Parked;
    public void RequestHandoff(bool requested) => handoff.Requested = requested;
    public void Resume() { handoff.Reset(); listSince = 0; ResetReading(); }

    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        GameScreenReader.CopyUpright(pixels, rgba);
        bool sameGeneration = generation == frame.Generation;
        (screen, controls) = reader.ReadWarmSnowMultiplayer(rgba, mayChooseBook && sameGeneration,
            readFinalBoss: !sameGeneration || !finalBoss.Active,
            confirmedFinalBoss: sameGeneration && finalBoss.Active);
    }

    internal static (WarmSnowMultiScreen, WarmSnowBattleControls?) Read(GameScreenReader reader, Mat rgba,
        bool mayChooseBook = false, bool readFinalBoss = true, bool confirmedFinalBoss = false)
    {
        ScreenPoint? M(string name, Rect? area = null) =>
            area is { } r ? reader.MatchOptional($"warm-snow/multi-{name}", r) : reader.MatchOptional($"warm-snow/multi-{name}");
        if (mayChooseBook && ReadRoundBuff(reader) is { } buff) return (buff, null);
        if (M("result") is not null && M("result-personal") is not null)
            return (new(WarmSnowMultiPanel.Results, M("result-return")), null);
        if (mayChooseBook && M("relay-title") is not null)
            return (new(WarmSnowMultiPanel.Relay), null);
        if (M("spectator") is not null &&
            (!TeamBattleHud.HasBossBar(rgba) || WarmSnowBattleControls.ReadMultiplayer(reader, rgba) is null))
            return (new(WarmSnowMultiPanel.Spectator), null);
        // Establish a round once; its skills will not keep rechecking this HUD.
        if (!mayChooseBook && M("battle-emote") is not null &&
            WarmSnowBattleControls.ReadMultiplayer(reader, rgba) is { } hud)
            return (new(WarmSnowMultiPanel.Combat, FinalBoss: readFinalBoss && ReadFinalBossHud(reader, rgba)), hud);
        if (M("tooltip") is not null)
            return (new(WarmSnowMultiPanel.Tooltip, new(320, 674)), null);
        if (M("title") is not null && M("daily-damage") is not null && M("tier-400") is not null)
        {
            var join = new ScreenPoint?[3];
            int three = 0, four = 0;
            for (int row = 0; row < join.Length; row++)
            {
                join[row] = M("join", new(1023, 307 + row * 92, 86, 81));
                if (join[row] is null) continue;
                var count = new Rect(935, 324 + row * 92, 78, 52);
                if (M("room-three", count) is not null)
                    three |= 1 << row;
                else if (M("room-four", count) is not null)
                    four |= 1 << row;
            }
            int claimedTiles = 0;
            for (int tier = 0; tier < Targets.Length; tier++)
                if (M("reward-claimed", new Rect(652 + tier * 100, 163, 61, 45)) is not null)
                    claimedTiles |= 1 << tier;
            bool rejected = M("join-full") is not null || M("join-failed") is not null;
            bool cooling = M("refresh-cooldown") is not null;
            return (new(WarmSnowMultiPanel.List, rejected || cooling ? null : M("refresh"), new(47, 53), join,
                JoinRejected: rejected, RefreshCooling: cooling, ThreePlayerRooms: three, FourPlayerRooms: four,
                ClaimedTiles: claimedTiles), null);
        }
        if (M("room") is not null)
            return (new(WarmSnowMultiPanel.Room, M("ready"), new(66, 48), Ready: M("readied") is not null), null);

        var page = WarmSnowDailyPage.Read(reader, rgba);
        if (mayChooseBook && page.Panel == WarmSnowPanel.Unknown)
        {
            // Known round, no verified exit: skill readers only check their
            // own buttons. Missing movement controls merely disable movement.
            bool finalBossVisible = readFinalBoss && !confirmedFinalBoss && ReadFinalBossHud(reader, rgba);
            return (new(WarmSnowMultiPanel.Combat, FinalBoss: finalBossVisible),
                WarmSnowBattleControls.ReadMultiplayer(reader, rgba).GetValueOrDefault());
        }
        return (page.Panel switch
        {
            WarmSnowPanel.Home => new(WarmSnowMultiPanel.Home, page.Next),
            WarmSnowPanel.Maintenance => new(WarmSnowMultiPanel.Maintenance),
            WarmSnowPanel.Hall => new(WarmSnowMultiPanel.Hall, page.Next, page.Close),
            WarmSnowPanel.Landing => new(WarmSnowMultiPanel.Landing, M("entry"), page.Close),
            WarmSnowPanel.Reward => new(WarmSnowMultiPanel.Reward, page.Close),
            _ => default
        }, null);
    }

    internal static bool ReadFinalBossHud(GameScreenReader reader, Mat rgba) =>
        reader.MatchOptional("warm-snow/multi-he-luo-portrait") is not null && TeamBattleHud.HasBossBar(rgba);

    private static WarmSnowMultiScreen? ReadRoundBuff(GameScreenReader reader)
    {
        if (reader.MatchOptional("warm-snow/multi-buff-title") is null) return null;
        // The multiplayer cards have their own button per slot. Prefer a verified
        // non-damaging buff; don't choose an unknown card or the HP-cost flight buff.
        foreach (var (id, name) in BuffPriority)
        {
            for (int col = 0; col < 3; col++)
            {
                int offset = col * 355;
                if (reader.MatchOptional($"warm-snow/multi-buff-{id}", new Rect(173 + offset, 380, 225, 48)) is not null &&
                    reader.MatchOptional("warm-snow/multi-buff-select", new Rect(185 + offset, 538, 190, 64)) is { } button)
                    return new(WarmSnowMultiPanel.BuffPick, button, Buff: name);
            }
        }
        return new(WarmSnowMultiPanel.BuffPick);
    }

    private static readonly (string Id, string Name)[] BuffPriority =
        [("rage", "蓄养术"), ("shuriken", "疾风骤雨")];

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        if (completion.Task.IsCompleted || Parked) return;
        if (screen.Panel == WarmSnowMultiPanel.Maintenance)
        {
            completion.TrySetException(new ActivityMaintenanceException());
            return;
        }
        long now = Qpc.Now;
        if (generation != frame.Generation)
        {
            generation = frame.Generation;
            combat.Stop(frame, touch);
            dodge.Stop(frame, touch);
            ResetReading();
            ResetLobbyActions();
            ResetBook();
            finalBoss.Reset();
            nextTap = 0;
        }
        if (controls is { } hud)
        {
            unknownSince = 0;
            wasInRound = true;
            if (submittedBuff is { } buff)
                status($"雪落多人：已提交选择「{buff}」，选卡页已退出并回到战斗。");
            ResetBook();
            mayChooseBook = true;
            lastCombat = now;
            var live = new GameScreen(frame, GameScene.Battle);
            if (dodge.KeepAbove(live, touch, hud)) status("雪落多人：已提交上翻，保持绳上。");
            if (finalBoss.Observe(screen.FinalBoss))
                status("雪落多人：已确认何罗神，开放忍术和宗派技能。");
            combat.Decide(live, touch, rgba, hud, status, holdNinjutsu: !finalBoss.Active);
            return;
        }
        if (lastCombat != 0)
        {
            if (screen.Panel == WarmSnowMultiPanel.Unknown && finalBoss.Active &&
                now - lastCombat < Qpc.Milliseconds(3000) && combat.AwaitingVisibleBranch(now))
            {
                combat.ContinueVisibleBranch(new(frame, GameScene.Battle), touch, rgba, status);
                return;
            }
            if (screen.Panel != WarmSnowMultiPanel.Unknown || now - lastCombat > Qpc.Milliseconds(3000))
            {
                combat.Stop(frame, touch);
                dodge.Stop(frame, touch);
                lastCombat = 0;
            }
        }
        if (screen.Panel == WarmSnowMultiPanel.Unknown)
        {
            if (unknownSince == 0) unknownSince = now;
            if (now - unknownSince > Qpc.Milliseconds(wasInRound ? 660_000 : 75_000))
                completion.TrySetException(new TimeoutException("雪落多人未确认当前页面，保留伤害进度。"));
            return;
        }
        unknownSince = 0;
        if (previous.Panel != screen.Panel)
        {
            if (screen.Panel == WarmSnowMultiPanel.List)
            {
                // Closing an item hint cannot change damage. Keep the already verified value
                // so successive claimed tiers do not restart OCR until the list deadline.
                if (previous.Panel != WarmSnowMultiPanel.Tooltip) ResetReading();
                ResetLobbyActions();
                if (waitingReward && pendingClaim >= 0) claimed |= 1 << pendingClaim;
                waitingReward = false;
                pendingClaim = -1;
            }
            if (screen.Panel is WarmSnowMultiPanel.Spectator or WarmSnowMultiPanel.Results or
                WarmSnowMultiPanel.List or WarmSnowMultiPanel.Room or WarmSnowMultiPanel.Home or
                WarmSnowMultiPanel.Hall or WarmSnowMultiPanel.Landing)
            {
                ResetBook();
                finalBoss.Reset();
            }
            if (screen.Panel == WarmSnowMultiPanel.Room)
            {
                roomSince = now;
                if (joinSentAt != 0)
                    status($"雪落多人：已确认进队（提交至房间画面 {(frame.CapturedAt - joinSentAt) / (double)Qpc.Milliseconds(1000) * 1000:F0} 毫秒）。");
                nextTap = 0; // The room anchor is the join receipt; don't wait for the failure deadline.
            }
            sceneSince = now;
            previous = screen;
        }
        if (now < nextTap) return;

        switch (screen.Panel)
        {
            case WarmSnowMultiPanel.BuffPick:
                if (mayChooseBook && buffPickAttempts < 2 && screen.Buff is { } buff && Tap(screen.Action, 1100))
                {
                    submittedBuff = buff;
                    buffPickAttempts++;
                }
                break;
            case WarmSnowMultiPanel.Relay:
                // The relay selection spends resources. Wait for a real transition.
                break;
            case WarmSnowMultiPanel.Spectator:
                // The leaderboard can show damage from other bosses and other
                // players. Wait for real settlement, and never pay for revival.
                wasInRound = true;
                if (now - sceneSince > Qpc.Milliseconds(660_000))
                    completion.TrySetException(new TimeoutException("雪落多人观战未出现结算。"));
                break;
            case WarmSnowMultiPanel.Results:
                if (!sawResults)
                {
                    status("雪落多人：已结算，回读今日何罗神个人伤害。");
                    sawResults = true;
                }
                wasInRound = false;
                listSince = 0;
                Tap(screen.Action, 1800);
                break;
            case WarmSnowMultiPanel.Room:
                // Only a verified room button can return; never back out of loading/combat.
                if (now - roomSince > Qpc.Milliseconds(100_000)) Tap(screen.Back, 1800);
                else if (!screen.Ready && screen.Action is { } ready) Tap(ready, 1200);
                break;
            case WarmSnowMultiPanel.Reward:
                if (pendingClaim >= 0 && Tap(screen.Action, 1600)) waitingReward = true;
                break;
            case WarmSnowMultiPanel.Tooltip:
                if (pendingClaim >= 0 && Tap(screen.Action, 1200)) pendingClaim = -1;
                break;
            case WarmSnowMultiPanel.List:
                if (handoff.Requested) handoff.TryBegin();
                if (handoff.Returning || completed || retry is not null)
                {
                    Tap(screen.Back);
                    break;
                }
                if (listSince == 0) listSince = now;
                if (!verified && !ReadProgress(frame, now))
                {
                    if (now - listSince > Qpc.Milliseconds(20_000))
                        retry = "未读到稳定的今日何罗神伤害，未进房或领奖。";
                    break;
                }
                int damage = dailyDamage!.Value;
                claimed |= EligibleClaimedTiles(damage, screen.ClaimedTiles);
                if (sawResults)
                {
                    noGainRounds = beforeRound.HasValue && damage <= beforeRound.Value ? noGainRounds + 1 : 0;
                    sawResults = false;
                    if (damage < Target && noGainRounds >= 3)
                    {
                        retry = $"连续三场无计入伤害（当前 {damage:N0}／400 万），暂缓重试。";
                        break;
                    }
                }
                // If a submit returned straight to the same page, there is no
                // payout receipt. Do not repeat the same click on this visit.
                pendingClaim = -1;
                if (NextClaim(damage, claimed, attemptedClaims) is { } tier)
                {
                    if (Tap(new(682 + tier * 100, 187), 1500))
                    {
                        pendingClaim = tier;
                        attemptedClaims |= 1 << tier;
                    }
                    break;
                }
                if (damage >= Target)
                {
                    if (claimed == 31) completed = true;
                    else retry = "伤害已达 400 万，但还有奖励未确认领取；不再开战。";
                    break;
                }
                if (now - listSince > Qpc.Milliseconds(150_000))
                {
                    retry = "未加入可开战的公开房，保留多人日常进度，稍后重试。";
                    break;
                }
                // Read the next real list frame while the game's refresh button cools down.
                // Never let the refresh cooldown block an already visible join button.
                if (refreshSentAt != 0)
                {
                    if (frame.CapturedAt <= refreshSentAt) break;
                    if (screen.RefreshCooling) triedRooms = 0;
                    else if (!LobbyResponseExpired(refreshSentAt, frame.CapturedAt)) break;
                    refreshSentAt = 0;
                }
                if (joinSentAt != 0)
                {
                    if (frame.CapturedAt <= joinSentAt ||
                        !screen.JoinRejected && !LobbyResponseExpired(joinSentAt, frame.CapturedAt)) break;
                    joinSentAt = 0;
                }
                // Wait for the rejection overlay to clear before pressing the background.
                if (screen.JoinRejected) break;
                if (ChooseRoom(screen, triedRooms) is { } i && Tap(screen.Join![i], 0))
                {
                    triedRooms |= 1 << i;
                    joinSentAt = now;
                    beforeRound = damage;
                    return;
                }
                if (now >= refreshNotBefore && screen.Action is { } refresh && Tap(refresh, 0))
                {
                    refreshSentAt = now;
                    refreshNotBefore = now + Qpc.Milliseconds(5000);
                }
                break;
            case WarmSnowMultiPanel.Home:
                if (completed) completion.TrySetResult();
                else if (retry is { } reason) completion.TrySetException(new TimeoutException(reason));
                else if (handoff.Requested || handoff.Returning)
                {
                    handoff.TryBegin();
                    handoff.ConfirmHome();
                }
                else Tap(screen.Action);
                break;
            case WarmSnowMultiPanel.Hall:
            case WarmSnowMultiPanel.Landing:
                if (handoff.Requested) handoff.TryBegin();
                Tap(handoff.Returning || completed || retry is not null ? screen.Back : screen.Action);
                break;
        }

        bool Tap(ScreenPoint? p, int delay = 1050)
        {
            if (!p.HasValue || !new GameScreen(frame, GameScene.Unknown).TapAt(p.Value, touch, holdMs: 38))
                return false;
            nextTap = now + Qpc.Milliseconds(delay);
            return true;
        }
    }

    internal static int? ChooseRoom(WarmSnowMultiScreen list, int tried)
    {
        if (list.Join is not { } rows) return null;
        int? best = null;
        int highest = -1;
        for (int i = 0; i < rows.Length; i++)
        {
            int bit = 1 << i;
            if (rows[i] is null || (tried & bit) != 0) continue;
            // Three is already enough to start and less likely than four to fill before the join.
            int priority = (list.ThreePlayerRooms & bit) != 0 ? 2 : (list.FourPlayerRooms & bit) != 0 ? 0 : 1;
            if (priority <= highest) continue;
            best = i;
            highest = priority;
        }
        return best;
    }

    internal static bool LobbyResponseExpired(long submitted, long captured) =>
        captured - submitted >= Qpc.Milliseconds(1450);

    private void ResetLobbyActions()
    {
        triedRooms = 0;
        joinSentAt = refreshSentAt = refreshNotBefore = 0;
    }

    private void ResetBook()
    {
        mayChooseBook = false;
        submittedBuff = null;
        buffPickAttempts = 0;
    }

    private void ResetReading()
    {
        verified = false;
        sample = null;
        request = null;
        nextRead = 0;
    }

    private bool ReadProgress(FrameStamp frame, long now)
    {
        var result = ocr.TakeConfirmed(frame, r => r.Region == OcrRegion && r.Frame == request);
        if (result is not null)
        {
            request = null;
            if (result.Error is null)
            {
                claimed |= ReadClaimed(result.Words);
                var text = string.Concat(result.Words.Where(w => w.Center.X < 643 && w.Center.Y >= 210)
                    .OrderBy(w => w.X).Select(w => w.Text));
                if (ParseDamage(text) is { } n)
                {
                    if (sample == n)
                    {
                        if (dailyDamage != n) status($"雪落多人：今日何罗神个人伤害 {n:N0}／400 万。");
                        dailyDamage = n;
                        return verified = true;
                    }
                    sample = n;
                }
                else sample = null;
            }
        }
        if (now >= nextRead && (request is not { } sent || ocr.RequestExpired(sent, now, 1200)))
        {
            using var crop = new Mat(rgba, DamageAndTiers);
            Cv2.CvtColor(crop, ocrCrop, ColorConversionCodes.RGBA2BGRA);
            ocr.Submit(frame, OcrRegion, ocrCrop, DamageAndTiers.X, DamageAndTiers.Y);
            request = frame;
            nextRead = now + Qpc.Milliseconds(850);
        }
        return false;
    }

    internal static int ReadClaimed(IEnumerable<OcrQueue.Word> words)
    {
        int mask = 0;
        // The OCR engine can emit a separate Word for every Chinese glyph.
        // Keep confirmation text inside a single slot and a single line.
        var slots = words.Where(w => w.Center is { X: >= 645 and <= 1120, Y: >= 151 and <= 223 })
            .GroupBy(w => (w.Center.X - 633) / 100);
        foreach (var slot in slots)
        {
            if ((uint)slot.Key >= Targets.Length) continue;
            foreach (var anchor in slot)
            {
                var line = string.Concat(slot.Where(w => Math.Abs(w.Center.Y - anchor.Center.Y) <= 8)
                    .OrderBy(w => w.X).Select(w => w.Text));
                if (line is "已领取" or "已領取" or "已领" or "已領")
                    mask |= 1 << slot.Key;
            }
        }
        return mask;
    }

    internal static int EligibleClaimedTiles(int damage, int visible)
    {
        int eligible = 0;
        for (int tier = 0; tier < Targets.Length; tier++)
            if (damage >= Targets[tier]) eligible |= 1 << tier;
        return visible & eligible;
    }

    internal static int? NextClaim(int damage, int claimed, int attempted)
    {
        for (int i = 0; i < Targets.Length; i++)
            if (damage >= Targets[i] && ((claimed | attempted) & (1 << i)) == 0) return i;
        return null;
    }

    [GeneratedRegex(@"^([0-9]+(?:\.[0-9]+)?)([万萬])?$", RegexOptions.CultureInvariant)]
    private static partial Regex DamagePattern();

    internal static int? ParseDamage(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var clean = string.Concat(text.Where(c => !char.IsWhiteSpace(c) && c != ',' && c != '，'));
        var m = DamagePattern().Match(clean);
        if (!m.Success || !decimal.TryParse(m.Groups[1].Value, NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out decimal value) || value > int.MaxValue)
            return null;
        if (m.Groups[2].Success) value *= 10000m;
        else if (m.Groups[1].Value.Contains('.')) return null;
        return value == decimal.Truncate(value) && value <= int.MaxValue ? (int)value : null;
    }

    public void Dispose()
    {
        reader.Dispose();
        combat.Dispose();
        rgba.Dispose();
        ocrCrop.Dispose();
    }
}


// The boss portrait opens the gate once per round. Cast effects may occlude it;
// only a confirmed round boundary or generation change closes it.
internal struct WarmSnowFinalBossGate
{
    internal bool Active { get; private set; }

    internal bool Observe(bool finalBossVisible)
    {
        if (Active || !finalBossVisible) return false;
        return Active = true;
    }

    internal void Reset() => Active = false;
}
