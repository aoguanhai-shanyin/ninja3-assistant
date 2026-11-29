using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class FamilyBoss(string assets, OcrQueue ocr, bool guest, Action<string> status)
    : IFramePolicy, IDisposable
{
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(15);
    private readonly GameScreenReader navigation = new(assets, navigation: true, freeAttempts: true, dailyBounty: true, familyBossRoom: true);
    private readonly BountyBattleReader battleReader = new(assets, readGroundCoins: true);
    private readonly BountyBattle combat = new();
    private readonly TeamRoomWait roomWait = new();
    private readonly BountyRoomInvitations invitations = new();
    private readonly Mat rgba = new(), bgra = new(), evidence = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private FrameStamp? request;
    private long generation, nextTap, lastKnown;
    private bool createSent, roomKnown, fought, leaving, settled;
    private bool rosterSeen, invitedThisRoom;
    private bool rewardPending;
    private int pages;

    public Task Completion => completion.Task;
    public int CaptureRate => fought && !settled ? FrameLoop.FullRate : FrameLoop.MenuRate;
    public bool CompletedForDay { get; private set; }

    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels) => GameScreenReader.CopyUpright(pixels, rgba);

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        long now = Qpc.Now;
        if (generation != frame.Generation) { generation = frame.Generation; request = null; lastKnown = now; nextTap = 0; }
        if (Completion.IsCompleted) return;
        if (invitations.ConfirmPress()) status("已向在线族员发送家族首领组队邀请。");
        if (roomKnown && !leaving && battleReader.Read(frame, rgba) is { Active: true } battle)
        {
            if (!fought) status(guest ? "已进入族员邀请的家族首领战斗。" : "自建队伍已进入家族首领战斗。");
            fought = true;
            lastKnown = now;
            combat.Update(battle, touch, hud: rgba);
            return;
        }
        if (fought) combat.Update(new(frame, BountyTerrain.Unconfirmed, null), touch);
        if (now < nextTap) return;
        if (now - lastKnown > Qpc.Milliseconds(fought ? 180_000 : 35_000))
            throw new TimeoutException("未确认家族首领入口、房间或战斗结算。");

        if (!guest && roomKnown && !fought && BountyRosterPage.Read(frame, rgba, hasFamilyTab: false, familyOnly: true) is { } roster)
        {
            Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
            request = null;
            if (rosterSeen) Recruit(roster);
            bgra.CopyTo(evidence);
            rosterSeen = true;
            lastKnown = now;
            return;
        }
        rosterSeen = false;
        if (!fought && navigation.ReadFamilyBossWaitingRoom(rgba))
        {
            request = null;
            roomKnown = true;
            lastKnown = now;
            roomWait.Enter(now);
            if (leaving || roomWait.Expired(now, shortCaptainWait: !guest))
            {
                leaving = true;
                Tap(new(66, 45));
            }
            else if (!guest && !invitedThisRoom)
            {
                foreach (int x in (ReadOnlySpan<int>)[345, 598, 851, 1103])
                    if (navigation.Match("family-boss/invite-slot", new(x, 299, 85, 78)) is { } slot && Tap(slot))
                        break;
            }
            return;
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
            if (rewardPending && Find("恭喜获得|奖励领取成功", new(360, 30, 560, 345)) is not null &&
                Tap(Find("确定|确认", new(400, 460, 480, 240))?.Center ??
                    navigation.ReadUpright(frame, rgba).ConfirmResult, 1000))
            {
                rewardPending = false;
                CompletedForDay = leaving = true;
                status("家族首领奖励已领取。");
                return true;
            }
            if (Find("确定离开队伍", new(495, 317, 301, 100)) is not null &&
                Tap(Find("^确定$", new(702, 466, 217, 116))?.Center)) return true;
            if (fought && Find("挑战成功|挑战失败|战斗胜利|本次对(?i:boss)造成伤害|家族首领", new(275, 5, 720, 357)) is { } result &&
                Tap(Find("^确定$", new(455, 505, 714, 207))?.Center, 1000))
            {
                leaving = settled = true;
                status(result.Text is "挑战成功" or "战斗胜利" ? "家族首领成功结算，返回检查奖励。" : "家族首领已确认本局结算。");
                return true;
            }
            if (Find("家族(?i:boss)|家族首领", new(100, 6, 211, 78)) is not null &&
                Find("战斗部署|队长|未就绪|点击邀请族员", new(70, 310, 1186, 391)) is not null)
            {
                roomKnown = true;
                lastKnown = now;
                roomWait.Enter(now);
                if (leaving || !fought && roomWait.Expired(now, shortCaptainWait: !guest))
                {
                    leaving = true;
                    return Tap(new(66, 45));
                }
                var action = Find(guest ? "^准备$" : "^出发$|^开始挑战$|^开始战斗$", new(953, 605, 311, 100));
                if (action is { } ready && Find("未就绪|至少需要", new(953, 605, 311, 105)) is null &&
                    (FamilyWarScreen.Yellow(rgba, ready.Bounds.Right + 26, ready.Center.Y) ||
                     WeekendVision.Share(rgba, ready.Bounds, static p => p.Item1 > 140 && p.Item1 > p.Item0 + 20 && p.Item1 > p.Item2 + 22) > .25))
                {
                    if (!guest) return Tap(ready.Center, 1000);
                    return roomWait.TryReady(new(frame, GameScene.TeamRoom), touch, ready.Center, now);
                }
                if (!guest && !invitedThisRoom && Find("点击邀请族员", new(267, 365, 990, 38)) is { } empty)
                    return Tap(new(empty.Center.X, 338));
                return true;
            }
            if (Find("家族首领", new(100, 4, 300, 80)) is not null)
            {
                if (Find("奖励已领取|已领取奖励|今日已领取", new(105, 275, 1090, 430)) is not null)
                {
                    if (rewardPending) status("家族首领奖励已领取。");
                    rewardPending = false;
                    CompletedForDay = leaving = true;
                    return Tap(new(65, 40));
                }
                Rect rewardStatus = new(105, 120, 1090, 530);
                bool canClaim = Find("可以领取奖励", rewardStatus) is not null;
                if ((canClaim || Find("(?:已打败|已击败)(?i:boss)", rewardStatus) is not null) &&
                    FindRewardButton(words, evidence, bgra, rgba) is { } claim)
                {
                    if (Tap(claim, 1250)) rewardPending = true;
                    return true;
                }
                if (canClaim) return false; // A label or color miss must not leave a claimable page.
                if (Find("切换|创建队伍|打败这个", new(18, 346, 852, 358)) is null) return false;
                if (guest || leaving || createSent)
                {
                    leaving = true;
                    return Tap(new(65, 40));
                }
                if (Find("已召唤|打败这个", new(532, 349, 326, 89)) is not null &&
                    Find("^创建队伍$", new(342, 558, 263, 83)) is { } create &&
                    FamilyWarScreen.Yellow(rgba, create.Bounds.Left - 29, create.Center.Y) && Tap(create.Center, 970))
                {
                    createSent = true;
                    status("家族首领已创建队伍，准备邀请在线族员。");
                    return true;
                }
                return false;
            }
            if (navigation.ReadLoginHome(rgba) || WeekendRotation.IsHome(words, evidence, bgra))
            {
                if (leaving || guest)
                {
                    if (!guest && !settled && !CompletedForDay) status("家族首领本轮未凑齐队伍，15 分钟后复查。");
                    else if (!guest && !CompletedForDay) status("家族首领奖励尚未确认领取，15 分钟后复查。");
                    completion.TrySetResult();
                    return true;
                }
                return Tap(new GameScreen(frame, GameScene.Home).Find(GameControl.OpenFamilyHall), 970);
            }
            if (navigation.ReadFamilyCourtyard(frame, rgba, rgba: true) is not { } family) return false;
            if (family.Is(GameScene.Guide)) return Tap(family.Entry);
            if (leaving || guest) return Tap(family.Back);
            if (Find("首领", new(145, 117, 160, 89)) is { } door) return Tap(door.Center, 1050);
            if (pages >= 2 || !Tap(new(1175, 365), 1450)) return false;
            pages++;
            return true;
        }

        void Recruit(BountyRosterPage roster)
        {
            if (invitations.WaitingForPress) return;
            if (roster.Tab == BountyRecruitTab.Family && !roomWait.Expired(now, shortCaptainWait: true) &&
                invitations.CountFrom(BountyRecruitTab.Family) < 3)
            {
                navigation.ReadHall(rgba); // Populate the matcher with the current pixels, not the OCR snapshot.
                var player = roster.OnlinePlayers([], evidence, bgra, navigation,
                    roster.FirstOfflineRow(evidence, bgra, navigation)).FirstOrDefault(candidate => !invitations.AlreadyInvited(candidate));
                if (player is not null && invitations.Invite(roster, player, touch))
                {
                    nextTap = now + Qpc.Milliseconds(650);
                    return;
                }
                if (BountyRosterPage.ReadStablePage(evidence, bgra) is null) return;
            }
            if (roster.Close(touch))
            {
                invitedThisRoom = true;
                nextTap = now + Qpc.Milliseconds(700);
            }
        }

        bool Tap(ScreenPoint? point, int wait = 650)
        {
            if (point is not { } at || !new GameScreen(frame, GameScene.Unknown).TapAt(at, touch, holdMs: 65)) return false;
            nextTap = now + Qpc.Milliseconds(wait);
            lastKnown = now;
            return true;
        }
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
        rgba.Dispose();
        bgra.Dispose();
        evidence.Dispose();
    }
}
