using OpenCvSharp;
using System.Text.RegularExpressions;

namespace Ninja3Worker;

internal sealed class DailyBounty(string assets, OcrQueue ocr, char grade, IBountyRankMatcher? rank,
    bool activeInvite, bool passiveInvite, Action? quotaExhausted = null, bool invitedMatch = false,
    Func<bool>? giveOrdersPriority = null, bool regularHandlesSocial = false, Action<string>? status = null,
    Action<BountySocialGoal>? targetsChanged = null, BountyRewardQuotas? rewardQuotas = null, string? altName = null,
    int joinInterval = 30, bool ownedOrdersOnly = false)
    : IBountyActivity
{
    public static IBountyActivity Create(string assets, OcrQueue ocr, char grade, IBountyRankMatcher? rank,
        bool activeInvite, bool passiveInvite, Action? quotaExhausted = null, bool invitedMatch = false,
        Func<bool>? giveOrdersPriority = null, bool regularHandlesSocial = false, Action<string>? status = null,
        Action<BountySocialGoal>? targetsChanged = null, BountyRewardQuotas? rewardQuotas = null, string? altName = null,
        int joinInterval = 30, bool ownedOrdersOnly = false) =>
        new DailyBounty(assets, ocr, grade, rank, activeInvite, passiveInvite, quotaExhausted, invitedMatch, giveOrdersPriority,
            regularHandlesSocial, status, targetsChanged, rewardQuotas, altName, joinInterval, ownedOrdersOnly);

    private static readonly Rect RoomGrade = new(270, 0, 105, 90);
    private static readonly Rect GradeButton = new(680, 625, 112, 90);
    private static readonly Rect QuickJoinButton = new(1010, 630, 220, 75);
    private static readonly Rect Footer = new(940, 620, 340, 95);
    private static readonly Rect OrderCounter = new(351, 156, 27, 31);
    private static readonly int[] GradeRows = [246, 306, 365, 423];
    private readonly GameScreenReader reader = new(assets, navigation: true, freeAttempts: true,
        bountyBoard: true, dailyBounty: true);
    private readonly BountyBattleReader battleReader = new(assets, readGroundCoins: true);
    private readonly BountyBattle combat = new(assets: assets);
    private readonly RegionRecruitment recruitment = new(teamChannel: true);
    private readonly BountyRewardQuotas rewards = rewardQuotas ?? new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Mat rgba = new();
    private readonly Mat bgra = new();
    private readonly Mat evidence = new();
    private readonly Mat counterZoom = new();
    private readonly Mat counterInput = new();
    private readonly Mat pendingHsv = new();
    private readonly Mat pendingMask = new();
    private BountyRoomInvitations invitations = new();
    private readonly string targetName = activeInvite && (grade != 'S' || ownedOrdersOnly) ? (altName ?? "").Trim().Normalize() : "";
    private bool altInvitePending, altInvited;
    private readonly Dictionary<BountyRecruitTab, int> reportedInvites = [];
    private BountyRecruitTab? requestedTab, scanningTab;
    private BountyRecruitTab? rosterImageTab;
    private readonly RoomRosterScan rosterScan = new();
    private BountySocialGoal visitedTabs;
    private long lastRosterProgress;
    private GameScreen screen;
    private ScreenPoint? declineInvitation;
    private GameScene previous;
    private BountyBoard? board;
    private BountyBattleScreen battle;
    private FrameStamp? request;
    private long generation;
    private long lastKnown;
    private long? battleUnknownSince;
    private BountyCaptainDeparture? captainDeparture;
    private long? invitationAcceptedAt;
    private Task<bool>? settlementPress;
    private long nextAction;
    private readonly TeamRoomWait roomWait = new();
    private bool guestHeaderRead;
    private long joinedAt;
    private readonly TeamBoardJoin orderJoin = new(joinInterval);
    private bool publicRoomPrepared;
    private readonly Mat hallTitles = new(), lastHallTitles = new(), titlesBeforeSwipe = new();
    private long hallStableSince;
    private bool lookingLater = true, sawEarlierEnd, sawLaterEnd, afterHallSwipe;
    private int? freeBaseline;
    private bool checkedTasks;
    private bool animatedTaskPanel;
    private BountySocialGoal goals = BountySocialGoal.Both, triedTabs, rosterTopConfirmed;
    private BountySocialGoal? lastReportedTargets, lastReportedSocial, lastRoundGoals;
    private bool socialBlocked, quotaKnown;
    private bool ClaimedTasks => goals == BountySocialGoal.None;
    public BountySocialGoal SocialInviteTargets => socialOnly ? goals : BountySocialGoal.Both;
    private BountySocialGoal RecruitGoals => ownedOrdersOnly && !Paired ? BountySocialGoal.Both : ClanCleanup ? BountySocialGoal.Family :
        !socialOnly && (Paired || ClaimedTasks) ? BountySocialGoal.Both : goals;
    private bool checkingFree;
    private bool selectedDailyGrade;
    private bool attemptedFree;
    private bool checkedFree;
    private bool confirmedRoom;
    private bool reviewedReadyGuest;
    private bool qualifiedInvitation;
    private bool reportedGuestRoom;
    private bool ownsRoom;
    private bool sawBattle;
    private bool done;
    private int quickJoinMisses;
    private Task<bool>? quickJoinPress;
    private bool checkedOrderCount;
    private int lastReportedOrderCount = -1;
    private bool recheckAfterDefeat;
    private BountyRosterPage? panel;
    private bool recruiting, leftDailyRoom, ownedTeamFallback;
    private long openedAt, finalRoomCheck;
    private long? ownedRostersScannedAt;
    private long? lastInvitePressedAt;
    private bool yieldForOrders, offeredOrdersTurn, returning, socialOnly, passiveWaiting, offerBreak;
    private bool openedOwnList, selectingOwnCard, ownedRoomTimedOut;
    private int? ownedOrderCount;
    private string? deferred;
    private string? waitingStatus;
    public string CompletionMessage { get; private set; } = $"{grade}级悬赏次数和每日任务奖励已确认。";
    public bool CanYield => !returning && (yieldForOrders || passiveWaiting && screen.Is(GameScene.Home) ||
        offerBreak && screen.Scene is GameScene.DailyBounty or GameScene.BountyOrders);
    public bool IsExtra => false;
    public bool YieldToNextDaily => yieldForOrders || offerBreak;
    public bool WaitingForInvitation => passiveWaiting;
    public bool RewardQuotaExhausted => rewards.IsExhausted(grade, GameDay());
    public bool MayRecruitWhenIdle => activeInvite && !Order;
    public bool FinishedInvitedRound { get; private set; }
    public bool Parked { get; private set; }
    public void ReturnToHome() => returning = true;
    public void RecheckTeamRewards() => checkedTasks = false;
    public void Resume()
    {
        if (passiveWaiting)
        {
            socialBlocked = false;
            checkedOrderCount = false;
        }
        yieldForOrders = returning = offerBreak = Parked = checkedTasks = false;
        passiveWaiting = false;
    }
    private bool Order => grade == 'S';
    private bool Paired => targetName.Length != 0;
    private bool ClanCleanup => Paired && socialOnly && goals.HasFlag(BountySocialGoal.Family);
    private bool UseNamedAlt => Paired && !ClanCleanup;
    private bool SearchingAlt => UseNamedAlt && !altInvited && (RecruitGoals & ~triedTabs) != 0;
    private bool CanPostRecruitment => ownsRoom && confirmedRoom && recruiting && activeInvite && !Paired &&
        (ownedOrdersOnly || !Order && quotaKnown && !socialOnly && !RewardQuotaExhausted);
    public Task Completion => completion.Task;
    private bool PublicOrderGuest => Order && !ownedOrdersOnly && !invitedMatch && !qualifiedInvitation &&
        !ownsRoom && !socialOnly && joinedAt != 0 && !done && !returning && !sawBattle;
    public CaptureContext CaptureMode => screen.Scene switch
    {
        GameScene.Battle => CaptureContext.Combat,
        GameScene.BountyOrders when Order && !ownedOrdersOnly && !socialOnly => CaptureContext.RegionalWatch,
        _ when ownedOrdersOnly && recruitment.Active => CaptureContext.Responsive,
        GameScene.TeamRoom or GameScene.Unknown when PublicOrderGuest && !publicRoomPrepared &&
            Qpc.Now - joinedAt < Qpc.Milliseconds(8500) => CaptureContext.Responsive,
        _ => CaptureContext.Work
    };
    public int CaptureRate => CaptureMode == CaptureContext.Work ? FrameLoop.MenuRate : FrameLoop.FullRate;
    internal GameScene Scene => screen.Scene;
    public bool HasExpandedInvitation => screen.Is(GameScene.TeamInvitation);
    public bool CanRecheckInterruptedScene => invitedMatch && invitationAcceptedAt.HasValue &&
        screen.Scene is GameScene.Unknown or GameScene.Battle;
    public bool CanReceiveBountyInvite => !ownedOrdersOnly && !invitedMatch && !confirmedRoom && joinedAt == 0 && screen.IsBountyInviteCheckpoint;

    public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels)
    {
        board = null;
        if (screen.Is(GameScene.BountyOrders) && stamp.Generation == generation && Order && !ownedOrdersOnly &&
            checkedOrderCount && checkedTasks && !socialOnly && !done && !returning && rank is not null &&
            reader.ReadLiveBountyBoard(stamp, pixels, rank, reverse: false, orderJoin.CheckRefreshOnCard) is { } live)
        {
            screen = new(stamp, GameScene.BountyOrders);
            board = live;
            declineInvitation = null;
            panel = null;
            return;
        }
        GameScreenReader.CopyUpright(pixels, rgba);
        var gray = reader.PrepareUprightGray(rgba);
        panel = BountyRosterPage.Read(stamp, rgba);
        declineInvitation = reader.DeclineTeamInvitation();
        if (declineInvitation is not null)
        {
            screen = new(stamp, GameScene.TeamInvitation);
            battle = new(stamp, BountyTerrain.Unconfirmed, null);
            return;
        }
        bool battleRead = false;
        if (confirmedRoom && screen.Is(GameScene.Battle) && panel is null && !reader.ShowsBountySettlementOrReward())
        {
            // Both readers look at the same upright frame. A confirmed home must override
            // residual combat HUD matches, even on the first frame outside the fight.
            if (reader.Match("startup-home") is not null || reader.IsLoginHome(allowDailyVariant: true))
            {
                battleReader.Reset();
                battle = new(stamp, BountyTerrain.Unconfirmed, null);
                screen = new(stamp, GameScene.Home);
                return;
            }
            battle = battleReader.Read(stamp, rgba, gray);
            battleRead = true;
            if (battle.Active)
            {
                screen = new(stamp, GameScene.Battle);
                return;
            }
        }
        screen = panel?.Screen ?? (PublicOrderGuest ? reader.ReadVerifiedSRoom(stamp) : null)
            ?? reader.ReadPreparedDailyBounty(stamp, rgba);
        if (screen.Is(GameScene.BountyOrders) && BountyOwnedOrderPage.IsList(rgba))
            screen = screen with { Scene = GameScene.BountyOwnedOrders };
        animatedTaskPanel = false;
        if (panel is null && screen.Scene is GameScene.Unknown or GameScene.DailyBounty or GameScene.BountyMenu &&
            reader.Match("bounty-daily/tasks-close", threshold: .91) is not null)
        {
            using var paper = new Mat(rgba, new Rect(745, 175, 70, 28));
            var color = Cv2.Mean(paper);
            if (color.Val0 is > 205 and < 245 && color.Val1 is > 174 and < 222 && color.Val2 is > 115 and < 185)
            {
                animatedTaskPanel = true;
                screen = new(stamp, GameScene.BountyTasks);
            }
        }
        board = Order && screen.Is(GameScene.BountyOrders) && rank is not null && declineInvitation is null
            ? reader.ReadPreparedBountyBoard(stamp, rgba, rank, reverse: false, rgba: true) : null;
        if (screen.Scene is GameScene.Unknown or GameScene.Battle)
        {
            if (!battleRead) battle = battleReader.Read(stamp, rgba, gray);
        }
        else
            battle = new(stamp, BountyTerrain.Unconfirmed, null);
        if (battle.Active)
            screen = screen with { Scene = GameScene.Battle };
        else if (screen.Is(GameScene.Battle))
            screen = new(stamp, GameScene.Unknown);
        if (screen.Scene is GameScene.Home or GameScene.Hall or GameScene.BountyMenu or GameScene.DailyBounty
            or GameScene.BountyOrders or GameScene.Settlement)
            battleReader.Reset();
    }

    public void Decide(FrameStamp stamp, TouchLoop touch)
    {
        if (completion.Task.IsCompleted)
            return;
        long now = Qpc.Now;
        if (settlementPress is { } pressed)
        {
            if (!pressed.IsCompleted) return;
            settlementPress = null;
            if (pressed.IsCompletedSuccessfully && pressed.Result)
            {
                FinishRound();
                status?.Invoke($"受邀的{grade}级悬赏已点击结算确定，等待离开结算页。");
            }
        }
        if (invitations.ConfirmPress())
        {
            lastRosterProgress = now;
            lastInvitePressedAt = now;
            if (altInvitePending)
            {
                altInvited = true;
                status?.Invoke("已向指定小号发送悬赏组队邀请。");
            }
        }
        if (!invitations.WaitingForPress) altInvitePending = false;
        if (stamp.Generation != generation)
        {
            orderJoin.Reset();
            if (screen.Is(GameScene.BountyOrders)) checkedOrderCount = false;
            if (generation == 0 && invitedMatch)
            {
                joinedAt = now;
                invitationAcceptedAt = stamp.CapturedAt;
                nextAction = now + Qpc.Milliseconds(850);
            }
            generation = stamp.Generation;
            guestHeaderRead = false;
            request = null;
            rosterScan.ResetCursor();
            lastKnown = now;
        }
        // A successful press only proves that we answered the invitation. The old activity
        // may keep running behind it, including its combat HUD and settlement buttons.
        bool guestRoom = screen.Is(GameScene.TeamRoom) && !ownsRoom && (invitedMatch || qualifiedInvitation) &&
            !returning && !done && !recheckAfterDefeat && !sawBattle && panel is null && declineInvitation is null &&
            (screen.Ready is not null || reader.Match("prepared") is not null);
        bool matchingGuestRoom = guestRoom && ReadGrade(null, "room-grade-", RoomGrade) == grade;
        if (invitationAcceptedAt is { } accepted && declineInvitation is null)
        {
            if (!touch.IsCurrent(stamp) || now - stamp.CapturedAt > Qpc.Milliseconds(200)) return;
            // A ready guest may see just one frame of the room before the captain starts.
            // Record the evidence before retiring the old generation, but act only on a fresh frame.
            if (matchingGuestRoom)
                ConfirmGuestRoom();
            else if (stamp.CapturedAt - accepted >= Qpc.Milliseconds(screen.Scene is GameScene.Home or
                GameScene.Hall or GameScene.BountyMenu or GameScene.DailyBounty or GameScene.BountyOrders ? 5000 : 20_000))
            {
                if (touch.ChangeScene(stamp)) Fail($"未确认进入受邀的{grade}级悬赏队伍");
                return;
            }
            else if (!guestRoom)
                return;
        }
        if (invitedMatch && sawBattle && !done && screen.Is(GameScene.Home))
        {
            if (!touch.ChangeScene(stamp)) return;
            ClearRoom();
            status?.Invoke($"受邀的{grade}级悬赏已返回主页，未确认结算，继续原任务。");
            completion.TrySetResult();
            return;
        }
        // Guests have no departure receipt. Only a verified room followed by loading
        // cards can extend the wait through black frames and the battle intro.
        if (screen.Is(GameScene.Unknown) && (sawBattle || confirmedRoom && !ownsRoom &&
            (battleUnknownSince.HasValue || BountyTeamRoomPage.ShowsLoadingCards(rgba))))
        {
            long since = battleUnknownSince ??= stamp.CapturedAt;
            if (stamp.CapturedAt - since >= Qpc.Milliseconds(sawBattle ? 20_000 : BountyTeamRoomPage.LoadingTimeoutMs))
            {
                if (touch.ChangeScene(stamp))
                    Fail(sawBattle ? "悬赏开战后连续 20 秒无战斗、结算或可识别页面，未确认结算" : "悬赏出发后 90 秒仍未确认开战。");
                return;
            }
            if (previous == GameScene.Unknown) return;
        }
        else
            battleUnknownSince = null;
        if (screen.Scene != previous)
        {
            guestHeaderRead = false;
            if (screen.Scene is not (GameScene.Unknown or GameScene.TeamRoom))
                captainDeparture = null;
            if (screen.Is(GameScene.BountyDefeat))
                status?.Invoke("本次悬赏挑战失败，返回后复查剩余次数和组队奖励。");
            if (previous == GameScene.TeamRoom && screen.Scene is GameScene.Battle or GameScene.Settlement)
                ReportVisitedTabs("战斗已开始");
            if (previous == GameScene.Hall)
            {
                hallStableSince = 0;
                afterHallSwipe = false;
                lookingLater = true;
                sawEarlierEnd = sawLaterEnd = false;
            }
            if (previous == GameScene.BountyOrders)
            {
                if (PublicOrderGuest && !orderJoin.JoinPressed) joinedAt = 0;
                // The public quota changes on settlement, not on a list refresh.
                // Clear it on departure instead of re-reading through animated highlights.
                checkedOrderCount = false;
                orderJoin.Reset();
            }
            if (screen.Is(GameScene.BountyOrders) && !sawBattle && (confirmedRoom || roomWait.Entered))
                ClearRoom();
            if (screen.Is(GameScene.TeamRoom))
                selectingOwnCard = false;
            previous = screen.Scene;
            touch.ChangeScene(stamp);
            return;
        }
        ScreenPoint? decline = declineInvitation;
        if (decline is null && screen.Is(GameScene.Battle))
        {
            if (confirmedRoom)
            {
                ownedRoomTimedOut = false;
                if (!sawBattle && (invitedMatch || qualifiedInvitation))
                    status?.Invoke($"受邀的{grade}级悬赏已开战。");
                sawBattle = true;
                combat.Update(battle, touch, rewardQuotaExhausted: RewardQuotaExhausted, hud: rgba);
                lastKnown = now;
            }
            else
                Fail("未确认当前战斗属于所选悬赏等级。");
            return;
        }
        combat.Update(new(stamp, BountyTerrain.Unconfirmed, null), touch);
        if (now < nextAction)
            return;
        if (confirmedRoom && ownsRoom && !sawBattle && captainDeparture is { } launch && launch.Loading(screen.Scene))
        {
            // Loading cards and black frames are not interactive. Anchor the deadline
            // to departure, independently of scene generation and OCR progress.
            if (launch.Expired(now)) Fail("悬赏出发后 90 秒仍未确认开战。");
            return;
        }
        bool teamRoom = screen.Is(GameScene.TeamRoom);
        if (now - lastKnown > Qpc.Milliseconds(teamRoom ? 75_000 : 40_000))
        {
            if (confirmedRoom && (sawBattle || teamRoom || screen.Is(GameScene.Settlement)))
                lastKnown = now;
            else
            {
                Fail("等待悬赏页面或进度确认超时。");
                return;
            }
        }
        if (decline is not null && !passiveInvite)
        {
            Tap(decline.Value);
            return;
        }
        // The accepted invitation and the current room grade plus the ready/prepared button
        // are enough to act. Keep OCR for unknown grades and room reward bookkeeping.
        if (matchingGuestRoom && !roomWait.Expired(now))
        {
            ConfirmGuestRoom();
            roomWait.Enter(now);
            if (HandoffGuest() is GuestRoomHandoff.ReadyRequested or GuestRoomHandoff.WaitingForCaptain) return;
        }
        if (PublicOrderGuest && teamRoom && panel is null && decline is null && !roomWait.Expired(now) &&
            screen.Ready is not null && reader.BountyMatches("room-grade-S"))
        {
            confirmedRoom = true;
            roomWait.Enter(now);
            if (HandoffGuest() == GuestRoomHandoff.ReadyRequested) return;
        }
        if (PublicOrderGuest && teamRoom && screen.Ready is null && reader.Match("prepared") is not null &&
            reader.BountyMatches("room-grade-S"))
            publicRoomPrepared = true;
        if (board is null || !checkedOrderCount) Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        bool recruitInDrawer = CanPostRecruitment && (!ownedOrdersOnly || ownedTeamFallback && panel is not null &&
            RoomRecruitmentOrder.MayPostOwnedOrder(triedTabs, BountyTeamRoomPage.HasReadyOrderParty(rgba, rosterOpen: true),
                !BountyRosterPage.RoomLooksFull(rgba)));
        if (decline is null && ActWithoutOcr())
            return;

        if (decline is null && !SearchingAlt && panel is { Tab: not BountyRecruitTab.Chat } imageRoster)
        {
            if (rosterImageTab == imageRoster.Tab) Act([]);
            bgra.CopyTo(evidence);
            rosterImageTab = imageRoster.Tab;
            request = null;
            return;
        }
        rosterImageTab = null;

        var result = ocr.TakeConfirmed(stamp, candidate => request == candidate.Frame);
        bool expiredRequest = result is null && request is { } sent && ocr.RequestExpired(sent, now, 850);
        if (result is not null || expiredRequest)
            request = null;
        bool sameRoster = decline is null && panel is { } currentRoster && currentRoster.Tab == requestedTab;
        if (result?.Error is { } error)
        {
            if (confirmedRoom && (sawBattle || teamRoom || screen.Is(GameScene.Settlement)))
                nextAction = now + Qpc.Milliseconds(1000);
            else
                completion.TrySetException(error);
            return;
        }
        if (result is not null)
        {
            if (result.Region == "owned-order-count")
            {
                if (decline is null && screen.Is(GameScene.BountyOrders) && !openedOwnList && !ownsRoom &&
                    Tap(BountyOwnedOrderPage.Toggle))
                {
                    string count = OcrLabels.Compact(result.Text ?? "");
                    ownedOrderCount = int.TryParse(count, out int number) && number is > 0 and <= 99 &&
                        OcrLabels.SameGlyphs(evidence, bgra, BountyOwnedOrderPage.Count) ? number : null;
                    openedOwnList = true;
                    return;
                }
            }
            else if (result.Region == "order-count")
            {
                if (decline is null && screen.Is(GameScene.BountyOrders) &&
                    OcrLabels.SameGlyphs(evidence, bgra, OrderCounter, 5, dark: true) && OrderCount(result.Text ?? ""))
                    return;
            }
            else if (result.Region == "bounty-roster-names")
            {
                if (sameRoster && SearchingAlt && Act(BountyRosterPage.PlaceNames(result.Words))) return;
            }
            else if ((result.Region == "bounty-team-channel" ? sameRoster : panel is null) && Act(result.Words))
                return;
        }
        if (request is null)
        {
            bgra.CopyTo(evidence);
            requestedTab = null;
            if (decline is not null)
                ocr.Submit(stamp, "bounty-invitation", bgra, TaskMenuNavigation.InvitationText);
            else if (ownedOrdersOnly && screen.Is(GameScene.BountyOrders) && !openedOwnList && !selectingOwnCard)
            {
                using var crop = new Mat(bgra, BountyOwnedOrderPage.Count);
                Cv2.Resize(crop, counterZoom, default, 4, 4);
                Cv2.CopyMakeBorder(counterZoom, counterInput, 40, 40, 40, 40, BorderTypes.Constant, Scalar.Black);
                ocr.Submit(stamp, "owned-order-count", counterInput);
            }
            else if (!ownedOrdersOnly && screen.Is(GameScene.BountyOrders) && !checkedOrderCount)
            {
                using var crop = new Mat(bgra, new Rect(105, 150, 285, 44));
                Cv2.Resize(crop, counterZoom, default, 3, 3);
                Cv2.CopyMakeBorder(counterZoom, counterInput, 40, 40, 40, 40, BorderTypes.Constant, Scalar.Black);
                ocr.Submit(stamp, "order-count", counterInput);
            }
            else if (panel is { } roster)
            {
                requestedTab = roster.Tab;
                if (SearchingAlt && roster.Tab != BountyRecruitTab.Chat)
                {
                    BountyRosterPage.EnlargeNames(bgra, counterZoom);
                    ocr.Submit(stamp, "bounty-roster-names", counterZoom);
                }
                else
                    ocr.Submit(stamp, "bounty-team-channel", bgra, new Rect(813, 349, 467, 353));
            }
            else
                ocr.Submit(stamp, "daily-bounty", bgra);
            request = stamp;
        }

        bool ActWithoutOcr()
        {
            if (ownedRoomTimedOut && screen.Scene is GameScene.BountyOrders or GameScene.BountyOwnedOrders or GameScene.BountyMenu)
            {
                Fail("自己的 S 级召令未凑齐队员，保留进度后重试。");
                return true;
            }
            if (recheckAfterDefeat && screen.Is(GameScene.TeamRoom))
            {
                if (panel is { } drawer) AfterTap(drawer.Close(touch));
                else Tap(new(65, 50));
                return true;
            }
            if (sawBattle && screen.Scene is GameScene.DailyBounty or GameScene.BountyOrders or GameScene.BountyMenu)
                FinishRound();
            if (invitedMatch && !done && screen.Scene is GameScene.Home or GameScene.Hall or GameScene.BountyMenu or
                GameScene.DailyBounty or GameScene.BountyOrders)
            {
                done = joinedAt == 0 || now - joinedAt > Qpc.Milliseconds(5000);
                if (!done)
                    return true;
                status?.Invoke($"已离开受邀的{grade}级队伍，继续原任务。");
            }
            if (invitedMatch && done && screen.Is(GameScene.TeamRoom))
            {
                if (panel is { } openRoster) AfterTap(openRoster.Close(touch));
                else Tap(new(65, 50));
                return true;
            }
            if (invitedMatch && Order && screen.Is(GameScene.Settlement) &&
                reader.BountyMatches("order-result-title") && screen.ConfirmResult is { } orderConfirm)
                return ConfirmRoundAt(orderConfirm);
            if (panel is { } roster)
            {
                var nextSource = RoomRecruitmentOrder.NextSource(RecruitGoals, triedTabs);
                bool expired = RoomWaitExpired() && !FinishingActiveScan();
                bool full = BountyRosterPage.RoomLooksFull(rgba);
                bool guestReady = !SearchingAlt && !reviewedReadyGuest && (ownedOrdersOnly
                    ? BountyTeamRoomPage.HasReadyOrderParty(rgba, rosterOpen: true)
                    : BountyTeamRoomPage.HasReadyGuest(rgba, rosterOpen: true));
                if (recruitInDrawer && !expired && !full && !guestReady)
                {
                    if (recruitment.Active)
                    {
                        if (roster.Tab == BountyRecruitTab.Chat && recruitment.SelectTeamByImage(now, reader, rgba, at => Tap(at)))
                        {
                            request = null;
                            return true;
                        }
                        return roster.Tab != BountyRecruitTab.Chat && recruitment.Run(now, [], evidence, bgra, rgba,
                            at => Tap(at), () => AfterTap(roster.Close(touch)), status);
                    }
                    if (roster.Tab == BountyRecruitTab.Chat
                        ? recruitment.BeginVisible(now)
                        : recruitment.Begin(now, at => Tap(at), new(1196, 59)))
                        return true;
                }
                if (!activeInvite || !ownsRoom || !confirmedRoom || !recruiting || expired || full || guestReady ||
                    altInvited || nextSource is null)
                {
                    if (AfterTap(roster.Close(touch)))
                    {
                        if (ownedOrdersOnly && recruitment.Active) recruitment.Reset();
                        reviewedReadyGuest |= guestReady;
                        if (expired || full) ReportVisitedTabs(full ? "房间已满" : "组队等待时间已到");
                        recruiting = ownedTeamFallback = false;
                        scanningTab = null;
                        rosterScan.ResetCursor();
                    }
                    return true;
                }
                if (roster.Tab != nextSource.Value)
                {
                    AfterTap(roster.SelectSource(nextSource.Value, touch));
                    return true;
                }
                if (scanningTab != roster.Tab)
                {
                    scanningTab = roster.Tab;
                    visitedTabs |= roster.Source;
                    rosterScan.ResetCursor();
                }
                return invitations.WaitingForPress;
            }
            if (recruiting && (scanningTab is not null || now - openedAt >= Qpc.Milliseconds(3000)))
            {
                // A sent invitation can collapse the drawer. Keep the per-room identities and completed tabs.
                if (ownedOrdersOnly && recruitment.Active) recruitment.Reset();
                recruiting = ownedTeamFallback = false;
                scanningTab = null;
                rosterScan.ResetCursor();
            }
            if (screen.Is(GameScene.TeamRoom) && RoomWaitExpired() && !FinishingActiveScan())
            {
                if (!ownsRoom)
                {
                    HandoffGuest();
                    return true;
                }
                if (finalRoomCheck == 0) finalRoomCheck = now;
                // A player may have joined while the last page was being scanned.
                if (reader.BountyMatches("minimum-players") || now - finalRoomCheck > Qpc.Milliseconds(2500))
                {
                    ReportVisitedTabs("组队等待时间已到");
                    if (socialOnly && ownsRoom) socialBlocked = true;
                    if (Tap(new(65, 50))) ownedRoomTimedOut = ownedOrdersOnly;
                    return true;
                }
            }
            if (screen.Is(GameScene.TeamRoom) && guestHeaderRead)
            {
                // Different captures of a still header can vary slightly due to emulator filtering.
                // Read the grade and reward limit again only when the text area actually changes.
                if (SameRoomText(RoomGrade) && SameRoomText(BountyRewardQuotas.RoomRewardArea))
                {
                    HandoffGuest();
                    return true;
                }
                guestHeaderRead = false;
            }
            switch (screen.Scene)
            {
                case GameScene.Home when returning:
                    Parked = true;
                    return true;
                case GameScene.Home:
                    if (done)
                    {
                        if (invitedMatch && FinishedInvitedRound)
                            status?.Invoke($"受邀的{grade}级悬赏已回到主页，继续原任务。");
                        if (deferred is null) completion.TrySetResult();
                        else completion.TrySetException(new ActivityDeferredTodayException(deferred));
                        return true;
                    }
                    if (passiveWaiting) { Parked = true; lastKnown = now; return true; }
                    return screen.Find(GameControl.OpenGatheringHall) is { } entrance && Tap(entrance, 1400);
                case GameScene.Hall:
                    if (done || returning || passiveWaiting)
                        return Tap(new(65, 50));
                    return FindBountyInHall();
                case GameScene.BountyMenu:
                    if (done || returning || passiveWaiting)
                        return Tap(new(65, 50));
                    return Tap(!checkedTasks && !ownedOrdersOnly ? new(155, 675) : Order ? new(930, 400) : new(360, 400));
                case GameScene.BountyOwnedOrders:
                    if (!ownedOrdersOnly || done || returning || !openedOwnList && !selectingOwnCard)
                        return Tap(BountyOwnedOrderPage.Toggle);
                    if (!selectingOwnCard && reader.BountyMatches("own-empty"))
                    {
                        return CloseOwnedList();
                    }
                    return false;
                case GameScene.BountyLeaveRoom:
                    if (Tap(new(810, 525)))
                    {
                        ClearRoom();
                        leftDailyRoom = !Order && !Paired && !recheckAfterDefeat;
                        return true;
                    }
                    return false;
                case GameScene.BountyDifficulty when !Order:
                    int y = GradeRows["DCBA".IndexOf(grade)];
                    using (var selected = new Mat(rgba, new Rect(460, y - 5, 40, 10)))
                    {
                        var color = Cv2.Mean(selected);
                        if (color.Val0 <= 225 || color.Val1 <= 185 || color.Val2 <= 75) return Tap(new(640, y));
                        if (!Tap(new(640, 490))) return false;
                        selectedDailyGrade = true;
                        return true;
                    }
                case GameScene.Reward:
                    checkedTasks = false;
                    return screen.ConfirmResult is { } reward ? Tap(reward) :
                        reader.BountyMatches("reward-blank-title") && reader.BountyMatches("reward-blank-close") &&
                        Tap(new(1150, 685));
                case GameScene.BountyDefeat:
                    if (screen.ConfirmResult is not { } defeat || !Tap(defeat))
                        return false;
                    FinishRound();
                    recheckAfterDefeat = true;
                    return true;
                case GameScene.DailyBounty when Order:
                case GameScene.BountyOrders when !Order:
                    return Tap(new(65, 50));
                case GameScene.DailyBounty or GameScene.BountyOrders when done || returning || passiveWaiting:
                    return Tap(new(65, 50));
                case GameScene.DailyBounty when yieldForOrders:
                    yieldForOrders = false;
                    return true;
                case GameScene.DailyBounty when !checkedTasks:
                    return Tap(new(330, 670));
                case GameScene.BountyOrders when !checkedTasks && !ownedOrdersOnly:
                    return Tap(new(65, 50));
                case GameScene.BountyOrders when !checkedOrderCount && reader.BountyMatches("order-locked"):
                    quotaExhausted?.Invoke();
                    deferred = "S级召令悬赏须通过等级测试后开启。";
                    return ReturnHome();
                case GameScene.BountyOrders when ownedOrdersOnly:
                    if (ownsRoom && !confirmedRoom && !selectingOwnCard && joinedAt != 0)
                    {
                        if (now - joinedAt >= Qpc.Milliseconds(7000))
                            Fail("未确认自己的 S 级召令队伍已创建。");
                        return true;
                    }
                    return false;
                case GameScene.BountyOrders when checkedOrderCount && socialOnly:
                    return WaitForSocial("S级奖励次数已用完");
                case GameScene.BountyOrders when checkedOrderCount && board is { } teams:
                    if (!teams.ShowsOnlyS(reverse: false))
                    {
                        if (teams.SelectOnlyS(touch, reverse: false))
                            SetAction(700);
                        return true;
                    }
                    var action = orderJoin.Update(screen, touch, now, teams.JoinS, teams.Refresh, teams.Feedback);
                    if (action == BoardAction.Join)
                    {
                        if (joinedAt == 0) joinedAt = now;
                        lastKnown = now;
                    }
                    else if (!orderJoin.Joining)
                    {
                        joinedAt = 0;
                        if (action == BoardAction.Refresh) lastKnown = now;
                    }
                    return true;
            }
            return false;
        }

        bool Act(OcrQueue.Word[] words)
        {
            if (decline is { } reject)
            {
                if (TaskMenuNavigation.ReadInvitation(words, evidence, bgra, reader.IsFriendInvitation()) is { } invite &&
                    invite.Grade == grade &&
                    reader.AcceptTeamInvitation() is { } accept)
                {
                    if (!Tap(accept))
                        return false;
                    ClearRoom();
                    joinedAt = now;
                    invitationAcceptedAt = stamp.CapturedAt;
                    qualifiedInvitation = true;
                    passiveWaiting = false;
                    waitingStatus = null;
                    return true;
                }
                return Tap(reject);
            }
            if (ownedOrdersOnly)
            {
                if (selectingOwnCard && screen.Scene is GameScene.Unknown or GameScene.BountyOwnedOrders or GameScene.BountyOrders)
                {
                    if (BountyOwnedOrderPage.FindCreate(words, evidence, bgra) is not { } create || !Tap(create, 1000))
                        return false;
                    selectingOwnCard = openedOwnList = false;
                    joinedAt = now;
                    return true;
                }
                if (screen.Is(GameScene.BountyOwnedOrders) && openedOwnList)
                {
                    var (card, higher) = BountyOwnedOrderPage.ReadCards(words, evidence, bgra);
                    if (card is { } point && Tap(point))
                    {
                        selectingOwnCard = ownsRoom = true;
                        joinedAt = now;
                        return true;
                    }
                    if (higher > 0 && higher == ownedOrderCount)
                        return CloseOwnedList();
                    return false;
                }
            }
            if (panel is { } roster)
            {
                if (roster.Tab == BountyRecruitTab.Chat && recruitInDrawer && recruitment.Active)
                    return recruitment.Run(now, words, evidence, bgra, rgba, at => Tap(at),
                        () => AfterTap(roster.Close(touch)), status);
                if (!recruiting || scanningTab != roster.Tab) return false;
                if (SearchingAlt && TryInvitePlayer(roster, words, targetName)) return true; // Preserve exact-name filtering for paired rooms.
                if ((rosterTopConfirmed & roster.Source) == 0)
                {
                    if (BountyRosterPage.ReadStableScrollPosition(evidence, bgra) is not { } position) return false;
                    return ScrollRoster(roster, position, towardTop: true);
                }
                int? firstOfflineRow = roster.FirstOfflineRow(evidence, bgra, reader);
                if (!UseNamedAlt && TryInvitePlayer(roster, words, null)) return true;
                if (BountyRosterPage.ReadStablePage(evidence, bgra) is not { } page) return false;
                if (firstOfflineRow.HasValue)
                {
                    CompleteRoster(roster.Tab);
                    ReportRecruitment(roster.Tab, "已检查在线名单");
                    return true;
                }
                return ScrollRoster(roster, page, towardTop: false);
            }
            switch (screen.Scene)
            {
                case GameScene.BountyTasks:
                    if (animatedTaskPanel && Find("每日任[务務]", new(500,155,260,70)) is null)
                        return false;
                    var first = TaskRow(235);
                    var second = TaskRow(345);
                    if ((first.Claim ?? second.Claim) is { } claim)
                        return Tap(claim);
                    if ((first.Source | second.Source) != BountySocialGoal.Both || first.Pending is null || second.Pending is null)
                        return false;
                    if (Tap(new(1025, 155)))
                    {
                        checkedTasks = true;
                        var remaining = (first.Pending == true ? first.Source : BountySocialGoal.None) |
                            (second.Pending == true ? second.Source : BountySocialGoal.None);
                        if (remaining != goals) socialBlocked = false;
                        if (lastRoundGoals == remaining && remaining != BountySocialGoal.None)
                            socialBlocked = true;
                        goals = remaining;
                        lastRoundGoals = null;
                        ReportTargets();
                        return true;
                    }
                    break;
                case GameScene.BountyFreeQuota:
                    if (Order)
                        return Tap(new(810, 170));
                    var purchases = Find(@"今日已购买次数\D{0,3}[0-4]/4", new(450, 150, 375, 400));
                    if (purchases is null)
                        return false;
                    if (!purchases.Value.Text.EndsWith("0/4", StringComparison.Ordinal))
                    {
                        if (!Tap(new(810, 170)))
                            return false;
                        checkedFree = true;
                        return true;
                    }
                    if (!attemptedFree && reader.BountyMatches("free-claim") && Tap(new(640, 480)))
                        return attemptedFree = true;
                    break;
                case GameScene.DailyBounty:
                    var countText = Find("^[:：]?[0-4]$", new(285, 145, 38, 55));
                    if (countText is null)
                        return false;
                    int count = countText.Value.Text[^1] - '0';
                    checkedFree |= attemptedFree && count > freeBaseline;
                    if (!checkedFree)
                    {
                        if (checkingFree && attemptedFree)
                            return false;
                        if (!Tap(new(380, 172)))
                            return false;
                        freeBaseline = count;
                        checkingFree = true;
                        return true;
                    }
                    if (confirmedRoom || roomWait.Entered) ClearRoom();
                    char? selected = ReadGrade(Find("(?<![A-Z])[DCBA](?:级)?(?![A-Z])", GradeButton), "grade-", GradeButton);
                    if (selected != grade && (selected.HasValue || !selectedDailyGrade))
                    {
                        selectedDailyGrade = false;
                        return Tap(new(730, 670));
                    }
                    rewards.Observe(grade, GameDay(), count == 0);
                    if (count == 0)
                        quotaExhausted?.Invoke();
                    socialOnly = count == 0;
                    quotaKnown = true;
                    ReportTargets();
                    if (OfferBreakAfterDefeat()) return true;
                    if (count == 0 && ClaimedTasks)
                        return ReturnHome();
                    if (count == 0 && !offeredOrdersTurn && giveOrdersPriority?.Invoke() == true)
                    {
                        offeredOrdersTurn = yieldForOrders = true;
                        return true;
                    }
                    if (socialOnly && socialBlocked)
                        return WaitForSocial("当前未找到可推进组队任务的队员");
                    if (socialOnly && !activeInvite)
                        return WaitForSocial("每日悬赏奖励次数已用完");
                    if (socialOnly && leftDailyRoom)
                    {
                        leftDailyRoom = false;
                        offerBreak = true;
                        return true;
                    }
                    if (quickJoinPress is { } press)
                    {
                        if (!press.IsCompleted) return true;
                        if (press.IsCompletedSuccessfully && press.Result)
                        {
                            if (now - joinedAt >= Qpc.Milliseconds(5000) ||
                                Find("加入失败.{0,3}队伍已经开始战斗|加入队伍失败|当前暂未找到队伍", new(390, 220, 510, 120)) is not null)
                                WaitForTeams();
                            return true;
                        }
                        // An expired touch never reached the game. Recheck the button without counting a miss.
                        quickJoinPress = null;
                        joinedAt = 0;
                    }
                    if (joinedAt != 0)
                    {
                        if (now - joinedAt < Qpc.Milliseconds(1800)) return true;
                        joinedAt = 0;
                        ownsRoom = false;
                    }
                    if (!Paired && count > 0 && quickJoinMisses < 2)
                    {
                        if (Find("[快捷筷袂][捷速]加入", QuickJoinButton) is null) return false;
                        var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        if (!AfterTap(screen.TapAt(new(1120, 670), touch, holdMs: 70, pressed: receipt))) return false;
                        quickJoinPress = receipt.Task;
                        joinedAt = now;
                        offerBreak = false;
                        return true;
                    }
                    if (Tap(new(875, 670)))
                    {
                        joinedAt = now;
                        ownsRoom = true;
                        offerBreak = false;
                        return true;
                    }
                    break;
                case GameScene.TeamRoom:
                    var room = Find("(?<![A-Z])[DCBAS]级", RoomGrade);
                    char? actual = ReadGrade(room, "room-grade-", RoomGrade);
                    if (invitationAcceptedAt.HasValue && (!guestRoom || actual != grade)) return false;
                    bool capped = !ownedOrdersOnly && actual == grade &&
                        Find(BountyRewardQuotas.RoomLimit, BountyRewardQuotas.RoomRewardArea) is not null;
                    if (capped)
                    {
                        rewards.Observe(grade, GameDay(), true);
                        quotaExhausted?.Invoke();
                    }
                    if (Paired && !ownsRoom && !qualifiedInvitation && !invitedMatch ||
                        actual != grade && (actual is not null || joinedAt == 0) ||
                        socialOnly && !ownsRoom && !qualifiedInvitation && !invitedMatch ||
                        capped && !invitedMatch && !qualifiedInvitation && (!checkedTasks || ClaimedTasks || giveOrdersPriority?.Invoke() == true))
                    {
                        Tap(new(65, 50));
                        return true;
                    }
                    confirmedRoom |= actual == grade || joinedAt != 0 && !invitedMatch && !qualifiedInvitation;
                    if ((invitedMatch || qualifiedInvitation) && !reportedGuestRoom)
                    {
                        if (actual != grade) return false;
                        ConfirmGuestRoom();
                    }
                    roomWait.Enter(now);
                    if (!ownsRoom && actual == grade && (screen.Ready is not null || reader.Match("prepared") is not null))
                    {
                        guestHeaderRead = true;
                        HandoffGuest();
                        return true;
                    }
                    bool minimum = reader.BountyMatches("minimum-players") || Find("至少需要[二三23]人", Footer) is not null;
                    bool qualified = UseNamedAlt
                        ? altInvited && invitations.HasInvitedTeammate(words, evidence, bgra,
                            slot => BountyTeamRoomPage.IsGuestReady(rgba, slot))
                        : !socialOnly || !ownsRoom || invitations.HasInvitedTeammate(words, evidence, bgra);
                    bool readyParty = ownedOrdersOnly ? BountyTeamRoomPage.HasReadyOrderParty(rgba) :
                        BountyTeamRoomPage.HasReadyGuest(rgba);
                    if (!readyParty) reviewedReadyGuest = false;
                    bool waitingForReady = ownedOrdersOnly && Find("队[员友](?:尚未|还未|未)准备|队[员友]未就绪", Footer) is not null;
                    bool captainCanStart = ownsRoom && confirmedRoom && qualified && !minimum && !waitingForReady &&
                        !SearchingAlt && readyParty;
                    if (captainCanStart && BountyTeamRoomPage.FindCaptainDeparture(rgba, ownedOrdersOnly) is { } departure)
                        return StartCaptain(departure);
                    if (ownedOrdersOnly && captainCanStart &&
                        Find("开始(?:战斗|挑战)?|出发", Footer) is { } ownedStart)
                        return StartCaptain(ownedStart.Center);
                    bool postToTeam = ownedOrdersOnly && (minimum || waitingForReady) && !Paired && recruitment.Available(now) &&
                        (lastInvitePressedAt is not { } lastPress || now - lastPress >= Qpc.Milliseconds(3000)) &&
                        RoomRecruitmentOrder.MayPostOwnedOrder(triedTabs, readyParty, hasVacancy: true);
                    if (ownsRoom && confirmedRoom && activeInvite &&
                        (postToTeam || !altInvited && (RecruitGoals & ~triedTabs) != 0) &&
                        (!RoomWaitExpired() || FinishingActiveScan()))
                    {
                        if (BountyRosterPage.FindRoomInviteButton(reader) is { } slot)
                        {
                            if (!recruiting && Tap(slot))
                            {
                                recruiting = true;
                                ownedTeamFallback = postToTeam;
                                openedAt = now;
                            }
                            return true;
                        }
                    }
                    if (!ownedOrdersOnly && !minimum && qualified && (!ownsRoom || !SearchingAlt))
                    {
                        if (Find("开始(?:战斗|挑战)?|出发", Footer) is { } start)
                            return ownsRoom && confirmedRoom ? StartCaptain(start.Center) : Tap(start.Center);
                    }
                    if (!ownsRoom && confirmedRoom)
                        return HandoffGuest() is GuestRoomHandoff.ReadyRequested or GuestRoomHandoff.ExitRequested;
                    if (RoomWaitExpired())
                    {
                        ReportVisitedTabs("组队等待时间已到");
                        if (socialOnly && ownsRoom) socialBlocked = true;
                        if (!Tap(new(65, 50))) return false;
                        ownedRoomTimedOut = ownedOrdersOnly;
                        return true;
                    }
                    break;
                case GameScene.Settlement:
                    bool orderResult = reader.BountyMatches("order-result-title") || reader.IsReverseSettlement();
                    if (orderResult != Order && (orderResult || reader.BountyMatches("daily-result-title")))
                    {
                        Fail("当前结算等级与所选悬赏不符。");
                        return true;
                    }
                    var result = Find("[DCBA]级每日悬赏", new(400, 20, 650, 125));
                    var confirm = Find("确定", new(400, 620, 550, 95));
                    if (result is { } other && other.Text[0] != grade)
                    {
                        Fail("当前结算等级与所选悬赏不符。");
                        return true;
                    }
                    if (!(sawBattle || confirmedRoom || result is not null || orderResult))
                        return false;
                    if (screen.ConfirmResult is { } settled && ConfirmRoundAt(settled) ||
                        confirm is { } ok && ConfirmRoundAt(ok.Center))
                        return true;
                    break;
                default:
                    return screen.Back is { } back && Tap(back);
            }
            return false;

            (BountySocialGoal Source, bool? Pending, ScreenPoint? Claim) TaskRow(int y)
            {
                Rect label = new(390, y, 310, 80), status = new(800, y, 170, 80);
                var who = (Find("好友", label) is null ? BountySocialGoal.None : BountySocialGoal.Friend) |
                    (Find("家族|族员", label) is null ? BountySocialGoal.None : BountySocialGoal.Family);
                if (who is not (BountySocialGoal.Friend or BountySocialGoal.Family))
                    return default;
                if (Find("^已[领領颌]取$", status) is not null)
                    return (who, false, null);
                if (Find("^[领領倾][取収](?:奖励)?$", status) is { } claim)
                    return (who, false, claim.Center);
                if (Find("未完[成咸]|去完成|前往|0/1", status) is not null || Find("0/1", label) is not null || PendingLabel(status))
                    return (who, true, null);
                return (who, null, null);
            }

            OcrLabels.Hit? Find(string pattern, Rect region)
            {
                foreach (var hit in OcrLabels.Find(words, pattern, region))
                    if (OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds, 8) ||
                        OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds, 5, dark: true))
                        return hit;
                return null;
            }
        }

        bool CloseOwnedList()
        {
            if (!Tap(BountyOwnedOrderPage.Toggle)) return false;
            CompletionMessage = "自己的 S 级召令悬赏已清理，未使用 SS+ 召令。";
            openedOwnList = selectingOwnCard = false;
            done = true;
            return true;
        }

        bool OrderCount(string text)
        {
            var quota = Regex.Match(OcrLabels.Compact(text), @"(?<!S)S(?!S|\+)[^0-9]{0,10}([0-7])(?![0-9])", RegexOptions.IgnoreCase);
            if (!quota.Success)
                return false;
            int remaining = quota.Groups[1].Value[0] - '0';
            socialOnly = remaining == 0;
            if (remaining > 0 && remaining != lastReportedOrderCount)
                status?.Invoke($"S级悬赏剩余 {remaining} 次，持续刷新抢队。");
            lastReportedOrderCount = remaining;
            rewards.Observe(grade, GameDay(), socialOnly);
            quotaKnown = true;
            ReportTargets();
            if (socialOnly)
            {
                quotaExhausted?.Invoke();
                if (ClaimedTasks)
                    return ReturnHome();
                if (regularHandlesSocial)
                {
                    CompletionMessage = "S级奖励次数已用完，未领取的好友或族员组队奖励由普通悬赏继续处理。";
                    return ReturnHome();
                }
                return WaitForSocial("S级奖励次数已用完");
            }
            checkedOrderCount = true;
            OfferBreakAfterDefeat();
            return true;
        }

        bool OfferBreakAfterDefeat()
        {
            if (!recheckAfterDefeat) return false;
            recheckAfterDefeat = false;
            if (Order && !socialOnly) return false;
            offerBreak = true;
            return true;
        }

        bool FindBountyInHall()
        {
            using var titles = new Mat(rgba, new Rect(0, 128, 1280, 64));
            Cv2.Resize(titles, hallTitles, new Size(160, 8), interpolation: InterpolationFlags.Area);
            bool Same(Mat other) => !other.Empty() &&
                Cv2.Norm(hallTitles, other, NormTypes.L1) / (160 * 8 * 3) < 2;
            if (hallStableSince == 0 || !Same(lastHallTitles))
            {
                hallTitles.CopyTo(lastHallTitles);
                hallStableSince = now;
                return true;
            }
            if (now - hallStableSince < Qpc.Milliseconds(150)) return true;
            if (reader.FindHallBounty() is { } title) return Tap(new(title.X, 400), 1400);
            if (afterHallSwipe && Same(titlesBeforeSwipe))
            {
                if (lookingLater) sawLaterEnd = true;
                else sawEarlierEnd = true;
                if (sawEarlierEnd && sawLaterEnd)
                {
                    deferred = "已检查集会所卡片列表两端，当前未显示悬赏令。";
                    return ReturnHome();
                }
            }
            if (!afterHallSwipe) lookingLater = reader.BountyCardIsLater() ?? lookingLater;
            else if (sawEarlierEnd || sawLaterEnd) lookingLater = sawEarlierEnd;
            if (screen.BrowseHall(touch, moveLeft: lookingLater, distance: 320))
            {
                hallTitles.CopyTo(titlesBeforeSwipe);
                hallStableSince = 0;
                afterHallSwipe = true;
                SetAction(650);
            }
            return true;
        }

        bool ReturnHome()
        {
            if (!Tap(new(65, 50)))
                return false;
            done = true;
            return true;
        }

        bool WaitForSocial(string reason)
        {
            if (passiveInvite || Paired)
            {
                if (!Tap(new(65, 50))) return false;
                passiveWaiting = true;
                string message = ClanCleanup ? $"{reason}，稍后复查可邀请的族员，其他任务可继续。" :
                    Paired ? $"{reason}，返回主页等待指定小号，其他任务可继续。" :
                    $"{reason}，返回主页等待{GoalTitle(goals)}的{grade}级邀请，其他任务可继续。";
                if (waitingStatus != message) status?.Invoke(message);
                waitingStatus = message;
                return true;
            }
            deferred = $"{reason}，好友或族员组队奖励仍未领取。" +
                (activeInvite ? "本轮主动招募未能推进，被动邀请已关闭。" : "主动邀请和被动邀请均已关闭。");
            return ReturnHome();
        }

        void WaitForTeams()
        {
            quickJoinMisses++;
            if (!offerBreak) status?.Invoke($"未能快捷加入{grade}级队伍，稍后重试，其他任务可继续。");
            offerBreak = true;
            quickJoinPress = null;
            joinedAt = 0;
            SetAction(3000);
        }

        bool RoomWaitExpired() => confirmedRoom && roomWait.Expired(now, shortCaptainWait: ownsRoom) &&
            !(ownedOrdersOnly && CanUseOwnedTeamFallback() && ownedRostersScannedAt is { } scanned &&
                now - scanned < Qpc.Milliseconds(10_000));

        bool CanUseOwnedTeamFallback() => activeInvite && !Paired && !recruitment.Finished;

        void CompleteRoster(BountyRecruitTab tab)
        {
            triedTabs |= BountyRosterPage.SourceOf(tab);
            if (ownedOrdersOnly && RoomRecruitmentOrder.NextSource(RecruitGoals, triedTabs) is null)
                ownedRostersScannedAt ??= now;
        }

        void ConfirmGuestRoom()
        {
            invitationAcceptedAt = null;
            confirmedRoom = true;
            if (reportedGuestRoom) return;
            reportedGuestRoom = true;
            status?.Invoke($"已进入受邀的{grade}级悬赏队伍，等待队长开战。");
        }

        GuestRoomHandoff HandoffGuest()
        {
            var state = roomWait.HandoffGuest(screen, touch, now, new(65, 50));
            if (state == GuestRoomHandoff.ExitRequested)
            {
                ReportVisitedTabs("组队等待时间已到");
                AfterTap(true);
            }
            else if (state == GuestRoomHandoff.ReadyRequested) AfterTap(true, 800);
            return state;
        }

        bool SameRoomText(Rect area)
        {
            using var before = new Mat(evidence, area);
            using var current = new Mat(bgra, area);
            return Cv2.Norm(before, current, NormTypes.INF) <= 24;
        }

        bool FinishingActiveScan() => ownsRoom && (RecruitGoals & ~triedTabs) != 0 &&
            !altInvited && lastRosterProgress != 0 && now - lastRosterProgress < Qpc.Milliseconds(6000);

        bool TryInvitePlayer(BountyRosterPage roster, OcrQueue.Word[] words, string? exactName)
        {
            var step = RoomRosterScan.InviteVisible(roster, words, evidence, bgra, reader, invitations, touch, exactName);
            if (step == RoomRosterStep.Invited)
            {
                altInvitePending = exactName is not null;
                return AfterTap(true, 400);
            }
            return step == RoomRosterStep.Waiting;
        }

        bool ScrollRoster(BountyRosterPage roster, byte[] page, bool towardTop)
        {
            var step = rosterScan.Scroll(roster, page, towardTop, touch, () => lastRosterProgress = now);
            if (step == RoomRosterStep.Scrolled) SetAction(800);
            if (step == RoomRosterStep.Exhausted)
            {
                if (towardTop) rosterTopConfirmed |= roster.Source;
                else
                {
                    CompleteRoster(roster.Tab);
                    ReportRecruitment(roster.Tab, "已扫描到名单末尾");
                }
            }
            return true;
        }

        void ReportRecruitment(BountyRecruitTab tab, string reason)
        {
            int count = invitations.CountFrom(tab);
            if (reportedInvites.TryGetValue(tab, out int reported) && reported == count) return;
            reportedInvites[tab] = count;
            status?.Invoke($"{reason}，本轮已尝试邀请{count}名在线{GoalTitle(BountyRosterPage.SourceOf(tab))}。");
        }

        void ReportVisitedTabs(string reason)
        {
            if ((visitedTabs & BountySocialGoal.Friend) != 0) ReportRecruitment(BountyRecruitTab.Friends, reason);
            if ((visitedTabs & BountySocialGoal.Family) != 0) ReportRecruitment(BountyRecruitTab.Family, reason);
        }

        void ReportTargets()
        {
            if (!checkedTasks) return;
            if (lastReportedTargets != goals)
            {
                lastReportedTargets = goals;
                targetsChanged?.Invoke(goals);
            }
            if (!quotaKnown || !socialOnly || lastReportedSocial == goals) return;
            lastReportedSocial = goals;
            string friend = goals.HasFlag(BountySocialGoal.Friend) ? "未完成" : "已领取";
            string family = goals.HasFlag(BountySocialGoal.Family) ? "未完成" : "已领取";
            string recruitment = activeInvite && goals != BountySocialGoal.None && !(Order && regularHandlesSocial)
                ? $"，本轮{(RecruitGoals == BountySocialGoal.Both ? "" : "仅")}邀请{GoalTitle(RecruitGoals)}" : "";
            status?.Invoke($"{grade}级悬赏奖励次数已用完，好友组队{friend}，家族组队{family}{recruitment}。");
        }

        bool StartCaptain(ScreenPoint point)
        {
            if (captainDeparture is { } previousLaunch && !previousLaunch.MayRetry(now)) return true;
            var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!AfterTap(screen.TapAt(point, touch, holdMs: 70, pressed: receipt))) return false;
            captainDeparture = new(now, receipt.Task);
            return true;
        }

        bool ConfirmRoundAt(ScreenPoint point)
        {
            if (!invitedMatch)
            {
                if (!Tap(point)) return false;
                FinishRound();
                return true;
            }
            if (done) return true; // A queued confirmation must not become a second tap on the same page.
            var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!AfterTap(screen.TapAt(point, touch, holdMs: 70, pressed: receipt))) return false;
            settlementPress = receipt.Task;
            return true;
        }

        void FinishRound()
        {
            FinishedInvitedRound |= invitedMatch;
            if (socialOnly && !invitedMatch) lastRoundGoals = goals;
            ClearRoom();
            done = invitedMatch;
            checkedOrderCount = checkedTasks = false;
            openedOwnList = selectingOwnCard = ownedRoomTimedOut = false;
        }

        void ClearRoom()
        {
            reviewedReadyGuest = false;
            confirmedRoom = ownsRoom = sawBattle = qualifiedInvitation = reportedGuestRoom = false;
            invitationAcceptedAt = null;
            battleUnknownSince = null;
            captainDeparture = null;
            roomWait.Reset();
            guestHeaderRead = false;
            leftDailyRoom = false;
            quickJoinPress = null;
            quickJoinMisses = 0;
            joinedAt = 0;
            orderJoin.Reset();
            publicRoomPrepared = false;
            recruiting = ownedTeamFallback = false;
            ownedRostersScannedAt = lastInvitePressedAt = null;
            requestedTab = scanningTab = null;
            rosterImageTab = null;
            rosterScan.ResetCursor();
            invitations = new();
            altInvitePending = altInvited = false;
            recruitment.Reset();
            reportedInvites.Clear();
            rosterScan.ResetRoom();
            triedTabs = visitedTabs = rosterTopConfirmed = BountySocialGoal.None;
            openedAt = lastRosterProgress = finalRoomCheck = 0;
        }

        void SetAction(int wait)
        {
            lastKnown = now;
            nextAction = now + Qpc.Milliseconds(wait);
        }

        bool Tap(ScreenPoint point, int wait = 700) => AfterTap(screen.TapAt(point, touch, holdMs: 70), wait);

        bool AfterTap(bool submitted, int wait = 700)
        {
            if (!submitted)
                return false;
            SetAction(wait);
            return true;
        }
    }

    private static string GoalTitle(BountySocialGoal group) => group switch
    {
        BountySocialGoal.Friend => "好友", BountySocialGoal.Family => "族员", _ => "好友或族员"
    };

    private unsafe bool PendingLabel(Rect status)
    {
        using var box = new Mat(rgba, status);
        Cv2.CvtColor(box, pendingHsv, ColorConversionCodes.RGB2HSV);
        Cv2.InRange(pendingHsv, new Scalar(4, 130, 90), new Scalar(28, 255, 255), pendingMask);
        Rect bounds = Cv2.BoundingRect(pendingMask);
        if (bounds.X is < 45 or > 75 || bounds.Y is < 15 or > 45 ||
            bounds.Width is < 52 or > 75 || bounds.Height is < 16 or > 28)
            return false;
        Span<int> painted = stackalloc int[bounds.Width];
        painted.Clear();
        for (int y = bounds.Y; y < bounds.Bottom; y++)
        {
            byte* row = (byte*)pendingMask.Ptr(y) + bounds.X;
            for (int x = 0; x < painted.Length; x++)
                if (row[x] != 0)
                    painted[x]++;
        }
        int words = 0, width = 0;
        for (int x = 0; x <= painted.Length; x++)
        {
            if (x < painted.Length && painted[x] >= 3)
            {
                width++;
                continue;
            }
            if (width == 0)
                continue;
            if (width is < 12 or > 24)
                return false;
            width = 0;
            words++;
        }
        return words == 3;
    }

    private char? ReadGrade(OcrLabels.Hit? label, string template, Rect area)
    {
        if (label is { } hit)
            return hit.Text[0];
        if (template == "room-grade-")
        {
            if (reader.BountyMatches("room-grade-S")) return 'S';
            if (reader.Match("room-letter-A") is not null) return 'A';
        }
        foreach (char value in new[] { 'D', 'A' })
            if (reader.BountyMatches(template + value, area))
                return value;
        return null;
    }

    private void Fail(string message) => completion.TrySetException(new InvalidOperationException(message));
    private static DateOnly GameDay() => DailyProgress.GameDay(DateTimeOffset.UtcNow);

    public void Dispose()
    {
        hallTitles.Dispose();
        lastHallTitles.Dispose();
        titlesBeforeSwipe.Dispose();
        evidence.Dispose();
        counterZoom.Dispose();
        counterInput.Dispose();
        pendingHsv.Dispose();
        pendingMask.Dispose();
        bgra.Dispose();
        rgba.Dispose();
        battleReader.Dispose();
        combat.Dispose();
        reader.Dispose();
    }
}
