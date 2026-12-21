using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class FamilyWarActivity(string assets, OcrQueue ocr, bool playAndCollect, bool autoFill,
    Action<string> status, FamilyWarProgress? progress = null) : IActivityStatus, IDeferredActivityHandoff
{
    public static IActivityStatus Create(string assets, OcrQueue ocr, bool playAndCollect, bool autoFill,
        Action<string> status, FamilyWarProgress progress) =>
        new FamilyWarActivity(assets, ocr, playAndCollect, autoFill, status, progress);

    private readonly FamilyWarProgress confirmed = progress ?? new();
    private readonly GameScreenReader navigation = new(assets, navigation: true, freeAttempts: true, teamInviteButtons: true);
    private readonly FamilyWarScreen war = new(assets);
    private readonly Lazy<AbyssVision> teamVision = new(() => new(new BountyBattleReader(assets)));
    private readonly Lazy<AbyssDungeonCombat> teamCombat = new(() => new(assets, familyWarTeam: true));
    private readonly Lazy<AbyssDungeonCombat> fieldCombat = new(() => new(assets));
    private readonly Mat rgba = new(), bgra = new(), evidence = new();
    private readonly Mat listPreview = new(), evidencePreview = new(), lastScrolled = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private FrameStamp? request, previousHall;
    private int hallReturns;
    private (ScreenPoint Button, int Slots)? previousVacancy;
    private const int TeamDungeonCount = 6;
    private const string ActivePhase = "准备阶段|参战阶段|战斗阶段|战斗进行中|正在进行中|正在战斗|后结束";
    private long generation, nextTap, progressAt, submittedAt, nextRoom, nextListRead, headClearAt, fieldLoadUntil;
    private long teamLoadDeadline, nextTeamJoin, groupHiddenAt;
    private bool confirmedTeamLoading;
    private int courtyardMoves, expectedSlots;
    private bool returning, inList, seenWar, watchingRoom, fillSent, groupInProgress, groupVisited, teamCoinDungeon,
        settled, revisitAbove, returnFromAbyss, triedHomeShortcut, fieldBattle;
    private bool? lastScrollUp;
    private string? pendingChest, nextRoomTitle;
    private long nextRoomUntil;
    private static readonly Rect GroupTitle = new(565, 98, 165, 57), Footer = new(520, 601, 525, 118);

    private readonly ActivityHandoff handoff = new();
    public bool IsExtra => false;
    public bool Parked => handoff.Parked;
    public void RequestHandoff(bool requested) => handoff.Requested = requested;
    public void Resume()
    {
        handoff.Reset();
        returning = triedHomeShortcut = watchingRoom = false;
        courtyardMoves = 0;
        previousHall = null;
        hallReturns = 0;
    }

    public Task Completion => completion.Task;
    public CaptureContext CaptureMode => groupInProgress || fieldBattle ? CaptureContext.Combat : CaptureContext.Work;
    public int CaptureRate => CaptureMode == CaptureContext.Combat ? FrameLoop.FullRate : FrameLoop.MenuRate;
    public string CompletionStatus { get; private set; } = "";

    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels) => GameScreenReader.CopyUpright(pixels, rgba);

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        if (Completion.IsCompleted || Parked) return;
        long now = Qpc.Now;
        if (generation != frame.Generation)
        {
            generation = frame.Generation;
            request = null;
            nextTap = nextListRead = headClearAt = 0;
            progressAt = now;
            lastScrollUp = null;
            previousVacancy = null;
            if (teamCombat.IsValueCreated) teamCombat.Value.ResetObstacle();
            if (fieldCombat.IsValueCreated) fieldCombat.Value.ResetObstacle();
        }
        if (now < nextTap) return;
        if (now >= nextRoomUntil) nextRoomTitle = null;
        bool teamLoading = groupInProgress && teamLoadDeadline != 0 && FamilyWarScreen.IsTeamLoadingScreen(rgba);
        confirmedTeamLoading |= teamLoading;
        if (PhaseTimedOut(now, progressAt, fieldLoadUntil, teamLoadDeadline, confirmedTeamLoading))
            throw new TimeoutException("未确认家族战入口或当前阶段，稍后重新检查，不记录为已完成。");
        if (teamLoading) return;

        var priorHall = previousHall;
        previousHall = null;
        if (navigation.DeclineTeamInvitation(rgba) is { } decline)
        {
            request = null;
            Tap(decline);
            return;
        }
        // Village exits through the gathering hall. A late transition can still
        // arrive after Resume, so leave only after confirming the title twice.
        if (!groupInProgress && !fieldBattle && navigation.IsHall())
        {
            request = null;
            previousHall = frame;
            if (priorHall is { } last && last.Generation == frame.Generation && last.Sequence < frame.Sequence &&
                hallReturns < 2 && Tap(new(65, 50), 900))
            {
                hallReturns++;
                previousHall = null;
                status("家族战 · 已识别集会所，返回主页重新进场。");
            }
            return;
        }
        bool homeVisible = navigation.IsLoginHome(allowDailyVariant: true);
        if (homeVisible) hallReturns = 0;
        if (homeVisible && returning)
        {
            request = null;
            if (!handoff.ConfirmHome()) completion.TrySetResult();
            return;
        }
        ScreenPoint? battleChest = null;
        var priorVacancy = previousVacancy;
        previousVacancy = null;
        inList = war.ReadList(rgba);
        if (inList)
        {
            seenWar = true;
            progressAt = now;
            fieldBattle = false;
            fieldLoadUntil = 0;
            teamLoadDeadline = 0;
            confirmedTeamLoading = false;
            if (groupInProgress)
            {
                groupInProgress = false;
                groupVisited = true;
            }
            if (!returning && pendingChest is null && !watchingRoom && handoff.TryBegin()) returning = true;
            if (returning)
            {
                Tap(new(65, 53), 650);
                return;
            }
            // Read the upper-battle hint before a reward popup can cover it.
            battleChest = playAndCollect && pendingChest is null ? war.BattlefieldChest() : null;
            if (battleChest is null && !revisitAbove && !settled && pendingChest is null)
            {
                ScreenPoint? group = playAndCollect && confirmed.TeamRuns < TeamDungeonCount ? war.GroupEntry() : null;
                // On return, automatic scrolling briefly shows earlier cards. A single
                // frame without the entry does not mean a different team event has begun.
                if (!groupVisited || group is not null || war.ClippedGroupLabel() is not null) groupHiddenAt = 0;
                else if (groupHiddenAt == 0) groupHiddenAt = now;
                else if (now - groupHiddenAt >= Qpc.Milliseconds(3_000)) groupVisited = false;
                if (groupVisited) group = null;
                var room = autoFill && now >= nextRoom && nextRoomTitle is null ? war.VacantPreparation() : null;
                if (room is { } preparation && preparation.Button.Y <= (group?.Y ?? int.MaxValue))
                {
                    // The card can move by a full button height while a swipe coasts.
                    // Only the list entry waits for stability, never the last-five-second slot.
                    if (priorVacancy != preparation)
                    {
                        previousVacancy = preparation;
                        return;
                    }
                    if (!Tap(preparation.Button, 400)) return;
                    request = null;
                    watchingRoom = true;
                    expectedSlots = preparation.Slots;
                    fillSent = false;
                    status("家族战 · 正在检查空战场的人选锁定倒计时。");
                    return;
                }
                if (Tap(group, 520))
                {
                    status("家族战 · 已点击团队战入口，等待页面确认。");
                    return;
                }
            }
        }
        else if (autoFill && watchingRoom && !fillSent && Tap(war.FillVacancy(expectedSlots), 430))
        {
            fillSent = true;
            status("家族战 · 最后 5 秒检测到我方无人，已点击空位，等待游戏确认。");
            return;
        }
        if (!inList) headClearAt = 0;
        if (pendingChest is not null && now - submittedAt > Qpc.Milliseconds(3_000)) pendingChest = null;

        if ((groupInProgress || fieldBattle) && !inList &&
            teamVision.Value.Read(frame, rgba, inRound: true, allowRelay: false) is { Phase: AbyssPhase.Battle } dungeon)
        {
            if (fieldBattle) fieldCombat.Value.Update(dungeon, rgba, touch, now, coinDungeon: false);
            else teamCombat.Value.Update(dungeon, rgba, touch, now, teamCoinDungeon);
            teamLoadDeadline = 0;
            confirmedTeamLoading = false;
            progressAt = now;
        }
        if (inList && pendingChest is null && request is null && now < nextListRead) return;

        Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        var result = ocr.TakeConfirmed(frame, candidate => candidate.Frame == request && candidate.Region == "family-war");
        if (result is not null)
        {
            request = null;
            if (result.Error is { } error) throw new InvalidOperationException("读取家族战失败。", error);
            if (Act(result.Words)) return;
        }
        if (request is { } sent && ocr.RequestExpired(sent, now, 1250)) request = null;
        if (request is null)
        {
            bgra.CopyTo(evidence);
            ocr.Submit(frame, "family-war", bgra);
            request = frame;
        }

        bool Act(OcrQueue.Word[] words)
        {
            OcrLabels.Hit? Find(string pattern, Rect area) => OcrLabels.FindStable(words, evidence, bgra, pattern, area);
            if (ActInWar(words, frame, touch, now, battleChest, Tap)) return true;
            if (homeVisible || WeekendRotation.IsHome(words, evidence, bgra))
            {
                if (returning) { if (!handoff.ConfirmHome()) completion.TrySetResult(); return true; }
                returnFromAbyss = false;
                if (!triedHomeShortcut && Find("家族战", new(103, 410, 80, 82)) is { } shortcut &&
                    Tap(new(shortcut.Center.X, shortcut.Center.Y - 20), 1450))
                {
                    triedHomeShortcut = true;
                    status("家族战 · 从主页快捷入口进场。");
                    return true;
                }
                return Tap(new GameScreen(frame, GameScene.Home).Find(GameControl.OpenFamilyHall));
            }
            if (FamilyCourtyardNavigation.IsAbyssAdventure(words, evidence, bgra) && Tap(new(52, 56), 850))
            {
                returnFromAbyss = true;
                triedHomeShortcut = false;
                status("家族战 · 已识别误入深渊，返回主页重新进场。");
                return true;
            }
            if (navigation.ReadFamilyCourtyard(frame, rgba, rgba: true) is { } room)
            {
                if (room.Is(GameScene.Guide)) return Tap(room.Entry);
                if (returning || returnFromAbyss) return Tap(room.Back);
                var war = Find("家族战(?:正在进行中|进行中|即将开始)?", new(140, 105, 1020, 482));
                if (war is { } entrance) return Tap(entrance.Center, 1200);
                if (courtyardMoves < 2 && !FamilyCourtyardNavigation.AbyssPortalVisible(rgba) &&
                    WeekendVision.Share(rgba, new(1159, 344, 36, 53), static p => WeekendVision.Maximum(p) < 38) >= .19 &&
                    Tap(new(1173, 366), 1500))
                {
                    courtyardMoves++;
                    return true;
                }
                return false;
            }
            return false;
        }

        bool Tap(ScreenPoint? control, int wait = 700)
        {
            if (control is not { } at || !new GameScreen(frame, GameScene.Unknown)
                .TapAt(at, touch, holdMs: 65)) return false;
            nextTap = now + Qpc.Milliseconds(wait);
            progressAt = now;
            headClearAt = 0;
            return true;
        }
    }

    private bool ActInWar(OcrQueue.Word[] words, FrameStamp frame, TouchLoop touch, long now, ScreenPoint? battleChest,
        Func<ScreenPoint?, int, bool> tap)
    {
        OcrLabels.Hit? Find(string pattern, Rect area) => OcrLabels.FindStable(words, evidence, bgra, pattern, area);
        bool YellowTap(OcrLabels.Hit? hit, int wait = 480) => hit is { } h &&
            FamilyWarScreen.Yellow(rgba, h.Bounds.Right + 20, h.Center.Y) && tap(h.Center, wait);

        Rect rewardTitle = new(460, 52, 360, 136);
        bool knownReward = playAndCollect &&
            Find("胜利奖励|失败奖励|战败奖励|参与奖励|家族战奖励", rewardTitle) is not null;
        string? kind = pendingChest;
        if ((kind is not null ? knownReward || Find("恭喜获得|获得奖励", rewardTitle) is not null :
                !inList && knownReward && war.HasListChrome()) &&
            YellowTap(Find("确定|领取", new(580, 606, 143, 82))))
        {
            confirmed.ConfirmChest(kind);
            pendingChest = null;
            status(kind is null ? "家族战 · 已确认遗留的奖励弹窗，继续检查。" : $"家族战 · 已确认领取{kind}箱子。");
            return true;
        }
        bool teamResult = Find("挑战结束", new(495, 57, 302, 100)) is not null &&
            Find("本局贡献", new(512, 233, 255, 91)) is not null;
        bool fieldResult = autoFill && Find("胜利|失败", new(500, 272, 281, 104)) is not null &&
            Find("(?:我方|敌方|对方)全员阵亡", new(484, 374, 312, 65)) is not null;
        if ((teamResult || fieldResult) && Find("点击任意位置继续", new(500, 605, 283, 105)) is not null)
        {
            if (groupInProgress || fieldBattle)
                for (int finger = 4; finger <= 5; finger++) touch.Revoke(frame, finger);
            // Continue uses finger 3 and replaces its previous plan. Revoking that finger first
            // would already consume this frame's revision and reject the continue action.
            if (!tap(new(640, 642), 800)) return false;
            if (fieldResult)
            {
                fieldBattle = false;
                fieldLoadUntil = 0;
                status("家族战 · 已确认补位战场结算，继续检查奖励。");
            }
            return true;
        }
        if ((groupInProgress || fieldBattle) && !inList && Find("选择忍者接力", new(475, 35, 330, 72)) is not null &&
            Find("^跳过$", new(566, 678, 150, 42)) is { } skip && tap(skip.Center, 650))
            return true;
        if (!inList && playAndCollect && Find("收集金币|切西瓜|消灭河豚|消灭蝙蝠|拯救神木", new(523, 7, 233, 82)) is { } teamStage)
        {
            if (!groupInProgress) StartTeamDungeon();
            teamCoinDungeon = teamStage.Text.Contains("收集金币", StringComparison.Ordinal);
            progressAt = now;
            return true;
        }
        if (!inList && autoFill && Find("决策时间", new(570, 33, 137, 48)) is not null &&
            Find("战场信息|推荐搭配", new(590, 97, 318, 69)) is not null &&
            Find("金鱼币总量", new(587, 313, 143, 43)) is not null)
        {
            if (!fieldBattle)
            {
                fieldBattle = true;
                fieldCombat.Value.ResetTimers();
                status("家族战 · 已确认补位战场的决策页，等待进入战斗。");
            }
            progressAt = now;
            return true;
        }
        if (Find("家族战大厅", new(58, 140, 155, 60)) is not null)
        {
            seenWar = true;
            progressAt = now;
            if (returning) return tap(new(65, 67), 650);
            if (playAndCollect && !confirmed.EndClaimed && pendingChest is null &&
                YellowTap(Find("领取(?:家族战)?(?:结算)?奖励", new(440, 500, 440, 205))))
            {
                pendingChest = "结束";
                submittedAt = now;
                return true;
            }
            return YellowTap(Find("进入战场", new(506, 610, 293, 85)), 650);
        }
        if (!inList && Find("团队战", GroupTitle) is not null &&
            Find("成绩总和|已参战", new(25, 163, 566, 76)) is not null)
        {
            var join = playAndCollect && confirmed.TeamRuns < TeamDungeonCount ? Find("加入战斗", Footer) : null;
            // The join button stays yellow while the server is admitting us. A stale button must
            // neither resubmit the same request nor keep renewing the phase timeout.
            if (join is not null && groupInProgress && (teamLoadDeadline == 0 || confirmedTeamLoading ||
                now < nextTeamJoin || FamilyWarScreen.TeamRequestPending(rgba)))
                return true;
            progressAt = now;
            if (YellowTap(join, 950))
            {
                bool retry = groupInProgress;
                if (!retry) StartTeamDungeon();
                nextTeamJoin = retry ? long.MaxValue : now + Qpc.Milliseconds(4_000);
                teamLoadDeadline = now + Qpc.Milliseconds(105_000);
                confirmedTeamLoading = false;
                status(retry ? "家族战 · 参战请求未确认，已复核入口并重试一次。" :
                    "家族战 · 已点击团队战参战入口，等待游戏确认。");
                return true;
            }
            if (Find("再次挑战", Footer) is not null ||
                Find("等待参战玩家提交成绩|距离结算时间|本场已结束", new(133, 640, 904, 80)) is not null)
            {
                if (groupInProgress && Find("再次挑战", Footer) is not null)
                {
                    confirmed.ConfirmTeamResult();
                    status($"家族战 · 已确认团队战成绩提交，本场累计 {confirmed.TeamRuns} 次。");
                }
                groupInProgress = false;
                groupVisited = true;
                groupHiddenAt = 0;
                teamLoadDeadline = 0;
                confirmedTeamLoading = false;
                return tap(new(53, 48), 500);
            }
            return true;
        }
        if (!inList && autoFill)
        {
            if (fillSent && fieldLoadUntil == 0 && Find("离开位置", new(1090, 658, 184, 62)) is not null &&
                Find("距离人选锁定还有|人选锁定|距离战斗开始还有", new(418, 157, 436, 250)) is not null)
            {
                fieldLoadUntil = now + Qpc.Milliseconds(185_000);
                status("家族战 · 已核对补位成功，等待战斗开始。");
            }
            var lockClock = Find("距离人选锁定还有", new(425, 159, 217, 62));
            if (lockClock is not null)
            {
                seenWar = true;
                watchingRoom = true;
                progressAt = now;
                if (Find("终极头目战|王牌对战", new(510, 99, 247, 55)) is not null) expectedSlots = 1;
                else if (Find("先锋战|副将战|主将战", new(510, 99, 247, 55)) is not null) expectedSlots = 3;
                // A teammate can join after we enter. Only a stable name on our side is
                // positive evidence of occupancy; a missing plus sign is not sufficient.
                bool HasTeammate() => expectedSlots == 1
                    ? Find(".{2,}", new(259, 192, 130, 35)) is not null
                    : expectedSlots == 3 &&
                        (Find(".{2,}", new(67, 170, 134, 35)) is not null ||
                         Find(".{2,}", new(259, 192, 130, 35)) is not null ||
                         Find(".{2,}", new(446, 217, 132, 36)) is not null);
                if (!fillSent && now >= nextRoom &&
                    Find("先锋战[1-4]|副将战1|王牌对战1", new(510, 99, 247, 55)) is { } room &&
                    Find("离开位置", new(1090, 658, 184, 62)) is null &&
                    HasTeammate() && tap(new(54, 48), 850))
                {
                    nextRoomTitle = room.Text[..^1] + (room.Text[^1] - '0' + 1);
                    nextRoom = now + Qpc.Milliseconds(1_500);
                    nextRoomUntil = now + Qpc.Milliseconds(8_000);
                    status($"家族战 · {room.Text}已有族员，返回检查{nextRoomTitle}。");
                }
                return true;
            }
            if (watchingRoom && Find("人选锁定|距离战斗开始还有", new(418, 157, 436, 250)) is not null)
            {
                progressAt = now;
                if (fillSent) return true;
                nextRoom = now + Qpc.Milliseconds(3_000);
                if (tap(new(54, 48), 600)) return true;
            }
        }
        if (!inList && seenWar && Find("详细信息", new(80, 649, 150, 69)) is not null &&
            YellowTap(Find("确定", new(1066, 650, 177, 66)), 600)) return true;
        if (!inList) return false;
        watchingRoom = false;

        bool upperBattle = Find("上方有战场正在进", new(805, 10, 320, 110)) is not null;
        if (upperBattle && !revisitAbove)
        {
            revisitAbove = true;
            lastScrollUp = null;
        }
        // A partially scrolled card can show its phase above the old y=70 cutoff.
        Rect phaseRegion = new(425, 0, 435, 595);
        bool currentBattle = Find(ActivePhase, phaseRegion) is not null;
        if (revisitAbove && lastScrollUp == true && !upperBattle && (currentBattle || battleChest is not null))
            revisitAbove = false;

        if (playAndCollect && pendingChest is null)
        {
            if (tap(battleChest, 320))
            {
                pendingChest = "战场";
                submittedAt = now;
                return true;
            }
            if (!confirmed.ParticipationClaimed &&
                (Find("奖励可领取", new(176, 547, 147, 52)) is not null ||
                WeekendVision.Share(rgba, new(153, 604, 90, 79), static p => p.Item0 > 185 &&
                    p.Item1 < 85 && p.Item2 < 85, step: 2) >= .022) && tap(new(193, 643), 400))
            {
                pendingChest = "参与";
                submittedAt = now;
                return true;
            }
            if (!confirmed.EndClaimed && YellowTap(Find("领取(?:家族战|族战)(?:结束|结算)?奖励", new(130, 100, 1000, 565))))
            {
                pendingChest = "结束";
                submittedAt = now;
                return true;
            }
        }

        bool scoreSummary = Find("本场战斗的积分", new(282, 2, 717, 190)) is not null &&
            Find("本场积分", new(220, 392, 840, 255)) is not null;
        if (scoreSummary && Find("赛季积分", new(630, 72, 190, 62)) is not null &&
            Find("胜利|失败", new(497, 327, 300, 150)) is not null)
            settled = true;

        if (Find("领取倒计时", new(429, 614, 191, 65)) is not null &&
            Find("累计积分|本场战斗的积分", new(282, 2, 717, 64)) is not null)
        {
            settled = true;
            if (playAndCollect && !confirmed.EndClaimed && pendingChest is null &&
                YellowTap(Find("家族战奖励", new(590, 430, 212, 88))))
            {
                pendingChest = "结束";
                submittedAt = now;
                return true;
            }
            if (Find("奖励已领取", new(485, 428, 318, 91)) is not null) confirmed.ConfirmChest("结束");
        }

        var head = Find("终极头目战", new(505, 10, 268, 460));
        bool headEnded = head is { } last &&
            Find("查看战报", new(520, last.Center.Y + 123, 237, Math.Min(201, 704 - last.Center.Y - 123))) is not null;
        // The final card is the end of the battle list, not the settlement screen.
        // The settlement chest lives at the top, including on re-entry at the last scroll position.
        if (headEnded) settled = true;
        bool headClear = CanFinishSettlement(headEnded, settled, playAndCollect, confirmed.EndClaimed) &&
            !revisitAbove && pendingChest is null && battleChest is null;
        if (ConfirmHeadRewards(headClear, now, ref headClearAt))
            return Finish();

        if (pendingChest is not null) return true;
        // The floating arrow stands still during inertia. Wait for the cards themselves to
        // settle before scrolling, without treating an unfinished swipe as reaching the top.
        PreviewCards(evidence, evidencePreview);
        PreviewCards(bgra, listPreview);
        if (!SameCards(listPreview, evidencePreview)) return true;

        nextListRead = now + Qpc.Milliseconds(1_200);
        if (!settled && !revisitAbove && nextRoomTitle is { } title &&
            Find(title, new(510, 0, 260, 705)) is { } following)
        {
            nextRoomTitle = null;
            // Expose a clipped next card once. Entry and placement still require all original checks.
            if (following.Center.Y > 370 && SwipeChangedPage(frame, touch, up: false))
                nextTap = now + Qpc.Milliseconds(500);
            return true;
        }
        if (revisitAbove)
        {
            if (SwipeChangedPage(frame, touch, up: true)) nextTap = now + Qpc.Milliseconds(500);
            else if (!upperBattle && lastScrollUp == true) revisitAbove = false;
            return true;
        }
        if (settled && playAndCollect && !confirmed.EndClaimed && !scoreSummary)
        {
            if (SwipeChangedPage(frame, touch, up: true, toSettlement: true))
                nextTap = now + Qpc.Milliseconds(500);
            return true;
        }
        // The game jumps to the score panel as the final fight ends. The match reward
        // does not include the chest on the last card, so always inspect that card.
        bool nextBattle = Find("下方有战场正在进", new(795, 585, 340, 130)) is not null;
        var report = Find("查看战报", new(506, 140, 268, 450));
        // The winning side owns the outcome label: left for us, right for the opponent.
        bool resolvedCard = report is { } battleReport &&
            (Find("我方胜利|平局", OutcomeRegion(battleReport.Center, left: true)) is not null ||
             Find("敌方胜利|对方胜利|平局", OutcomeRegion(battleReport.Center, left: false)) is not null);
        // The countdown can belong to the clipped team card itself. Only reveal it
        // after the upper result is clear. GroupEntry must still verify the yellow button.
        if (currentBattle && !settled && playAndCollect && !groupVisited && confirmed.TeamRuns < TeamDungeonCount &&
            resolvedCard && battleChest is null && nextRoomTitle is null && war.ClippedGroupLabel() is { } clipped &&
            OpenGroupBelow(clipped, words, evidence, bgra))
            currentBattle = false;
        bool headOnScreen = head is { Center.Y: <= 380 };
        if (!headEnded && !currentBattle && (nextBattle || resolvedCard || settled && !headOnScreen) &&
            SwipeChangedPage(frame, touch, up: false, topSummary: scoreSummary))
        {
            nextTap = now + Qpc.Milliseconds(500);
            return true;
        }
        return true;

        bool Finish()
        {
            if (!tap(new(65, 53), 650)) return false;
            CompletionStatus = playAndCollect
                ? $"家族战已结束，本场确认提交团队战成绩 {confirmed.TeamRuns} 次，战场箱子累计领取 {confirmed.BattleChests} 个，参与箱子{(confirmed.ParticipationClaimed ? "已领取" : "未确认")}，结束箱子{(confirmed.EndClaimed ? "已领取" : "未确认")}。"
                : "本场家族战补位监控已结束。";
            returning = true;
            return true;
        }

    }

    internal static bool OpenGroupBelow(ScreenPoint label, OcrQueue.Word[] words, Mat evidence, Mat current)
    {
        int top = label.Y - 98;
        return OcrLabels.FindStable(words, evidence, current, "参战阶段", new(425, top, 155, 46)) is not null &&
            OcrLabels.FindStable(words, evidence, current, "后结束", new(600, top, 260, 46)) is not null &&
            OcrLabels.FindStable(words, evidence, current, ActivePhase, new(425, 0, 435, top)) is null;
    }

    internal static Rect OutcomeRegion(ScreenPoint report, bool left)
    {
        // Result text is above its own report button; don't mix adjacent cards.
        int y = Math.Max(0, report.Y - 142);
        return new(left ? 56 : 1000, y, 224, report.Y - y - 15);
    }

    internal static bool CanFinishSettlement(bool headEnded, bool settled, bool collect, bool claimed) =>
        headEnded && (!collect || settled && claimed);

    internal static bool ConfirmHeadRewards(bool clear, long now, ref long clearAt)
    {
        if (!clear) { clearAt = 0; return false; }
        if (clearAt == 0) clearAt = now;
        return now - clearAt >= Qpc.Milliseconds(1_200);
    }

    private static void PreviewCards(Mat source, Mat preview)
    {
        using var cards = new Mat(source, new Rect(256, 15, 510, 580));
        Cv2.Resize(cards, preview, new Size(48, 36), interpolation: InterpolationFlags.Area);
    }

    // A countdown or red dot can change while the list is already at the bottom.
    private static bool SameCards(Mat left, Mat right) => Cv2.Norm(left, right, NormTypes.L1) / (48 * 36 * 4) < 3;

    private bool SwipeChangedPage(FrameStamp frame, TouchLoop touch, bool up, bool topSummary = false, bool toSettlement = false)
    {
        if (lastScrollUp == up && SameCards(listPreview, lastScrolled))
            return false;
        // At the top, the hint floats over an inert gutter. Start inside the score card instead.
        bool submitted = toSettlement ? touch.Swipe(frame, new(985, 130), new(985, 658), durationMs: 250) :
            topSummary ? touch.Swipe(frame, new(985, 520), new(985, 165), durationMs: 480) :
            touch.Swipe(frame, new(989, up ? 260 : 607), new(989, up ? 607 : 260), durationMs: 250);
        if (!submitted) return false;
        listPreview.CopyTo(lastScrolled);
        lastScrollUp = up;
        return true;
    }

    internal static bool PhaseTimedOut(long now, long progressAt, long fieldDeadline,
        long teamDeadline, bool confirmedTeamLoading) =>
        now >= fieldDeadline && (!confirmedTeamLoading || now >= teamDeadline) &&
        now - progressAt >= Qpc.Milliseconds(45_000);

    private void StartTeamDungeon()
    {
        groupInProgress = true;
        teamCoinDungeon = false;
        teamCombat.Value.ResetTimers();
        teamCombat.Value.ResetObstacle();
    }

    public void Dispose()
    {
        if (teamVision.IsValueCreated) teamVision.Value.Dispose();
        if (teamCombat.IsValueCreated) teamCombat.Value.Dispose();
        if (fieldCombat.IsValueCreated) fieldCombat.Value.Dispose();
        lastScrolled.Dispose();
        evidencePreview.Dispose();
        listPreview.Dispose();
        navigation.Dispose();
        war.Dispose();
        evidence.Dispose();
        bgra.Dispose();
        rgba.Dispose();
    }
}
