using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class FamilyBoss(string assets, OcrQueue ocr, bool guest, Action<string> status, Func<long>? progressClock = null)
    : IFamilyBossActivity, IDeferredActivityHandoff
{
    public static IFamilyBossActivity Create(string assets, OcrQueue ocr, bool guest, Action<string> status) =>
        new FamilyBoss(assets, ocr, guest, status);

    internal static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(15);
    private readonly GameScreenReader navigation = new(assets, navigation: true, freeAttempts: true, dailyBounty: true, familyBossRoom: true);
    private readonly BountyBattleReader battleReader = new(assets, readGroundCoins: true);
    private readonly BountyBattle combat = new(assets: assets);
    private readonly TeamRoomWait roomWait = new();
    private BountyRoomInvitations invitations = new();
    private readonly Mat rgba = new(), bgra = new(), evidence = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private FrameStamp? request;
    private long generation, nextTap, lastKnown, battleLoadingUntil;
    private long? guestWaitSince;
    private bool createSent, roomKnown, fought, leaving, settled, won;
    private BountyRecruitTab? seenRosterTab;
    private bool rosterTop;
    private int invitationsAtRoomCheck;
    private long nextRecruitAt, rosterCheckAt;
    private readonly RoomRosterScan rosterScan = new();
    private bool rewardPending, switchedDifficulty;
    private int pages;

    private readonly ActivityHandoff handoff = new();
    public bool AcceptsHandoffRequest => !guest;
    public bool IsExtra => true;
    public bool Parked => handoff.Parked;
    public void RequestHandoff(bool requested) => handoff.Requested = requested;
    public void Resume()
    {
        handoff.Reset();
        ResetRound();
    }

    public Task Completion => completion.Task;
    private bool AwaitingGuestRoom => guest && !roomKnown && !leaving && !Completion.IsCompleted;
    public CaptureContext CaptureMode => AwaitingGuestRoom ? CaptureContext.Responsive :
        fought && !settled ? CaptureContext.Combat : CaptureContext.Work;
    public int CaptureRate => CaptureMode == CaptureContext.Work ? FrameLoop.MenuRate : FrameLoop.FullRate;
    public DateTimeOffset? WeeklyRecheckAt { get; private set; }

    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels) => GameScreenReader.CopyUpright(pixels, rgba);

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        long now = progressClock?.Invoke() ?? Qpc.Now;
        if (generation != frame.Generation) { generation = frame.Generation; request = null; lastKnown = now; nextTap = 0; }
        if (Completion.IsCompleted || Parked) return;
        if (invitations.ConfirmPress()) status("已向在线族员发送家族首领组队邀请。");
        if (roomKnown && !leaving && battleReader.Read(frame, rgba) is { Active: true } battle)
        {
            if (!fought) status(guest ? "已进入族员邀请的家族首领战斗。" : "自建队伍已进入家族首领战斗。");
            fought = true;
            battleLoadingUntil = 0;
            lastKnown = now;
            combat.Update(battle, touch, hud: rgba);
            return;
        }
        if (fought) combat.Update(new(frame, BountyTerrain.Unconfirmed, null), touch);
        if (now < nextTap) return;
        if (!AwaitingGuestRoom && now >= battleLoadingUntil && now - lastKnown > Qpc.Milliseconds(fought ? 180_000 : 35_000))
            throw new TimeoutException("未确认家族首领入口、房间或战斗结算。");

        if (!guest && roomKnown && !fought && BountyRosterPage.Read(frame, rgba, hasFamilyTab: false, familyOnly: true) is { } roster)
        {
            Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
            request = null;
            if (seenRosterTab == roster.Tab) Recruit(roster);
            bgra.CopyTo(evidence);
            seenRosterTab = roster.Tab;
            lastKnown = now;
            return;
        }
        seenRosterTab = null;
        var page = navigation.ReadFamilyBossPage(frame, rgba);
        var team = fought ? null : navigation.ReadFamilyBossRoom(frame, guest);
        if (AwaitingGuestRoom && team is null)
        {
            // A failed invitation can leave any interrupted screen visible. Never send that
            // screen to the boss OCR or press its controls while waiting for the server.
            guestWaitSince ??= now;
            if (now - guestWaitSince.Value < Qpc.Milliseconds(5000)) return;
            status("家族首领邀请未确认入队，继续原任务。");
            completion.TrySetResult();
            return;
        }
        // The dim room can still pass waiting-room recognition behind the modal.
        // Resolve the shared leave confirmation before interpreting room controls.
        if (FindLeaveConfirmation(navigation, rgba) is { } leave && Tap(leave, 850))
        {
            request = null;
            leaving = true;
            return;
        }
        if (navigation.IsLoginHome(allowDailyVariant: true))
        {
            request = null;
            Home();
            return;
        }
        if (fought && !settled && page is { Scene: GameScene.Settlement } victory && Tap(victory.ConfirmResult, 1000))
        {
            request = null;
            leaving = settled = won = true;
            status("家族首领成功结算，返回检查奖励。");
            return;
        }
        if (!guest && page is { Scene: GameScene.FamilyBossBoard } board &&
            navigation.FamilyBossWeekDone() && Tap(board.Back))
        {
            request = null;
            if (WeeklyRecheckAt is null) FinishWeek();
            return;
        }
        if (leaving && navigation.ReadFamilyCourtyard(frame, rgba, rgba: true) is { } courtyard)
        {
            request = null;
            Tap(courtyard.Is(GameScene.Guide) ? courtyard.Entry : courtyard.Back);
            return;
        }
        if (team is { } room)
        {
            roomKnown = true;
            lastKnown = now;
            roomWait.Enter(now);
            if (!guest && !leaving && battleLoadingUntil == 0 && handoff.TryBegin()) leaving = true;
            if (leaving || roomWait.Expired(now, shortCaptainWait: !guest))
            {
                request = null;
                leaving = true;
                Tap(new(66, 45));
                return;
            }
            if (guest)
            {
                request = null;
                if (room.Ready is { } ready && ButtonEnabled(new(ready.X - 34, ready.Y - 16, 68, 32)))
                    StartOrReady(ready);
                return;
            }
            if (!CanRecruit())
            {
                request = null;
                return;
            }
            foreach (int x in (ReadOnlySpan<int>)[345, 598, 851, 1103])
                if (navigation.Match("family-boss/invite-slot", new(x, 299, 85, 78)) is { } slot && Tap(slot))
                {
                    request = null;
                    return;
                }
            // A known room can use a different invite-slot skin. Keep the OCR request
            // alive so the normal room controls can find the labelled invitation slot.
        }
        // ReadFamilyBossPage has prepared this frame for template matching.
        if (!fought && !guest && !roomKnown && !leaving)
        {
            var entry = navigation.FamilyBossCourtyardEntry();
            // The lantern's glow changes with the courtyard animation. Keep the relaxed match inside
            // the courtyard and require the warm paper above the dark lettering.
            if (entry is null && navigation.ReadFamilyCourtyard(frame, rgba, rgba: true) is { Scene: GameScene.FamilyHall } &&
                navigation.Match("family-boss/courtyard-entry", threshold: .76, dimmed: true) is { } lantern &&
                WeekendVision.Share(rgba, new(lantern.X - 31, lantern.Y - 46, 62, 22), static p =>
                    p.Item0 > 210 && p.Item1 > 130 && p.Item2 < 154, step: 2) >= .45)
                entry = lantern;
            if (Tap(entry, 1050))
            {
                request = null;
                status("家族首领 · 已识别庭院首领入口。");
                return;
            }
        }
        Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        if (ocr.TakeConfirmed(frame, item => item.Frame == request && item.Region == "family-boss") is { } result)
        {
            request = null;
            if (result.Error is { } error) throw new InvalidOperationException("读取家族首领失败。", error);
            if (Act(result.Words)) return;
        }
        if (request is { } sent && ocr.RequestExpired(sent, now, 1500)) request = null;
        if (request is not null) return;
        bgra.CopyTo(evidence);
        ocr.Submit(frame, "family-boss", bgra);
        request = frame;

        bool Act(OcrQueue.Word[] words)
        {
            OcrLabels.Hit? Find(string pattern, Rect area) => OcrLabels.FindStable(words, evidence, bgra, pattern, area);
            if (FamilyCourtyardNavigation.IsAbyssAdventure(words, evidence, bgra) && Tap(new(52, 56), 850))
            {
                status("家族首领 · 已识别误入深渊冒险，返回家族庭院。");
                return true;
            }
            if (rewardPending && Find("恭喜获得|奖励领取成功", new(360, 30, 560, 345)) is not null &&
                Tap(Find("确定|确认", new(400, 460, 480, 240))?.Center ??
                    navigation.ReadUpright(frame, rgba).ConfirmResult, 1000))
            {
                RewardCollected();
                return true;
            }
            if (!guest && createSent && !roomKnown && WeeklyRecheckAt is null && FindWeeklyLimit(words, evidence, bgra))
            {
                FinishWeek();
                if (Tap(Find("^(?:确定|确认)$", new(430, 410, 540, 210))?.Center)) return true;
            }
            if (Find("确定离开队伍", new(495, 317, 301, 100)) is not null &&
                Tap(Find("^确定$", new(702, 466, 217, 116))?.Center)) return true;
            if (fought && !settled && Find("挑战成功|挑战失败|战斗胜利|本次对(?i:boss)造成伤害|家族首领", new(275, 5, 720, 357)) is { } result &&
                Tap(Find("^确定$", new(455, 630, 714, 82))?.Center, 1000))
            {
                leaving = settled = true;
                won |= result.Text is "挑战成功" or "战斗胜利";
                status(won ? "家族首领成功结算，返回检查奖励。" : "家族首领已确认本局结算。");
                return true;
            }
            if (Find("家族(?i:boss)|家族首领", new(100, 6, 211, 78)) is not null &&
                Find("战斗部署|队长|未就绪|点击邀请族员", new(70, 310, 1186, 391)) is not null)
            {
                roomKnown = true;
                lastKnown = now;
                roomWait.Enter(now);
                if (!guest && !leaving && !fought && battleLoadingUntil == 0 && handoff.TryBegin()) leaving = true;
                if (leaving || !fought && roomWait.Expired(now, shortCaptainWait: !guest))
                {
                    leaving = true;
                    return Tap(new(66, 45));
                }
                var action = Find(guest ? "^准备$" : "^出发$|^开始挑战$|^开始战斗$", new(953, 605, 311, 100));
                bool waiting = Find("未就绪|至少需要", new(953, 605, 311, 105)) is not null;
                if (action is { } ready && !waiting && ButtonEnabled(ready.Bounds))
                    return StartOrReady(ready.Center);
                if (waiting && CanRecruit() && Find("点击邀请族员", new(267, 365, 990, 38)) is { } empty)
                    return Tap(new(empty.Center.X, 338));
                return true;
            }
            if (Find("家族首领", new(100, 4, 300, 80)) is not null)
            {
                Rect rewardStatus = new(105, 120, 1090, 530);
                bool claimed = Find("奖励已领取|已领取奖励|今日已领取", new(105, 275, 1090, 430)) is not null;
                bool canClaim = Find("可以领取奖励", rewardStatus) is not null;
                if ((canClaim || Find("(?:已打败|已击败)(?i:boss)", rewardStatus) is not null) &&
                    FindRewardButton(words, evidence, bgra, rgba) is { } claim)
                {
                    if (Tap(claim, 1250)) rewardPending = true;
                    return true;
                }
                if (canClaim) return false; // A label or color miss must not leave a claimable page.
                if (claimed && (rewardPending || won && !guest)) RewardCollected();
                if (!guest && WeeklyRecheckAt is null && FindWeeklyLimit(words, evidence, bgra)) FinishWeek();
                if (WeeklyRecheckAt is not null) return Tap(new(65, 40));
                var switchBoss = Find("切换", new(16, 346, 88, 358));
                var create = !guest ? FindCreateButton(words, evidence, bgra, rgba) : null;
                if (!guest && !leaving && create is null && switchBoss is { } difficulty &&
                    Find("累计达到[0-9]+个可以召唤.{1,10}困难", new(510, 335, 365, 122)) is not null)
                {
                    if (!switchedDifficulty && Tap(difficulty.Center, 1050))
                    {
                        switchedDifficulty = true;
                        status("家族首领 · 困难首领未解锁，切回检查普通首领。");
                        return true;
                    }
                    if (!switchedDifficulty) return false;
                    leaving = true;
                    status("家族首领 · 困难首领未解锁，稍后复查。");
                    return Tap(new(65, 40));
                }
                if (!claimed && switchBoss is null && create is null &&
                    Find("创建队伍|打败这个", new(18, 346, 852, 358)) is null) return false;
                if (!guest && won && !rewardPending && create is not null) ResetRound();
                if (!guest && !leaving && !roomKnown && !createSent && !rewardPending && handoff.TryBegin())
                    leaving = true;
                if (guest || leaving || createSent)
                {
                    leaving = true;
                    return Tap(new(65, 40));
                }
                if (create is { } button && Tap(button, 970))
                {
                    createSent = true;
                    status("家族首领已创建队伍，准备邀请在线族员。");
                    return true;
                }
                if (claimed && switchBoss is { } next && !switchedDifficulty && Tap(next.Center, 1050))
                {
                    switchedDifficulty = true;
                    return true;
                }
                if (claimed)
                {
                    leaving = true;
                    return Tap(new(65, 40));
                }
                return false;
            }
            if (WeekendRotation.IsHome(words, evidence, bgra)) return Home();
            if (navigation.ReadFamilyCourtyard(frame, rgba, rgba: true) is not { } family) return false;
            if (family.Is(GameScene.Guide)) return Tap(family.Entry);
            if (leaving || guest) return Tap(family.Back);
            if (Find("首领", new(145, 117, 160, 89)) is { } door) return Tap(door.Center, 1050);
            // On the second page this position is the Abyss portal, not the next-page arrow.
            if (pages >= 2 || FamilyCourtyardNavigation.AbyssPortalVisible(rgba) || !Tap(new(1175, 365), 1450)) return false;
            pages++;
            return true;
        }

        bool ButtonEnabled(Rect bounds) =>
            FamilyWarScreen.Yellow(rgba, bounds.Right + 26, bounds.Y + bounds.Height / 2) ||
            WeekendVision.Share(rgba, bounds, static p => p.Item1 > 140 && p.Item1 > p.Item0 + 20 && p.Item1 > p.Item2 + 22) > .25;

        bool StartOrReady(ScreenPoint point)
        {
            bool submitted = guest ? roomWait.TryReady(new(frame, GameScene.TeamRoom), touch, point, now)
                : Tap(point, 1000);
            if (submitted && battleLoadingUntil == 0)
            {
                battleLoadingUntil = now + Qpc.Milliseconds(95_000);
                status(guest ? "家族首领 · 已提交准备，等待队伍载入战斗。" : "家族首领 · 已提交出发，等待载入战斗。");
            }
            return submitted;
        }

        bool Home()
        {
            if (!leaving && !guest)
                return Tap(new GameScreen(frame, GameScene.Home).Find(GameControl.OpenFamilyHall), 970);
            if (handoff.ConfirmHome()) return true;
            if (!guest && WeeklyRecheckAt is null)
                status(roomKnown && !settled ? "家族首领本轮未凑齐队伍，15 分钟后复查。" :
                    "家族首领暂未确认可继续建队，15 分钟后复查。");
            completion.TrySetResult();
            return true;
        }

        bool CanRecruit() => !guest && !fought && !leaving && !handoff.Requested &&
            now >= battleLoadingUntil && now >= nextRecruitAt && !roomWait.Expired(now, shortCaptainWait: true);

        void Recruit(BountyRosterPage roster)
        {
            if (invitations.WaitingForPress) return;
            // The drawer covers the departure button. Return to the room after a small
            // batch or a long scan. Only the game decides when this team can start.
            if (rosterCheckAt == 0) rosterCheckAt = now + Qpc.Milliseconds(5_000);
            int confirmed = invitations.CountFrom(BountyRecruitTab.Family);
            int batch = confirmed - invitationsAtRoomCheck;
            bool exhausted = false;
            if (CanRecruit() && now < rosterCheckAt && batch < 3)
            {
                if (roster.Tab != BountyRecruitTab.Family)
                {
                    if (roster.SelectSource(BountyRecruitTab.Family, touch))
                        nextTap = now + Qpc.Milliseconds(650);
                    return;
                }
                navigation.PrepareUprightGray(rgba); // Match the current frame, never the older evidence snapshot.
                var step = RoomRosterScan.InviteVisible(roster, [], evidence, bgra, navigation, invitations, touch);
                if (step == RoomRosterStep.Invited) nextTap = now + Qpc.Milliseconds(650);
                if (step != RoomRosterStep.Exhausted) return;

                // Recheck the team before scrolling away from newly invited players.
                if (batch == 0)
                {
                    if (!ScanFinished(roster)) return;
                    exhausted = true;
                }
            }
            if (roster.Close(touch))
            {
                invitationsAtRoomCheck = confirmed;
                rosterCheckAt = 0;
                rosterScan.ResetCursor();
                if (exhausted) rosterTop = false;
                nextRecruitAt = now + Qpc.Milliseconds(exhausted ? 4_500 : 1_500);
                nextTap = now + Qpc.Milliseconds(700);
            }
        }

        bool ScanFinished(BountyRosterPage roster)
        {
            // Check the top first, then scroll down to the first offline row or the end.
            var stable = rosterTop ? BountyRosterPage.ReadStablePage(evidence, bgra) :
                BountyRosterPage.ReadStableScrollPosition(evidence, bgra);
            if (stable is null) return false;
            if (rosterTop && roster.FirstOfflineRow(evidence, bgra, navigation) is not null) return true;
            var scroll = rosterScan.Scroll(roster, stable, !rosterTop, touch, static () => { });
            if (scroll == RoomRosterStep.Scrolled) nextTap = now + Qpc.Milliseconds(800);
            if (scroll != RoomRosterStep.Exhausted) return false;
            if (rosterTop) return true;
            rosterTop = true;
            return false;
        }

        bool Tap(ScreenPoint? point, int wait = 650)
        {
            if (point is not { } at || !new GameScreen(frame, GameScene.Unknown).TapAt(at, touch, holdMs: 65)) return false;
            nextTap = now + Qpc.Milliseconds(wait);
            lastKnown = now;
            return true;
        }
    }

    private void RewardCollected()
    {
        rewardPending = false;
        status(guest ? "家族首领奖励已领取。" : "家族首领奖励已领取，继续检查能否建队。");
        if (guest)
        {
            leaving = true;
            return;
        }
        ResetRound();
    }

    private void ResetRound()
    {
        createSent = roomKnown = fought = leaving = settled = won = rosterTop = switchedDifficulty = false;
        seenRosterTab = null;
        rosterScan.ResetRoom();
        invitationsAtRoomCheck = 0;
        nextRecruitAt = rosterCheckAt = 0;
        pages = 0;
        battleLoadingUntil = 0;
        roomWait.Reset();
        battleReader.Reset();
        invitations = new();
    }

    private void FinishWeek()
    {
        WeeklyRecheckAt = NextWeek(DateTimeOffset.UtcNow);
        leaving = true;
        status("已确认本周家族首领无法继续建队，下周再检查。");
    }

    internal static ScreenPoint? FindLeaveConfirmation(GameScreenReader reader, Mat rgba)
    {
        // These two flat button interiors and the fixed leave glyph verify a
        // confirmation dialog, not a highlighted button in the underlying room.
        Vec4b cancel = rgba.At<Vec4b>(532, 402), confirm = rgba.At<Vec4b>(527, 741);
        if (cancel.Item0 < 75 || cancel.Item1 < 150 || cancel.Item2 < cancel.Item0 + 65 ||
            confirm.Item0 < 215 || confirm.Item1 < 165 || confirm.Item2 > 130)
            return null;
        return reader.BountyMatches("leave-title") ? new(810, 525) : null;
    }
    internal static DateTimeOffset NextWeek(DateTimeOffset now)
    {
        var local = now.ToOffset(TimeSpan.FromHours(8));
        var reset = new DateTimeOffset(local.Date.AddDays((7 - (int)local.DayOfWeek) % 7).AddHours(5), local.Offset);
        return reset > now ? reset : reset.AddDays(7);
    }

    internal static bool FindWeeklyLimit(OcrQueue.Word[] words, Mat evidence, Mat current) =>
        OcrLabels.FindStable(words, evidence, current,
            "本周(?:家族首领)?(?:已)?(?:无法|不能|不可)(?:再)?创建队伍|" +
            "本周(?:家族首领|首领)?(?:剩余)?(?:挑战|建队|创建队伍)次数(?:已用完|已耗尽|已达(?:到)?上限|[:为]?0(?![0-9/]))",
            new(100, 100, 1095, 607)) is not null;

    internal static ScreenPoint? FindCreateButton(OcrQueue.Word[] words, Mat evidence, Mat bgra, Mat rgba)
    {
        if (OcrLabels.FindStable(words, evidence, bgra, "^创建队伍$", new(342, 558, 263, 83)) is { } create &&
            FamilyWarScreen.Yellow(rgba, create.Bounds.Left - 29, create.Center.Y))
            return create.Center;
        return null;
    }

    internal static ScreenPoint? FindRewardButton(OcrQueue.Word[] words, Mat evidence, Mat bgra, Mat rgba)
    {
        // The same phrase appears as a status hint. Only a stable label between the
        // two yellow edges of the actual button is clickable.
        foreach (var hit in OcrLabels.Find(words, "领取奖励", new(100, 350, 1120, 356)))
        {
            int margin = Math.Max(4, hit.Bounds.Height / 2);
            if (FamilyWarScreen.Yellow(rgba, hit.Bounds.Left - margin, hit.Center.Y) &&
                FamilyWarScreen.Yellow(rgba, hit.Bounds.Right + margin, hit.Center.Y) &&
                OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds, dark: true))
                return hit.Center;
        }
        return null;
    }

    public void Dispose()
    {
        navigation.Dispose();
        battleReader.Dispose();
        combat.Dispose();
        rgba.Dispose();
        bgra.Dispose();
        evidence.Dispose();
    }
}
