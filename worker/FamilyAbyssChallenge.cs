using System.Text.RegularExpressions;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed partial class FamilyAbyssChallenge(string assets, OcrQueue ocr, FamilyAbyssOptions options,
    bool rewards, Action<string> status, Func<int> completedChallenges, Action<string> recordChallenge,
    Func<DateTimeOffset>? clock = null, Action<int>? syncChallenges = null)
    : IFramePolicy, IDisposable
{
    private static readonly Rect Title = new(70, 0, 330, 95), Page = new(0, 0, 1280, 720);
    private static readonly int[] Slots = [120, 329, 537, 745, 954, 1162];
    private readonly FamilyAbyssBattle battle = new(assets, status);
    private readonly GameScreenReader navigation = new(assets, freeAttempts: true);
    private readonly BountySquadSelection squad = new(options.Squad, ocr, status, activity: "深渊");
    private readonly Mat rgba = new(), bgra = new(), evidence = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private OcrQueue.Word[] words = [];
    private FrameStamp? request;
    private long nextRead, nextTap, progress, generation;
    private int? floor, remaining;
    private readonly Dictionary<int, int> bossFloors = [];
    private int? roomBossLevel, fightingFloor;
    private long nextBossRead;
    private int preparedFloor;
    private bool roomSeen, cardMenu, checkedCards, checkedSquad;
    private bool checkedAttempts, pendingSettlement;
    private bool rankClaimPending, rankConfirmed, chestsConfirmed, pointsConfirmed;
    private bool movedAcrossCourtyard;
    private string? pointsBeforeScroll;
    private bool leavingRoom;
    private DateTimeOffset? readySince;
    private DateTimeOffset avoidUntil;
    private string? joinedListing, avoidListing, avoidLeader;
    private string lastStatus = "";
    private string? settled;
    private bool combatVisible;
    public Task Completion => completion.Task;
    public CaptureContext CaptureMode => combatVisible ? CaptureContext.Combat : CaptureContext.Work;
    public int CaptureRate => CaptureMode == CaptureContext.Combat ? FrameLoop.FullRate : FrameLoop.MenuRate;

    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        GameScreenReader.CopyUpright(pixels, rgba);
        if (squad.Active) squad.Observe(frame, rgba);
    }

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        if (Completion.IsCompleted) return;
        combatVisible = false;
        var wall = clock?.Invoke() ?? DateTimeOffset.UtcNow;
        bool open = FamilyAbyssSchedule.BattleOpen(wall);
        if (!(rewards ? FamilyAbyssSchedule.RewardsOpen(wall) : open || FamilyAbyssSchedule.PreparationOpen(wall)))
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
            progress = now;
        }
        if (!rewards && open && LoadingRoster(rgba))
        {
            combatVisible = true;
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
            roomSeen = true;
            pendingSettlement = true;
            if (options.PercentMode == "floor" && fightingFloor is null) CheckBossLevel(frame);
            if (squad.Active) squad.Reset();
            readySince = null;
            progress = now;
            request = null;
            Report(fightingFloor.HasValue ? $"家族深渊第 {fightingFloor} 层战斗中。" : "家族深渊战斗中。");
            return;
        }
        if (now - progress > Qpc.Milliseconds(55_000))
            throw new TimeoutException($"家族深渊未确认页面进度，上一步为{lastStatus}");
        if (now < nextTap) return;
        if (squad.Active)
        {
            bool room = RoomFrame(rgba);
            squad.Update(new(frame, room ? GameScene.TeamRoom : GameScene.Unknown), touch);
            if (squad.Confirmed && !squad.Active) checkedSquad = true;
            return;
        }
        Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        var result = ocr.TakeConfirmed(frame, candidate => candidate.Frame == request && candidate.Region == "family-abyss");
        if (result is not null)
        {
            request = null;
            if (result.Error is not null) throw new InvalidOperationException("读取家族深渊页面失败。", result.Error);
            words = result.Words;
            Act(frame, touch, wall, open);
        }
        if (request is { } sent && ocr.RequestExpired(sent, now, 2500)) request = null;
        if (request is null && now >= nextTap && now >= nextRead)
        {
            bgra.CopyTo(evidence);
            ocr.Submit(frame, "family-abyss", bgra);
            request = frame;
            nextRead = now + Qpc.Milliseconds(270);
        }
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
            bool family = Find("家族深[渊淵]组队邀请", new(430, 170, 420, 70)) is not null &&
                Find("来自族员", new(80, 185, 280, 85)) is not null;
            if (Label(family && !rewards ? "同意" : "拒绝", new(300, 480, 650, 100)) && family && !rewards)
            {
                readySince = null;
                joinedListing = null;
            }
            return;
        }
        if (!rewards && cardMenu && CardPanel(frame, touch, Tap)) return;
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
        if ((leavingRoom || rewards) && Find("退出队伍|离开队伍|解散队伍|离开房间", new(180, 195, 930, 290)) is not null &&
            Find("取消", new(280, 450, 340, 150)) is not null)
        {
            Label("确定|确认|离开|退出", new(650, 450, 350, 150), 800);
            return;
        }
        if (Find("小队搭配", Title) is not null &&
            Find("一键上阵|快速编辑|方案列表", new(270, 630, 1000, 90)) is not null)
        {
            Tap(new(46, 35));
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
            bool lobby = Find("刷新队伍", new(60, 620, 160, 100)) is not null;
            bool room = !lobby && Find("深[渊淵]效果|保留队伍", new(200, 80, 560, 65)) is not null &&
                Find("深[渊淵]卡|战斗部署|返回观战|通灵兽", new(306, 607, 940, 110)) is not null;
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
                    if (!hasCurrentFloor) return;
                    if (cardMenu)
                    {
                        cardMenu = false;
                        checkedCards = closingCards && preparedFloor == floor;
                    }
                    if (options.Squad != 0 && !checkedSquad)
                    {
                        squad.Observe(frame, rgba);
                        squad.Begin();
                        request = null;
                        return;
                    }
                    if (!checkedCards || preparedFloor != floor)
                    {
                        if (Find("小队", new(460, 635, 105, 85)) is not null &&
                            Find("通灵兽", new(830, 635, 130, 85)) is not null)
                        {
                            Tap(new(1010, 660));
                            return;
                        }
                        if (Label("深[渊淵]卡", new(820, 620, 155, 100)))
                        {
                            battle.Reset(frame, touch);
                            cardMenu = true;
                            BeginCards();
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
                                avoidLeader = Find(".+", new(92, 141, 430, 48))?.Text;
                                avoidListing = joinedListing;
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
                    Report($"已在深渊第 {floor} 层队伍，剩余可失败 {remaining} 次，等待开战。");
                    return;
                }
                roomSeen = leavingRoom = false;
                readySince = null;
                if (pendingSettlement)
                {
                    checkedAttempts = false;
                    pendingSettlement = false;
                }
                if (options.PercentMode == "completed" && !checkedAttempts && syncChallenges is not null &&
                    Label("深[渊淵]宝箱", new(1040, 35, 115, 72))) return;
                if (JoinAvailableTeam(wall) is { } team && Tap(team.Point))
                {
                    joinedListing = team.Name;
                    Report("加入可用的家族深渊队伍。");
                }
                else
                {
                    Label("刷新队伍", new(60, 620, 160, 100), 1400);
                    Report(floor.HasValue ? $"在深渊第 {floor} 层寻找可加入的队伍。" : "正在寻找可加入的深渊队伍。");
                }
                return;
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
        var attempts = Find("(?:剩余)?可失败次数[:：]?[0-9]+", room ? new(900, 686, 380, 34) : new(600, 475, 310, 85));
        if (attempts is { } value) remaining = int.Parse(Regex.Match(value.Text, "[0-9]+").Value);
        return true;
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

    private static bool RoomFrame(Mat rgba)
    {
        var tag = rgba.At<Vec4b>(26, 519);
        var divider = rgba.At<Vec4b>(80, 530);
        return tag.Item2 > 130 && tag.Item2 > tag.Item1 + 35 &&
            divider.Item0 > 210 && divider.Item1 > 145 && divider.Item2 < 105;
    }

    private static bool LoadingRoster(Mat image)
    {
        if (!Black(640, 162) || !Black(640, 360) || !Black(1120, 50)) return false;
        var left = image.At<Vec4b>(165, 180);
        var right = image.At<Vec4b>(164, 835);
        return Banner(left) && Banner(right);

        bool Black(int x, int y)
        {
            var p = image.At<Vec4b>(y, x);
            return Math.Max(Math.Max(p.Item0, p.Item1), p.Item2) < 12;
        }
        static bool Banner(Vec4b p) => Math.Abs(p.Item0 - 39) < 15 &&
            Math.Abs(p.Item1 - 100) < 15 && Math.Abs(p.Item2 - 191) < 15;
    }

    private (ScreenPoint Point, string? Name)? JoinAvailableTeam(DateTimeOffset wall)
    {
        foreach (var count in OcrLabels.Find(words, @"(?<!\d)[1-9]/10", new(205, 648, 1070, 70)))
        {
            if (!OcrLabels.SameGlyphs(evidence, bgra, count.Bounds)) continue;
            string? name = Find(".+", new(Math.Max(0, count.Center.X - 120), 609, 245, 49))?.Text;
            if (wall < avoidUntil && name is not null && (name == avoidLeader || name == avoidListing)) continue;
            // The white plus is on the right edge of the same team card as its capacity.
            for (int x = count.Center.X + 120; x <= Math.Min(1250, count.Center.X + 164); x++)
            {
                if (White(x, 665) && White(x - 12, 665) && White(x + 12, 665) &&
                    White(x, 653) && White(x, 677) && !White(x - 12, 653) && !White(x + 12, 677))
                    return (new(x, 665), name);
            }
        }
        return null;
        bool White(int x, int y)
        {
            var p = rgba.At<Vec4b>(y, x);
            return Math.Min(Math.Min(p.Item0, p.Item1), p.Item2) >= 234;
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
        battle.Dispose();
        navigation.Dispose();
        squad.Dispose();
        rgba.Dispose();
        bgra.Dispose();
        evidence.Dispose();
    }
}
