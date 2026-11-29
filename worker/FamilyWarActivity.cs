using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class FamilyWarActivity(string assets, OcrQueue ocr, bool playAndCollect, bool autoFill,
    Action<string> status) : IFramePolicy, IDisposable
{
    private readonly GameScreenReader navigation = new(assets, navigation: true, freeAttempts: true);
    private readonly FamilyWarScreen war = new(assets);
    private readonly Mat rgba = new(), bgra = new(), evidence = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private FrameStamp? request;
    private long generation, nextTap, progressAt, submittedAt, nextGroup, nextRoom;
    private int courtyardMoves, scrolls, chestCount, expectedSlots;
    private bool returning, down = true, inList, seenWar, watchingRoom, fillSent, groupInProgress, teamJoined,
        participationClaimed, endClaimed, settled;
    private string? pendingChest;
    private static readonly Rect GroupTitle = new(565, 98, 165, 57), Footer = new(520, 601, 525, 118);

    public Task Completion => completion.Task;
    public string CompletionStatus { get; private set; } = "";

    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels) => GameScreenReader.CopyUpright(pixels, rgba);

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        long now = Qpc.Now;
        if (generation != frame.Generation)
        {
            generation = frame.Generation;
            request = null;
            nextTap = 0;
            progressAt = now;
        }
        if (now < nextTap) return;
        if (now - progressAt >= Qpc.Milliseconds(45_000))
            throw new TimeoutException("未确认家族战入口或当前阶段，稍后重新检查，不记录为已完成。");

        inList = war.ReadList(rgba);
        if (inList)
        {
            seenWar = true;
            progressAt = now;
            if (playAndCollect && now >= nextGroup && Tap(war.GroupEntry(), 520))
            {
                status("家族战 · 已进入团队战，检查参战入口。");
                return;
            }
            if (playAndCollect && pendingChest is null && Tap(war.BattlefieldChest(), 320))
            {
                pendingChest = "战场";
                submittedAt = now;
                return;
            }
        }
        if (pendingChest is not null && now - submittedAt > Qpc.Milliseconds(3_000)) pendingChest = null;

        Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        var result = ocr.TakeConfirmed(frame, candidate => candidate.Frame == request && candidate.Region == "family-war");
        if (result is not null)
        {
            request = null;
            if (result.Error is { } error) throw new InvalidOperationException("读取家族战失败。", error);
            if (Act(result.Words, result.Frame.CapturedAt)) return;
        }
        if (request is { } sent && ocr.RequestExpired(sent, now, 1250)) request = null;
        if (request is null)
        {
            bgra.CopyTo(evidence);
            ocr.Submit(frame, "family-war", bgra);
            request = frame;
        }

        bool Act(OcrQueue.Word[] words, long observedAt)
        {
            OcrLabels.Hit? Find(string pattern, Rect area) => OcrLabels.FindStable(words, evidence, bgra, pattern, area);
            if (Find("同意", new(670, 480, 315, 101)) is not null &&
                Tap(Find("^拒绝$", new(320, 482, 304, 100))?.Center)) return true;
            if (ActInWar(words, frame, touch, now, observedAt, Tap)) return true;
            if (navigation.ReadLoginHome(rgba) || WeekendRotation.IsHome(words, evidence, bgra))
            {
                if (returning) { completion.TrySetResult(); return true; }
                return Tap(new GameScreen(frame, GameScene.Home).Find(GameControl.OpenFamilyHall));
            }
            if (navigation.ReadFamilyCourtyard(frame, rgba, rgba: true) is { } room)
            {
                if (room.Is(GameScene.Guide)) return Tap(room.Entry);
                if (returning) return Tap(room.Back);
                var war = Find("家族战(?:正在进行中|进行中|即将开始)?", new(140, 105, 1020, 482));
                if (war is { } entrance) return Tap(entrance.Center, 1200);
                if (courtyardMoves < 2 &&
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
            return true;
        }
    }

    private bool ActInWar(OcrQueue.Word[] words, FrameStamp frame, TouchLoop touch, long now, long observedAt,
        Func<ScreenPoint?, int, bool> tap)
    {
        OcrLabels.Hit? Find(string pattern, Rect area) => OcrLabels.FindStable(words, evidence, bgra, pattern, area);
        bool YellowTap(OcrLabels.Hit? hit, int wait = 480) => hit is { } h &&
            FamilyWarScreen.Yellow(rgba, h.Bounds.Right + 20, h.Center.Y) && tap(h.Center, wait);

        if (pendingChest is { } kind &&
            Find("胜利奖励|失败奖励|战败奖励|参与奖励|家族战奖励|恭喜获得|获得奖励", new(460, 52, 360, 136)) is not null &&
            YellowTap(Find("确定|领取", new(580, 606, 143, 82))))
        {
            if (kind == "战场") chestCount++;
            if (kind == "参与") participationClaimed = true;
            if (kind == "结束") endClaimed = true;
            pendingChest = null;
            status($"家族战 · 已确认领取{kind}箱子。");
            return true;
        }
        if (groupInProgress && Find("挑战结束", new(495, 57, 302, 100)) is not null &&
            Find("本局贡献", new(512, 233, 255, 91)) is not null &&
            Find("点击任意位置继续", new(500, 605, 283, 91)) is not null)
        {
            if (!tap(new(640, 642), 800)) return false;
            return true;
        }
        if (groupInProgress && Find("收集金币|切西瓜", new(523, 7, 233, 82)) is not null)
        {
            progressAt = now;
            return true;
        }
        if (Find("家族战大厅", new(58, 140, 155, 60)) is not null)
        {
            seenWar = true;
            progressAt = now;
            if (returning) return tap(new(65, 67), 650);
            if (playAndCollect && !endClaimed && pendingChest is null &&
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
            progressAt = now;
            if (playAndCollect && YellowTap(Find("加入战斗", Footer), 950))
            {
                groupInProgress = true;
                status("家族战 · 已点击团队战参战入口，等待游戏确认。");
                return true;
            }
            if (Find("再次挑战", Footer) is not null ||
                Find("等待参战玩家提交成绩|距离结算时间|本场已结束", new(133, 640, 904, 80)) is not null)
            {
                if (Find("再次挑战", Footer) is not null)
                {
                    if (!teamJoined) status("家族战 · 已确认团队战成绩提交。");
                    teamJoined = true;
                }
                groupInProgress = false;
                nextGroup = now + Qpc.Milliseconds(280_000);
                return tap(new(53, 48), 500);
            }
            return true;
        }
        if (!inList && autoFill)
        {
            var lockClock = Find("距离人选锁定还有", new(425, 159, 217, 62));
            if (lockClock is not null)
            {
                seenWar = true;
                watchingRoom = true;
                progressAt = now;
                if (Find("终极头目战|王牌对战", new(510, 99, 247, 55)) is not null) expectedSlots = 1;
                else if (Find("先锋战|副将战|主将战", new(510, 99, 247, 55)) is not null) expectedSlots = 3;
                var timer = Find(@"(?:[0-9]{1,2}(?:分钟?|[:：]))?[0-9]{1,2}秒", new(654, 160, 172, 54));
                var vacancy = OcrLabels.Find(words, "点击加入", new(68, 232, 493, 370))
                    .Where(hit => OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds))
                    .Where(hit =>
                    {
                        var p = rgba.At<Vec4b>(hit.Center.Y + 16, hit.Center.X);
                        return p.Item2 - p.Item0 > 30 && p.Item2 - p.Item1 > 18;
                    }).ToArray();
                if (now - observedAt < Qpc.Milliseconds(850) && timer is { } reading && FamilyWarSchedule.CanFill(autoFill,
                        FamilyWarSchedule.ReadCountdown(reading.Text),
                        expectedSlots > 0 && vacancy.Length == expectedSlots, fillSent) &&
                    tap(vacancy[0].Center, 430))
                {
                    fillSent = true;
                    status("家族战 · 最后 5 秒检测到我方无人，已点击空位，等待游戏确认。");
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

        if (playAndCollect && pendingChest is null)
        {
            if (!participationClaimed &&
                (Find("奖励可领取", new(176, 547, 147, 52)) is not null ||
                WeekendVision.Share(rgba, new(153, 604, 90, 79), static p => p.Item0 > 185 &&
                    p.Item1 < 85 && p.Item2 < 85, step: 2) >= .022) && tap(new(193, 643), 400))
            {
                pendingChest = "参与";
                submittedAt = now;
                return true;
            }
            if (!endClaimed && YellowTap(Find("领取(?:家族战|族战)(?:结束|结算)?奖励", new(130, 100, 1000, 565))))
            {
                pendingChest = "结束";
                submittedAt = now;
                return true;
            }
        }

        if (Find("领取倒计时", new(429, 614, 191, 65)) is not null &&
            Find("累计积分|本场战斗的积分", new(282, 2, 717, 64)) is not null)
        {
            settled = true;
            if (!playAndCollect) return Finish();
            if (!endClaimed && pendingChest is null &&
                YellowTap(Find("家族战奖励", new(590, 430, 212, 88))))
            {
                pendingChest = "结束";
                submittedAt = now;
                return true;
            }
            if (Find("奖励已领取", new(485, 428, 318, 91)) is not null) endClaimed = true;
        }

        if (settled && endClaimed && pendingChest is null &&
            Find("终极头目战", new(505, 225, 268, 230)) is { } last &&
            Find("查看战报", new(520, last.Center.Y + 123, 237, Math.Min(201, 704 - last.Center.Y - 123))) is not null)
            return Finish();

        if (autoFill && now >= nextRoom)
        {
            foreach (var phase in OcrLabels.Find(words, "准备阶段", new(417, 21, 166, 468)))
            {
                int y = phase.Center.Y;
                if (!OcrLabels.SameGlyphs(evidence, bgra, phase.Bounds, dark: true)) continue;
                var format = Find("([13])[VvＶ]\\1", new(528, y + 30, 240, 104));
                if (format is null) continue;
                bool single = format.Value.Text[0] == '1';
                if (!tap(war.PreparationEntry(y, single), 400)) continue;
                watchingRoom = true;
                expectedSlots = single ? 1 : 3;
                fillSent = false;
                status("家族战 · 正在检查空战场的人选锁定倒计时。");
                return true;
            }
        }
        if (pendingChest is not null) return true;

        var upHint = Find("上方有战场正在进行", new(805, 10, 320, 110));
        var downHint = Find("下方有战场正在进行", new(795, 585, 340, 130));
        if (settled) down = true;
        else if (upHint is not null) down = false;
        else if (downHint is not null) down = true;
        else if (scrolls > 0 && scrolls % 5 == 0) down = !down;
        if (touch.Swipe(frame, new(989, down ? 607 : 260), new(989, down ? 260 : 607), durationMs: 250))
        {
            scrolls++;
            nextTap = now + Qpc.Milliseconds(500);
            return true;
        }
        return false;

        bool Finish()
        {
            if (!tap(new(65, 53), 650)) return false;
            CompletionStatus = playAndCollect
                ? $"家族战已结束，团队战{(teamJoined ? "已确认参与" : "本轮未确认")}，战场箱子本轮领取 {chestCount} 个，参与箱子{(participationClaimed ? "已领取" : "本轮未确认")}，结束箱子{(endClaimed ? "已领取" : "本轮未确认")}。"
                : "本场家族战补位监控已结束。";
            returning = true;
            return true;
        }

    }

    public void Dispose()
    {
        navigation.Dispose();
        war.Dispose();
        evidence.Dispose();
        bgra.Dispose();
        rgba.Dispose();
    }
}
