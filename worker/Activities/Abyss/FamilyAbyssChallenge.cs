using System.Text.RegularExpressions;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed partial class FamilyAbyssChallenge(string assets, OcrQueue ocr, FamilyAbyssOptions options,
    bool rewards, Action<string> status, Func<int> completedChallenges, Action<string> recordChallenge,
    Func<DateTimeOffset>? clock = null, Action<int>? syncChallenges = null)
    : IFamilyAbyssActivity, IDeferredActivityHandoff, IInvitationResume
{
    public static IFamilyAbyssActivity Create(string assets, OcrQueue ocr, FamilyAbyssOptions options,
        bool rewards, Action<string> status, Func<int> completedChallenges, Action<string> recordChallenge,
        Func<DateTimeOffset>? clock = null, Action<int>? syncChallenges = null) =>
        new FamilyAbyssChallenge(assets, ocr, options, rewards, status, completedChallenges, recordChallenge, clock, syncChallenges);

    private static readonly Rect Title = new(70, 0, 330, 95), Page = new(0, 0, 1280, 720);
    private readonly FamilyAbyssBattle battle = new(assets, status, BloodShadowLayout.ForWorker(status));
    private readonly GameScreenReader navigation = new(assets, freeAttempts: true, rewardSplash: true);
    private readonly Mat rgba = new(), bgra = new(), evidence = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private OcrQueue.Word[] words = [];
    private FrameStamp? request;
    private long nextRead, nextTap, progress, generation;
    private int? floor, remaining;
    private readonly Dictionary<int, int> bossFloors = [];
    private int? roomBossLevel, fightingFloor;
    private long nextBossRead, lastAdmissionAt;
    private int preparedFloor;
    private bool roomSeen, cardMenu, checkedCards;
    private bool checkedAttempts, pendingSettlement;
    private bool rankClaimPending, rankConfirmed, chestsConfirmed, pointsConfirmed;
    private bool movedAcrossCourtyard;
    private string? pointsBeforeScroll;
    private bool leavingRoom;
    private DateTimeOffset? readySince;
    private DateTimeOffset avoidUntil;
    private ulong? joinedListingId, roomAvatar, previousListingId, previousLeader;
    private readonly HashSet<(bool Leftward, ulong Signature)> swipedTeamPages = [];
    private enum TeamSearch { LaterPages, EarlierPages, ReturnToPrevious }
    private TeamSearch teamSearch;
    private bool searchLeftAfterEnd, sawPreviousTeam;
    private string lastStatus = "";
    private string? settled;
    private bool combatVisible;
    private bool quietRoom, quietRoomOpen;
    private ulong submittedRoomSignature;
    private long lastRoomRead;
    private readonly ActivityHandoff handoff = new();
    private bool attemptsExhausted;
    private bool ReturningHome => handoff.Returning || attemptsExhausted;
    public bool AcceptsHandoffRequest => !rewards;
    public bool IsExtra => false;
    public bool Parked => handoff.Parked;
    public void RequestHandoff(bool requested) => handoff.Requested = requested;

    // An unanswered join can leave the undimmed abyss list behind the invitation.
    // A generic battle HUD or a loading frame cannot establish which team owns it.
    public bool RecognizesOwnScene => !rewards && FamilyAbyssTeamList.Read(rgba) is not null;

    public void ResumeAfterInvitation(long elapsed)
    {
        // The new input generation clears pending reads and taps. Re-announce even an unchanged list.
        lastStatus = "";
    }

    public void Resume()
    {
        handoff.Reset();
        movedAcrossCourtyard = false;
        readySince = null;
        quietRoom = false;
        swipedTeamPages.Clear();
        teamSearch = TeamSearch.LaterPages;
        searchLeftAfterEnd = sawPreviousTeam = false;
    }
    public Task Completion => completion.Task;
    public CaptureContext CaptureMode => combatVisible ? CaptureContext.Combat : cardMenu ? CaptureContext.Responsive : CaptureContext.Work;
    public int CaptureRate => CaptureMode == CaptureContext.Combat ? FrameLoop.FullRate : FrameLoop.MenuRate;

    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        GameScreenReader.CopyUpright(pixels, rgba);
    }

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        if (Completion.IsCompleted || Parked) return;
        combatVisible = false;
        var wall = clock?.Invoke() ?? DateTimeOffset.UtcNow;
        bool open = FamilyAbyssSchedule.BattleOpen(wall);
        if (!ReturningHome && !(rewards ? FamilyAbyssSchedule.RewardsOpen(wall) : open || FamilyAbyssSchedule.PreparationOpen(wall)))
        {
            battle.Reset(frame, touch);
            completion.TrySetResult();
            return;
        }
        long now = Qpc.Now;
        if (frame.Generation != generation)
        {
            generation = frame.Generation;
            request = null;
            nextTap = nextRead = 0;
            quietRoom = false;
            progress = now;
        }
        if (!rewards && open && LoadingRoster(rgba))
        {
            combatVisible = true;
            quietRoom = false;
            roomSeen = true;
            pendingSettlement = true;
            fightingFloor = null;
            readySince = null;
            progress = now;
            Report("家族深渊队伍正在载入战斗。");
            return;
        }
        bool battleHud = !rewards && open && FamilyAbyssBattle.IsAbyssHud(rgba);
        if (!rewards && open && (roomSeen || battleHud) &&
            (battle.TryRelay(frame, rgba, touch, options.FirstRelay, options.SecondRelay, options.AllowPaidRelay) ||
             battle.Update(frame, rgba, touch, PercentEnabled(inBattle: true))))
        {
            combatVisible = true;
            quietRoom = false;
            roomSeen = true;
            pendingSettlement = true;
            if (options.PercentMode == "floor" && fightingFloor is null) CheckBossLevel(frame);
            readySince = null;
            progress = now;
            request = null;
            Report(fightingFloor.HasValue ? $"家族深渊第 {fightingFloor} 层战斗中。" : "家族深渊战斗中。");
            return;
        }
        if (now - progress > Qpc.Milliseconds(55_000))
            throw new TimeoutException($"家族深渊未确认页面进度，上一步为{lastStatus}");
        if (now < nextTap) return;
        if (!rewards && FamilyAbyssTeamList.Read(rgba) is { } teams)
        {
            request = null;
            quietRoom = false;
            SearchTeams(frame, touch, teams, wall);
            return;
        }
        if (!rewards && FamilyAbyssTeamList.DismissNotice(rgba) is { } dismiss)
        {
            request = null;
            if (new GameScreen(frame, GameScene.Unknown).TapAt(dismiss, touch))
                nextTap = now + Qpc.Milliseconds(400);
            return;
        }
        if (!ReturningHome && !rewards && roomSeen && AbyssVision.AdventureLayout(rgba))
        {
            request = null;
            if (new GameScreen(frame, GameScene.Unknown).TapAt(new(865, 565), touch))
                nextTap = now + Qpc.Milliseconds(600);
            return;
        }
        // A previously confirmed idle room has no action to take while its state is unchanged.
        // Loading, battle, room list and its notice checks run before this gate; changed pixels,
        // the opening boundary, the ready timeout and handoff all wake the normal reader.
        bool QuietRoomUnchanged() =>
            quietRoom && !handoff.Requested && !ReturningHome &&
            quietRoomOpen == open && (!open || readySince is { } since && wall - since < TimeSpan.FromSeconds(60)) &&
            now - lastRoomRead < Qpc.Milliseconds(3000) &&
            RoomWaitSignature(rgba, ignoreCountdown: !open) == submittedRoomSignature;
        if (request is null && QuietRoomUnchanged()) return;
        Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        if (cardMenu && CardPanel(frame, touch))
        {
            request = null;
            return;
        }
        // The animated drop screen can obscure the OCR evidence between menu frames.
        // Confirm only the splash. The following team damage table records the attempt.
        if (!rewards && navigation.ReadRewardSplash(frame, rgba) is { ConfirmResult: { } confirm } popup)
        {
            request = null;
            if (popup.TapAt(confirm, touch, holdMs: 40))
            {
                nextTap = Qpc.Now + Qpc.Milliseconds(650);
                Report("已确认深渊奖励弹窗。");
            }
            return;
        }
        var result = ocr.TakeConfirmed(frame, candidate => candidate.Frame == request && candidate.Region == "family-abyss");
        if (result is not null)
        {
            request = null;
            if (result.Error is not null) throw new InvalidOperationException("读取家族深渊页面失败。", result.Error);
            words = result.Words;
            quietRoom = false;
            Act(frame, touch, wall, open);
        }
        if (request is { } sent && ocr.RequestExpired(sent, now, 2500)) request = null;
        if (request is null && now >= nextTap && now >= nextRead && !QuietRoomUnchanged())
        {
            bgra.CopyTo(evidence);
            if (!rewards)
            {
                submittedRoomSignature = RoomWaitSignature(rgba, ignoreCountdown: !open);
                lastRoomRead = now;
            }
            ocr.Submit(frame, "family-abyss", bgra);
            request = frame;
            nextRead = now + Qpc.Milliseconds(270);
        }
    }

    internal static unsafe ulong RoomWaitSignature(Mat rgba, bool ignoreCountdown = false)
    {
        // Sample the full room, except the clock text and chat badge. A changed
        // signature only invalidates the wait; it can never authorize an action.
        ulong hash = 14695981039346656037UL;
        int rows = rgba.Rows, cols = rgba.Cols;
        for (int y = 3; y < rows; y += 8)
        {
            var row = new ReadOnlySpan<uint>((void*)rgba.Ptr(y), cols);
            for (int x = 3; x < row.Length; x += 8)
            {
                if ((ignoreCountdown && x >= 1000 && y is >= 646 and < 682) || (x < 90 && y is >= 639 and < 673))
                    continue;
                hash = (hash ^ (row[x] & 0x00ffffffU)) * 1099511628211UL;
            }
        }
        return hash;
    }

    private void Act(FrameStamp frame, TouchLoop touch, DateTimeOffset wall, bool open)
    {
        var screen = new GameScreen(frame, GameScene.Unknown);
        bool Tap(ScreenPoint? point, int delay = 600)
        {
            if (point is not { } p || !screen.TapAt(p, touch, holdMs: 40)) return false;
            nextTap = Qpc.Now + Qpc.Milliseconds(delay);
            return true;
        }
        bool Label(string pattern, Rect area, int delay = 600) => Tap(Find(pattern, area)?.Center, delay);
        if (Find("恭喜获得", new(455, 55, 382, 125)) is not null &&
            Label("^确定$", new(487, 583, 300, 117), 650))
        {
            if (rankClaimPending)
            {
                rankConfirmed = true;
                rankClaimPending = false;
                Report("已领取家族深渊排名奖励。");
            }
            else Report("已确认深渊奖励弹窗。");
            return;
        }
        if (Find("挑战结束", new(545, 15, 450, 140)) is not null &&
            Find("小队成员", new(370, 169, 220, 69)) is not null &&
            Find("本轮伤害", new(708, 169, 225, 69)) is not null)
        {
            var level = Find("第[0-9]+层", new(365, 107, 193, 67));
            var score = Find("^[0-9]+$", new(733, 230, 155, 47));
            var name = Find(".+", new(423, 230, 291, 47));
            if (level is null || score is null || name is null) return;
            string key = $"{level.Value.Text}/{name.Value.Text}/{score.Value.Text}";
            pendingSettlement = false;
            if (settled != key)
            {
                recordChallenge(key);
                settled = key;
                checkedCards = cardMenu = false;
                fightingFloor = null;
                readySince = null;
                remaining = null;
                battle.Reset(frame, touch);
                Report($"已确认{level.Value.Text}小队伤害结算，累计 {completedChallenges()} 次。");
            }
            Label("点击任意位置继续|任意位置继续", new(330, 635, 620, 82), 850);
            return;
        }
        if (Find("拒绝", new(300, 480, 320, 100)) is not null &&
            Find("同意", new(660, 480, 325, 100)) is not null)
        {
            bool family = !handoff.Requested && !ReturningHome && Find("家族深[渊淵]组队邀请", new(430, 170, 420, 70)) is not null &&
                Find("来自族员", new(80, 185, 280, 85)) is not null;
            if (Label(family && !rewards ? "同意" : "拒绝", new(300, 480, 650, 100)) && family && !rewards)
            {
                readySince = null;
                joinedListingId = roomAvatar = null;
            }
            return;
        }
        if (Find("(?i)lv[.]?[0-9]+", new(210, 115, 575, 115)) is not null &&
            Find("(?i)[x×][0-9]+", new(960, 160, 165, 105)) is not null &&
            Find("^[0-9]+$", new(170, 245, 62, 76)) is not null &&
            Label("^返回$", new(500, 620, 280, 100), 850))
        {
            roomSeen = true;
            pendingSettlement = true;
            Report("已退出个人观战，等待本队结算。");
            return;
        }
        if (!cardMenu && Find("深[渊淵]卡只能|每张卡只能使用一次", new(130, 393, 1015, 65)) is not null &&
            Find("一键装配|一键卸下", new(1030, 336, 210, 70)) is not null)
        {
            Tap(new(1220, 45));
            return;
        }
        if (Find("退出队伍|离开队伍|解散队伍|离开房间", new(180, 195, 930, 290)) is not null &&
            Find("取消", new(280, 450, 340, 150)) is { } cancelLeave)
        {
            if (leavingRoom || rewards) Label("确定|确认|离开|退出", new(650, 450, 350, 150), 800);
            else Tap(cancelLeave.Center, 800);
            return;
        }
        if (Find("小队搭配", Title) is not null &&
            Find("一键上阵|快速编辑|方案列表", new(270, 630, 1000, 90)) is not null)
        {
            Tap(new(46, 35));
            return;
        }
        if (ReturningHome)
        {
            if (navigation.ReadLoginHome(rgba) || WeekendRotation.IsHome(words, evidence, bgra))
            {
                if (attemptsExhausted) completion.TrySetResult();
                else handoff.ConfirmHome();
            }
            else if (FamilyCourtyardNavigation.IsAbyssAdventure(words, evidence, bgra))
                Tap(new(52, 56));
            else if (navigation.ReadFamilyCourtyard(frame, rgba, rgba: true) is { Scene: GameScene.FamilyHall } courtyard)
                Tap(courtyard.Back);
            return;
        }
        if (RewardPanel(Tap) || rewards && PersonalRewards(frame, touch, Tap)) return;
        if (rewards && Find("家族状况", new(470, 0, 500, 85)) is not null &&
            Find("挑战次数", new(1080, 57, 180, 40)) is not null)
        {
            var rankButton = Find("(?<!已)领取奖励", new(946, 649, 334, 71));
            if (rankButton is { } claim && YellowButton(claim) && Tap(claim.Center, 700))
                rankClaimPending = true;
            else if (rankConfirmed || Find("已领取|未上榜|无排名奖励|未参与|暂无奖励", new(492, 569, 783, 151)) is not null ||
                EmptyRankFooter(evidence) && EmptyRankFooter(bgra))
            {
                Report("已核对深渊排名奖励，无待领取项目。");
                rankConfirmed = true;
                Tap(new(230, 360));
            }
            return;
        }
        if (Find("深[渊淵]冒[险險]", new(35, 435, 210, 177)) is { } shortcut)
        {
            if (Tap(new(shortcut.Center.X, shortcut.Center.Y - 20))) Report("从主页进入深渊冒险。");
            return;
        }
        if (Find("深[渊淵]冒[险險]", Title) is not null)
        {
            if (rewards)
            {
                if (rankConfirmed && chestsConfirmed && pointsConfirmed)
                {
                    completion.TrySetResult();
                    return;
                }
                if (!rankConfirmed) { Label("上轮成绩", new(820, 0, 115, 107)); return; }
                if (chestsConfirmed) { Label("个人积分", new(940, 0, 102, 107)); return; }
            }
            if (!rewards && adventureCards && cardMenu && closingCards)
            {
                useEntranceLoadout = preparedAtEntrance = true;
                cardMenu = adventureCards = false;
            }
            if (!rewards && !open && !preparedAtEntrance &&
                Label("深[渊淵]卡牌", new(695, 44, 130, 55), 180))
            {
                battle.Reset(frame, touch);
                BeginCards(default, atEntrance: true);
                return;
            }
            if (Label("深[渊淵]挑战", new(700, 485, 365, 135))) Report("进入家族深渊挑战。");
            return;
        }
        if (Find("忍者小队武器宝物商店召唤", new(25, 649, 605, 66)) is not null ||
            navigation.ReadLoginHome(rgba))
        {
            movedAcrossCourtyard = false;
            if (Tap(new GameScreen(frame, GameScene.Home).Find(GameControl.OpenFamilyHall)))
                Report("从主页进入家族庭院。");
            return;
        }
        if (navigation.ReadFamilyCourtyard(frame, rgba, rgba: true) is { Scene: GameScene.Guide, Entry: { } welcome })
        {
            Tap(welcome);
            return;
        }
        if (Find("在线成员", new(880, 10, 300, 82)) is not null &&
            Find("家族换装|家族荣誉", new(925, 610, 350, 108)) is not null)
        {
            const string portal = "深[渊淵](?:挑战|冒险)|备战副本";
            if (Find(portal, new(1000, 295, 205, 145)) is not null) Tap(new(1080, 361));
            else if (Find(portal, new(1008, 123, 265, 160)) is not null ||
                VisibleCourtyardPortal(evidence) && VisibleCourtyardPortal(bgra)) Tap(new(1141, 435));
            else if (!movedAcrossCourtyard)
                movedAcrossCourtyard = Tap(new(1172, 367), 2000);
            else Tap(new(90, 65));
            return;
        }
        if (Find("深[渊淵]挑战", Title) is not null)
        {
            bool lobby = rewards && Find("刷新队伍", new(60, 620, 160, 100)) is not null;
            bool roomHeader = !lobby && Find("深[渊淵]效果|保留队伍", new(200, 80, 560, 65)) is not null;
            var roomCard = roomHeader ? cardVision.RoomCardButton(bgra) : null;
            var collapseDeployment = roomHeader && !roomCard.HasValue ? cardVision.CollapseDeploymentButton(bgra) : null;
            bool room = roomHeader && (roomCard.HasValue || collapseDeployment.HasValue ||
                Find("深[渊淵]卡|战斗部署|返回观战|通灵兽", new(306, 607, 940, 110)) is not null);
            if (lobby || room)
            {
                bool hasCurrentFloor = UpdateNumbers(room);
                if (room && (Find("返回观战", new(950, 605, 320, 99)) is not null ||
                    Find("战斗中", new(0, 145, 1280, 450)) is not null))
                {
                    roomSeen = true;
                    pendingSettlement = true;
                    readySince = null;
                    progress = Qpc.Now;
                    Report("本队仍在战斗，等待全队结算。");
                    return;
                }
                if (rewards)
                {
                    if (room || chestsConfirmed) Tap(new(47, 45));
                    else if (Label("深[渊淵]宝箱", new(1040, 35, 115, 72))) Report("打开深渊宝箱。");
                    return;
                }
                progress = Qpc.Now;
                if (remaining == 0)
                {
                    Report("深渊剩余可失败次数为零。");
                    completion.TrySetResult();
                    return;
                }
                if (room)
                {
                    if (handoff.Requested && !pendingSettlement && !cardMenu &&
                        Find("^(?:准备|准备挑战)$", new(960, 605, 320, 81)) is not null &&
                        Find("取消准备|已准备", new(960, 605, 320, 108)) is null)
                    {
                        if (Tap(new(47, 45))) leavingRoom = true;
                        return;
                    }
                    if (Find("禁止他人加入队伍", new(28, 87, 219, 59)) is not null)
                    {
                        leavingRoom = true;
                        readySince = null;
                        roomSeen = checkedCards = cardMenu = false;
                        if (Tap(new(47, 45))) Report("队长已转给当前角色，退出并重新加入族员队伍。");
                        return;
                    }
                    leavingRoom = false;
                    roomSeen = true;
                    roomAvatar ??= FamilyAbyssTeamList.RoomLeaderAvatar(rgba);
                    if (!hasCurrentFloor || open && remaining is null) return;
                    if (useEntranceLoadout)
                    {
                        useEntranceLoadout = false;
                        checkedCards = preparedGoal == DesiredCards(open);
                        preparedFloor = floor.GetValueOrDefault();
                    }
                    if (cardMenu)
                    {
                        cardMenu = false;
                        checkedCards = closingCards && preparedFloor == floor;
                    }
                    if (!checkedCards || preparedFloor != floor || preparedGoal != DesiredCards(open))
                    {
                        if (collapseDeployment.HasValue)
                        {
                            Tap(collapseDeployment);
                            return;
                        }
                        if (Tap(roomCard ?? Find("深[渊淵]卡", new(820, 620, 155, 100))?.Center))
                        {
                            battle.Reset(frame, touch);
                            BeginCards(DesiredCards(open));
                        }
                        return;
                    }
                    bool ready = Find("取消准备|已准备", new(960, 605, 320, 108)) is not null;
                    if (open && ready)
                    {
                        readySince ??= wall;
                        if (wall - readySince >= TimeSpan.FromSeconds(60))
                        {
                            if (Tap(new(47, 45)))
                            {
                                avoidUntil = wall.AddSeconds(15);
                                leavingRoom = true;
                                roomSeen = checkedCards = cardMenu = false;
                                Report("队伍准备后60秒未开战，退出寻找其他族员队伍。");
                            }
                            return;
                        }
                    }
                    if (open && checkedCards && !ready &&
                        Label("^(?:准备|准备挑战)$", new(960, 605, 320, 81), 1000))
                    {
                        readySince = null;
                        Report($"第 {floor} 层已准备，等待族员队长开战。");
                        return;
                    }
                    quietRoom = !open || ready;
                    quietRoomOpen = open;
                    Report($"已在深渊第 {floor} 层队伍，剩余可失败 {remaining} 次，等待开战。");
                    return;
                }
            }
        }
        if (roomSeen && Find("挑战结束|挑战成功|挑战失败|伤害统计|本次伤害|挑战完成", Page) is not null)
        {
            Label("任意位置继续|点击.{0,5}继续|确定|返回队伍", new(240, 500, 850, 220), 850);
        }
    }

    private bool RewardPanel(Func<ScreenPoint?, int, bool> tap)
    {
        if (Find("目前已通关", new(300, 111, 678, 161)) is null ||
            Find("查看宝箱奖励", new(840, 90, 390, 170)) is null) return false;
        if (Find("当前挑战次数[:：]?[0-9]+", new(840, 536, 370, 157)) is { } attempts)
        {
            int count = int.Parse(Regex.Match(attempts.Text, "[0-9]+").Value);
            if (count > completedChallenges()) syncChallenges?.Invoke(count);
            checkedAttempts = true;
            if (rewards && count < 3 && Find("挑战BOSS次数达到3次", new(80, 540, 836, 135)) is not null)
            {
                Report($"本周挑战 {count} 次，未达到领取深渊宝箱所需的 3 次。");
                chestsConfirmed = true;
                tap(new(65, 360), 650);
                return true;
            }
        }
        if (!rewards)
        {
            if (checkedAttempts || options.PercentMode != "completed") tap(new(65, 360), 650);
            return true;
        }
        var row = new Rect(34, 397, 1212, 188);
        foreach (var claim in OcrLabels.Find(words, "(?<!已)领取", row))
        {
            if (!OcrLabels.SameGlyphs(evidence, bgra, claim.Bounds, dark: true)) continue;
            if (!YellowButton(claim)) continue;
            if (tap(claim.Center, 800)) Report("领取深渊宝箱。");
            return true;
        }
        var claimed = OcrLabels.Find(words, "已领取", row)
            .Where(hit => OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds, dark: true))
            .Select(hit => hit.Center.X).Order().ToArray();
        if (claimed.Length == 5 && claimed.Zip(claimed.Skip(1)).All(pair => pair.Second - pair.First > 80))
        {
            Report("已确认五个深渊宝箱均已领取。");
            chestsConfirmed = true;
            tap(new(65, 360), 650);
        }
        return true;
    }

    private bool PersonalRewards(FrameStamp frame, TouchLoop touch, Func<ScreenPoint?, int, bool> tap)
    {
        if (Find("个人深[渊淵]积分[:：][0-9]+", new(472, 72, 330, 66)) is not { } score)
            return false;
        int points = int.Parse(Regex.Match(score.Text, "[0-9]+").Value);
        using var buttons = bgra.SubMat(new Rect(891, 146, 112, 449));
        using var yellow = new Mat();
        Cv2.InRange(buttons, new Scalar(0, 130, 185, 0), new Scalar(145, 255, 255, 255), yellow);
        foreach (var label in OcrLabels.Find(words, "(?<!已)领取", new(887, 153, 120, 443)))
        {
            if (!YellowButton(label) || !OcrLabels.SameGlyphs(evidence, bgra, label.Bounds, dark: true)) continue;
            if (tap(label.Center, 800)) Report("领取深渊个人积分奖励。");
            return true;
        }
        if (Cv2.CountNonZero(yellow) > 1000) return true;
        var tiers = OcrLabels.Find(words, "[0-9]+分", new(254, 139, 212, 463))
            .Where(hit => OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds, dark: true))
            .Select(hit => int.Parse(hit.Text[..^1])).ToArray();
        if (tiers.Length == 0) return true;
        string signature = string.Join(",", tiers);
        if (tiers.Any(tier => tier > points) || signature == pointsBeforeScroll)
        {
            pointsConfirmed = true;
            Report("已核对深渊个人积分奖励，无待领取项目。");
            tap(new(1025, 101), 650);
        }
        else if (touch.Swipe(frame, new(762, 491), new(762, 280), durationMs: 450))
        {
            pointsBeforeScroll = signature;
            nextTap = Qpc.Now + Qpc.Milliseconds(950);
        }
        return true;
    }

    internal static bool VisibleCourtyardPortal(Mat image)
    {
        using var region = image.SubMat(new Rect(1060, 290, 180, 269));
        using var blue = new Mat();
        Cv2.InRange(region, new Scalar(172, 24, 0, 0), new Scalar(255, 148, 67, 255), blue);
        return Cv2.CountNonZero(blue) >= region.Rows * region.Cols * .11;
    }

    private bool YellowButton(OcrLabels.Hit label)
    {
        var fill = rgba.At<Vec4b>(label.Center.Y, Math.Max(0, label.Bounds.X - 10));
        return fill.Item0 >= 185 && fill.Item1 >= 130 && fill.Item2 < fill.Item1 - 32;
    }

    private static bool EmptyRankFooter(Mat image)
    {
        // The full-width strip goes blank after collection. The label and button both disappear.
        using var bar = image.SubMat(new Rect(519, 672, 748, 47));
        using var background = new Mat();
        Cv2.InRange(bar, new Scalar(73, 51, 59, 0), new Scalar(79, 57, 65, 255), background);
        return Cv2.CountNonZero(background) >= bar.Rows * bar.Cols * .999;
    }

    private bool UpdateNumbers(bool room)
    {
        Rect number = room ? new(492, 0, 150, 75) : new(1045, 116, 210, 90);
        int? readFloor = Find("第[零〇一二三四五六七八九十百千0-9]+层", number) is { } hit ?
            ReadFloor(hit.Text[1..^1]) : null;
        if (!readFloor.HasValue) return false;
        if (floor != readFloor) remaining = null;
        floor = readFloor;
        if (room)
        {
            var label = Find("(?i)lv[.]?[0-9]+", new(625, 0, 395, 75));
            roomBossLevel = label is { } boss ? int.Parse(Regex.Match(boss.Text, "[0-9]+").Value) : null;
            if (roomBossLevel is { } level) bossFloors[level] = floor.Value;
        }
        Rect footer = room ? new(900, 686, 380, 34) : new(600, 475, 310, 85);
        var attempts = Find("(?:剩余)?可失败次数[:：]?[0-9]+", footer);
        if (attempts is { } value) remaining = int.Parse(Regex.Match(value.Text, "[0-9]+").Value);
        else if (room && Find("可失败次数", footer) is not null && OneAttemptInRoom(rgba)) remaining = 1;
        return true;
    }

    private static bool OneAttemptInRoom(Mat rgba)
    {
        // On the recorded floor-47 room the lone white “1” is too narrow for the text detector.
        using var digit = rgba.SubMat(new Rect(1187, 692, 23, 27));
        using var ink = new Mat();
        Cv2.InRange(digit, new Scalar(205, 205, 205, 0), Scalar.All(255), ink);
        var bounds = Cv2.BoundingRect(ink);
        if (bounds.Width is < 4 or > 5 || bounds.Height is < 13 or > 15) return false;
        int left = bounds.X, right = bounds.Right - 2;
        for (int y = bounds.Y + 3; y < bounds.Bottom - 1; y++)
            if (ink.At<byte>(y, left) != 0 || ink.At<byte>(y, right) == 0) return false;
        return ink.At<byte>(bounds.Y + 1, left) != 0;
    }

    internal static int? ReadFloor(string text)
    {
        if (int.TryParse(text, out int value)) return value > 0 ? value : null;
        int total = 0, digit = 0;
        foreach (char c in text)
        {
            int unit = c switch { '千' => 1000, '百' => 100, '十' => 10, _ => 0 };
            if (unit > 0) { total += Math.Max(1, digit) * unit; digit = 0; }
            else if ((digit = "零一二三四五六七八九".IndexOf(c == '〇' ? '零' : c)) < 0) return null;
        }
        return total + digit > 0 ? total + digit : null;
    }

    private void CheckBossLevel(FrameStamp frame)
    {
        long now = Qpc.Now;
        const string region = "family-abyss-boss-level";
        var result = ocr.TakeConfirmed(frame, candidate => candidate.Region == region &&
            frame.CapturedAt - candidate.Frame.CapturedAt < Qpc.Milliseconds(1200));
        if (result?.Text is { } text && Regex.Match(text, @"(?i)lv\s*\.?\s*(\d{1,3})\b") is { Success: true } match)
        {
            int level = int.Parse(match.Groups[1].Value);
            if (bossFloors.TryGetValue(level, out int observed))
                fightingFloor = observed;
            // In the recorded high-floor rooms level climbs by five per floor (41=220, 44=235, 45=240, 46=245).
            // The room can retain its old label after the clan advances. Anchor this scaling to this room.
            else if (floor >= 41 && roomBossLevel == floor * 5 + 15 && level >= roomBossLevel &&
                (level - roomBossLevel) % 5 == 0)
                fightingFloor = (level - 15) / 5;
        }
        if (fightingFloor.HasValue || now < nextBossRead) return;
        using var label = rgba.SubMat(new Rect(418, 20, 142, 56));
        Cv2.CvtColor(label, bgra, ColorConversionCodes.RGBA2BGRA);
        ocr.Submit(frame, region, bgra);
        nextBossRead = now + Qpc.Milliseconds(550);
    }

    private bool PercentEnabled(bool inBattle = false) =>
        options.UsePercentCard(inBattle ? fightingFloor : floor, completedChallenges(), remaining);

    private OcrLabels.Hit? Find(string pattern, Rect area)
    {
        foreach (var hit in OcrLabels.Find(words, pattern, area))
            if (OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds, dark: true) ||
                OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds)) return hit;
        return null;
    }

    private static bool LoadingRoster(Mat image)
    {
        if (!Black(640, 162) || !Black(640, 360) || !Black(1120, 50)) return false;
        // Badges can cover the banner centres. The roster fills the left column first,
        // so check its first three blue margins and black dividers even in a partial team.
        return Banner(image.At<Vec4b>(165, 180)) && Banner(image.At<Vec4b>(164, 835)) ||
            Banner(image.At<Vec4b>(188, 108)) && Black(108, 200) &&
            Banner(image.At<Vec4b>(298, 108)) && Black(108, 308) && Banner(image.At<Vec4b>(405, 108));

        bool Black(int x, int y)
        {
            var p = image.At<Vec4b>(y, x);
            return Math.Max(Math.Max(p.Item0, p.Item1), p.Item2) < 12;
        }
        static bool Banner(Vec4b p) => Math.Abs(p.Item0 - 39) < 15 &&
            Math.Abs(p.Item1 - 100) < 15 && Math.Abs(p.Item2 - 191) < 15;
    }

    private void SearchTeams(FrameStamp frame, TouchLoop touch, FamilyAbyssTeamList.View list, DateTimeOffset wall)
    {
        progress = Qpc.Now;
        readySince = null;
        if (roomSeen || leavingRoom)
        {
            previousListingId = joinedListingId;
            previousLeader = roomAvatar;
            joinedListingId = roomAvatar = null;
            roomSeen = leavingRoom = false;
            if (cardMenu) cardMenu = checkedCards = false;
            if (pendingSettlement) checkedAttempts = pendingSettlement = false;
        }
        var screen = new GameScreen(frame, GameScene.Unknown);
        bool Tap(ScreenPoint point, int delay)
        {
            if (!screen.TapAt(point, touch, holdMs: 40)) return false;
            nextTap = Qpc.Now + Qpc.Milliseconds(delay);
            return true;
        }
        // The next task cannot reliably read the challenge list's stylized title.
        // Keep ownership until the same home check used for handoff succeeds.
        if (list.NoAttempts || attemptsExhausted)
        {
            attemptsExhausted = true;
            Report("深渊剩余可失败次数为零，返回主页。");
            Tap(new(47, 45), 800);
            return;
        }
        if ((handoff.Returning || handoff.Requested) && !pendingSettlement)
        {
            // Don't cancel an admission that was just sent. A still-confirmed list
            // after the grace period is safe to leave without starting another one.
            if (joinedListingId is not null && Qpc.Now - lastAdmissionAt < Qpc.Milliseconds(3500)) return;
            if (Tap(new(47, 45), 800))
            {
                joinedListingId = null;
                handoff.TryBegin();
            }
            return;
        }
        if (options.PercentMode == "completed" && !checkedAttempts && syncChallenges is not null)
        {
            Tap(new(1100, 50), 600); // The challenge-count chest on the recognized list.
            return;
        }

        FamilyAbyssTeamList.Team? oldTeam = null;
        foreach (var team in list.Teams)
        {
            if (team.Join is not { } join) continue;
            bool previous = previousListingId is { } former ? former == team.ListingId :
                previousLeader is { } leader && FamilyAbyssTeamList.SameAvatar(leader, team.Avatar);
            if (previous)
            {
                if (wall >= avoidUntil) oldTeam = team;
                continue;
            }
            Join(team.ListingId, join);
            return;
        }
        sawPreviousTeam |= oldTeam.HasValue;
        if (swipedTeamPages.Count == 0) searchLeftAfterEnd |= list.CanScrollLeft;
        bool lookingLeft = teamSearch == TeamSearch.EarlierPages;
        bool returning = teamSearch == TeamSearch.ReturnToPrevious;
        bool scanned = swipedTeamPages.Contains((!lookingLeft, list.Signature));
        if (!lookingLeft && list.CanScrollRight && !scanned && !(returning && oldTeam.HasValue))
        {
            Swipe(leftward: true);
            return;
        }
        if (oldTeam is { Join: { } fallback } old && (!searchLeftAfterEnd || returning || lookingLeft && scanned))
        {
            Join(old.ListingId, fallback);
            return;
        }
        // If the first page was clipped, or we passed the previous team, search back towards the left.
        if (!returning && (sawPreviousTeam || searchLeftAfterEnd) && (!lookingLeft || !scanned))
        {
            if (Swipe(leftward: false)) teamSearch = TeamSearch.EarlierPages;
            return;
        }
        if (lookingLeft && sawPreviousTeam && searchLeftAfterEnd)
        {
            // Both ends have been searched. Revisit the old card and tap it only if it is still available.
            if (Swipe(leftward: true))
            {
                swipedTeamPages.Clear();
                swipedTeamPages.Add((true, list.Signature));
                teamSearch = TeamSearch.ReturnToPrevious;
            }
            return;
        }
        if (Tap(new(145, 685), 1400))
        {
            // Refresh can retain the scroll position. Include the pages to its left on the next search.
            searchLeftAfterEnd = !lookingLeft && swipedTeamPages.Count > 0;
            swipedTeamPages.Clear();
            teamSearch = TeamSearch.LaterPages;
            sawPreviousTeam = false;
            Report("正在刷新家族深渊队伍。");
        }

        bool Swipe(bool leftward)
        {
            int from = leftward ? 1050 : 325, to = leftward ? 325 : 1050;
            if (!touch.Swipe(frame, new(from, 659), new(to, 659), durationMs: 250)) return false;
            swipedTeamPages.Add((leftward, list.Signature));
            nextTap = Qpc.Now + Qpc.Milliseconds(600);
            return true;
        }
        void Join(ulong listingId, ScreenPoint point)
        {
            if (!Tap(point, 600)) return;
            joinedListingId = listingId;
            lastAdmissionAt = Qpc.Now;
            swipedTeamPages.Clear();
            teamSearch = TeamSearch.LaterPages;
            searchLeftAfterEnd = sawPreviousTeam = false;
            Report("加入可用的家族深渊队伍。");
        }
    }

    private void Report(string text)
    {
        if (lastStatus == text) return;
        lastStatus = text;
        progress = Qpc.Now;
        status(text);
    }

    public void Dispose()
    {
        cardVision.Dispose();
        battle.Dispose();
        navigation.Dispose();
        rgba.Dispose();
        bgra.Dispose();
        evidence.Dispose();
    }
}
