using System.Globalization;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class CreativeWorkshop(string assets, OcrQueue ocr, Action<string> status, DailyProgress? progress = null,
    Func<DateTimeOffset>? clock = null)
    : IActivityStatus, IDeferredActivityHandoff
{
    public static IActivityStatus Create(string assets, OcrQueue ocr, Action<string> status, DailyProgress? progress = null) =>
        new CreativeWorkshop(assets, ocr, status, progress);

    private const string Title = "创[意義]工坊";
    private const string EndedReason = "本期工坊挑战已结束，等待下期开放。";
    private const string Goal = "累计单人游玩10次本周挑战地图";
    internal const int AttemptLimit = 10;
    private readonly GameScreenReader navigation = new(assets, navigation: true, freeAttempts: true, workshop: true);
    private readonly WorkshopCourse course = new();
    private readonly Mat rgba = new(), bgra = new(), evidence = new(), endedGray = new(), endedScores = new();
    private readonly Mat? endedLabel = ReadEndedLabel(assets);
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private FrameStamp? request;
    private long generation, progressAt, nextTap, nextRead, roundAt;
    private int hallSwipes, taskSwipes, lastCount = -1, attempts;
    private DateOnly? attemptWeek;
    private Task<bool>? startingRound;
    private ScreenPoint? freeRelay;
    private int? lastGap;
    private long nextJump, nextCourseRead;
    private bool relaySent;
    private bool needProgress = true, claiming, returning, challengeEnded;

    private readonly ActivityHandoff handoff = new();
    public bool IsExtra => false;
    public bool Parked => handoff.Parked;
    public void RequestHandoff(bool requested) => handoff.Requested = requested;
    public void Resume()
    {
        handoff.Reset();
        returning = challengeEnded;
        hallSwipes = taskSwipes = 0;
    }

    public Task Completion => completion.Task;
    public CaptureContext CaptureMode => roundAt != 0 ? CaptureContext.Combat : CaptureContext.Work;
    public int CaptureRate => CaptureMode == CaptureContext.Combat ? FrameLoop.FullRate : FrameLoop.MenuRate;
    public string CompletionStatus { get; private set; } = "创意工坊单人游玩 10/10 奖励已确认。";
    public static bool IsOpen(DateTimeOffset now)
    {
        var local = now.ToOffset(TimeSpan.FromHours(8));
        return local.DayOfWeek == DayOfWeek.Sunday || local.DayOfWeek == DayOfWeek.Saturday && local.Hour >= 9;
    }

    internal static DateOnly ChallengeWeek(DateTimeOffset now)
    {
        var day = DailyProgress.GameDay(now);
        int sinceRefresh = ((int)day.DayOfWeek - (int)DayOfWeek.Thursday + 7) % 7;
        // Thursday refreshes the tasks. Existing progress files identify each cycle by its Saturday.
        return day.AddDays(2 - sinceRefresh);
    }

    public static DateTimeOffset NextWeek(DateTimeOffset now)
    {
        var local = now.ToOffset(TimeSpan.FromHours(8));
        int days = ((int)DayOfWeek.Saturday - (int)local.DayOfWeek + 7) % 7;
        var open = new DateTimeOffset(local.Date.AddDays(days).AddHours(9), local.Offset);
        return open > now ? open : open.AddDays(7);
    }

    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels) => GameScreenReader.CopyUpright(pixels, rgba);

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        if (Completion.IsCompleted || Parked) return;
        long now = Qpc.Now;
        if (generation != frame.Generation)
        {
            generation = frame.Generation;
            request = null;
            nextTap = nextRead = 0;
            progressAt = now;
        }
        if (startingRound is { } started)
        {
            if (!started.IsCompleted) return;
            startingRound = null;
            if (started.IsCompletedSuccessfully && started.Result)
                attempts = progress?.ConfirmWorkshopAttempt(attemptWeek!.Value, lastCount) ?? Math.Max(attempts, lastCount) + 1;
            else roundAt = 0;
        }
        var wall = clock?.Invoke() ?? DateTimeOffset.UtcNow;
        if (!handoff.Returning && !IsOpen(wall) && (roundAt == 0 || navigation.ReadWorkshop(rgba) != WorkshopPanel.None))
        {
            CompletionStatus = "创意工坊挑战未开放，等到周六 09:00 再检查。";
            completion.TrySetResult();
            return;
        }
        if (roundAt != 0 && WorkshopCourse.RelayVisible(rgba))
        {
            request = null;
            if (!relaySent)
            {
                var candidate = course.FreeRelay(rgba);
                if (candidate is not null && candidate == freeRelay && Tap(candidate, 350))
                {
                    relaySent = true;
                    status("创意工坊已选择免费接力，不消耗勾玉。");
                }
                freeRelay = candidate;
            }
            if (now - roundAt <= Qpc.Milliseconds(360_000)) return;
        }
        freeRelay = null;
        if (now < nextTap) return;
        if (roundAt == 0 && now - progressAt > Qpc.Milliseconds(45_000) ||
            roundAt != 0 && now - roundAt > Qpc.Milliseconds(360_000))
            throw new TimeoutException("未确认创意工坊周任务或挑战结算，保留已计入的次数。");

        if (roundAt != 0 && course.HasCourseControls(rgba))
        {
            relaySent = false;
            request = null;
            if (now >= nextCourseRead)
            {
                nextCourseRead = now + Qpc.Milliseconds(55);
                int? gap = course.Gap(rgba);
                if (now >= nextJump && gap is { } edge && lastGap is { } previous && Math.Abs(edge - previous) <= 75 &&
                    new GameScreen(frame, GameScene.Battle).TapAt(new(1095, 626), touch, finger: 2, holdMs: 62))
                    nextJump = now + Qpc.Milliseconds(380);
                lastGap = gap;
            }
            return;
        }
        lastGap = null;

        var panel = navigation.ReadWorkshop(rgba);
        if (!challengeEnded && roundAt == 0 && !claiming && panel == WorkshopPanel.Challenges &&
            endedLabel is { } badge && HasEndedBadges(rgba, badge, endedGray, endedScores))
        {
            challengeEnded = returning = true;
            status(EndedReason);
        }
        if (panel != WorkshopPanel.None && roundAt == 0 && !claiming && !returning && handoff.TryBegin())
            returning = true;
        Rect? progressRow = null;
        if (panel == WorkshopPanel.Tasks)
        {
            if (returning) { Tap(new(1146, 78)); return; }
            if (navigation.Match("workshop/ten-games") is { } goal)
            {
                progressRow = new Rect(858, goal.Y - 38, 262, 75);
                if (navigation.Match("workshop/claimed", progressRow) is not null)
                {
                    request = null;
                    ApplyProgress((10, null, true));
                    return;
                }
            }
        }
        else if (panel != WorkshopPanel.None)
        {
            request = null;
            if (panel == WorkshopPanel.Details && navigation.Match("workshop/solo") is { } solo)
                OpenSolo(solo);
            else if (returning) Tap(new(57, 45));
            else if (panel == WorkshopPanel.Hub) Tap(new(170, 451));
            else if (panel == WorkshopPanel.Challenges)
            {
                if (needProgress && navigation.Match("workshop/task-icon") is { } tasks && Tap(tasks))
                    taskSwipes = 0;
                else if (!needProgress) Tap(navigation.Match("workshop/challenge"));
            }
            return;
        }
        else if (navigation.ReadLoginHome(rgba, allowDailyVariant: true))
        {
            request = null;
            if (returning) FinishAtHome();
            else if (navigation.Match("workshop/home-entry") is { } shortcut) Tap(new(shortcut.X, shortcut.Y - 24));
            else Tap(new GameScreen(frame, GameScene.Home).Find(GameControl.OpenGatheringHall));
            return;
        }
        else if (navigation.ReadHall(rgba))
        {
            ScreenPoint? target = returning ? new(77, 53) :
                navigation.Match("workshop/hall-card") is { } card ? new(card.X, 390) : null;
            if (target is not null)
            {
                request = null;
                Tap(target);
                return;
            }
        }

        Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        string region = progressRow.HasValue ? "workshop-progress" : "creative-workshop";
        var result = ocr.TakeConfirmed(frame, item => item.Frame == request && item.Region == region);
        if (result is not null)
        {
            request = null;
            if (result.Error is { } error) throw new InvalidOperationException("读取创意工坊失败。", error);
            if (progressRow is { } row)
            {
                if (ReadProgressRow(result.Words, evidence, bgra, row) is { } progressValue && ApplyProgress(progressValue))
                    return;
            }
            else if (Act(result.Words)) return;
        }
        if (request is { } sent && ocr.RequestExpired(sent, now, 1400)) request = null;
        if (request is null && now >= nextRead)
        {
            bgra.CopyTo(evidence);
            if (progressRow is { } row) ocr.Submit(frame, region, bgra, row);
            else ocr.Submit(frame, region, bgra);
            request = frame;
            nextRead = now + Qpc.Milliseconds(roundAt == 0 ? 300 : 1500);
        }

        bool Act(OcrQueue.Word[] words)
        {
            OcrLabels.Hit? Find(string pattern, Rect area) => FindStable(words, evidence, bgra, pattern, area);
            if (Find("同意", new(680, 482, 278, 98)) is not null &&
                Tap(Find("^拒绝$", new(330, 482, 290, 98))?.Center)) return true;
            if (claiming && Find("恭喜获得", new(435, 50, 407, 145)) is not null &&
                Tap(Find("^确定$", new(502, 586, 280, 122))?.Center))
            {
                returning = true;
                claiming = false;
                return true;
            }

            if ((Find("挑战榜排名", new(744, 328, 357, 63)) is not null ||
                 Find("[挑桃]战完成|[挑桃]战失败", new(712, 85, 410, 132)) is not null) &&
                Find("再来一局", new(961, 525, 254, 104)) is not null &&
                Tap(Find("^返回$", new(655, 525, 230, 104))?.Center, 1600))
            {
                roundAt = 0;
                needProgress = true;
                return true;
            }

            if (Find("每周任务", new(510, 70, 300, 52)) is not null &&
                Find("每周六.{0,8}任务开放挑战", new(468, 585, 371, 61)) is not null)
            {
                if (returning) return Tap(new(1146, 78));
                if (ReadProgress(words, evidence, bgra) is { } row)
                    return ApplyProgress(row);
                if (taskSwipes < 3 && touch.Swipe(frame, new(760, 548), new(760, 311), durationMs: 430))
                {
                    taskSwipes++;
                    nextTap = progressAt = now + Qpc.Milliseconds(1150);
                    return true;
                }
                return false;
            }

            if (Find(Title, new(96, 5, 272, 88)) is not null)
            {
                if (Find("优惠券", new(112, 602, 138, 83)) is not null &&
                    Find("积分商城", new(235, 602, 152, 83)) is not null)
                    return Tap(new(490, 50), 350);
                if (Find("下一页", new(960, 546, 240, 100)) is not null)
                    return Tap(new(1078, 595));
                if (Find("地图分享", new(520, 125, 395, 70)) is not null &&
                    Find("上一页", new(658, 546, 211, 100)) is not null)
                    return Tap(new(920, 673));
                if (Find("地图通关率", new(1025, 408, 226, 62)) is not null &&
                    Find("单人挑战", new(1070, 645, 198, 74)) is { } solo)
                    return OpenSolo(solo.Center);
                if (returning) return Tap(new(57, 45));
                if (Find("挑战风云榜|本周挑战倒计时", new(248, 105, 1020, 165)) is not null)
                {
                    if (needProgress)
                    {
                        if (Find("任务", new(1026, 56, 79, 40)) is null || !Tap(new(1067, 45))) return false;
                        taskSwipes = 0;
                        return true;
                    }
                    return Tap(Find("^挑战$", new(338, 637, 151, 44))?.Center);
                }
                // The floating rewards shortcut can overlap the left side of this tab.
                return Find("工坊挑战", new(25, 405, 196, 99)) is not null && Tap(new(170, 451));
            }

            if (navigation.ReadHall(rgba) || Find("集会所", new(118, 0, 235, 103)) is not null)
            {
                if (returning) return Tap(new(77, 53));
                if (Find(Title, new(225, 117, 1015, 122)) is { } card)
                    return Tap(new(card.Center.X, 390));
                if (hallSwipes >= 3) return false;
                if (!new GameScreen(frame, GameScene.Hall).BrowseHall(touch, moveLeft: true)) return false;
                hallSwipes++;
                nextTap = progressAt = now + Qpc.Milliseconds(1600);
                return true;
            }
            if (navigation.ReadLoginHome(rgba) || WeekendRotation.IsHome(words, evidence, bgra))
            {
                if (returning) { FinishAtHome(); return true; }
                if (Find("工坊挑战", new(95, 155, 175, 419)) is { } shortcut)
                    return Tap(new(shortcut.Center.X, shortcut.Center.Y - 24));
                return Tap(new GameScreen(frame, GameScene.Home).Find(GameControl.OpenGatheringHall));
            }
            return false;
        }

        void FinishAtHome()
        {
            if (challengeEnded)
                completion.TrySetException(new ActivityDeferredTodayException(EndedReason));
            else if (!handoff.ConfirmHome())
                completion.TrySetResult();
        }

        bool ApplyProgress((int? Count, ScreenPoint? Claim, bool Claimed) row)
        {
            if (row.Claimed)
            {
                returning = true;
                return Tap(new(1146, 78));
            }
            if (row.Claim is { } claim)
            {
                if (!Tap(claim)) return false;
                claiming = true;
                status("创意工坊单人游玩已达 10/10，正在领取该项周任务奖励。");
                return true;
            }
            if (row.Count is not { } count || count == AttemptLimit) return false;
            var week = ChallengeWeek(wall);
            if (attemptWeek != week)
            {
                attemptWeek = week;
                attempts = progress?.ReadWorkshopAttempts(week) ?? 0;
            }
            if (count != lastCount) status($"创意工坊单人游玩 {count}/10。");
            lastCount = count;
            needProgress = false;
            if (attempts >= AttemptLimit)
            {
                CompletionStatus = $"本周工坊地图已尝试 {AttemptLimit} 次，游戏计入 {count}/10，停止重打，等下周轮换。";
                returning = true;
            }
            return Tap(new(1146, 78));
        }

        bool OpenSolo(ScreenPoint solo)
        {
            if (needProgress || returning) return Tap(new(660, 600));
            if (roundAt != 0 && now - roundAt < Qpc.Milliseconds(10_000)) return true;
            if (!IsOpen(wall) || attempts >= AttemptLimit || attemptWeek != ChallengeWeek(wall))
            {
                needProgress = true;
                roundAt = 0;
                return Tap(new(660, 600));
            }
            var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!Tap(solo, 2200, receipt)) return false;
            startingRound = receipt.Task;
            roundAt = now;
            relaySent = false;
            return true;
        }

        bool Tap(ScreenPoint? target, int wait = 850, TaskCompletionSource<bool>? pressed = null)
        {
            if (target is not { } point ||
                !new GameScreen(frame, GameScene.Unknown).TapAt(point, touch, holdMs: 70, pressed: pressed)) return false;
            progressAt = now;
            nextTap = now + Qpc.Milliseconds(wait);
            return true;
        }
    }

    private static Mat? ReadEndedLabel(string assets)
    {
        var path = Path.Combine(assets, "workshop", "challenge-ended.png");
        if (!File.Exists(path)) return null;
        var label = Cv2.ImRead(path, ImreadModes.Grayscale);
        if (!label.Empty() && label.Width <= 72 && label.Height <= 29) return label;
        label.Dispose();
        return null;
    }

    // Identical disabled badges on the independent map cards distinguish an ended
    // rotation from a slow-loading or animating challenge header.
    internal static bool HasEndedBadges(Mat upright, Mat label, Mat gray, Mat scores)
    {
        int confirmed = 0;
        for (int card = 0; card < 3; card++)
        {
            using var crop = new Mat(upright, new Rect(375 + card * 338, 643, 78, 33));
            Cv2.CvtColor(crop, gray, ColorConversionCodes.RGBA2GRAY);
            Cv2.MatchTemplate(gray, label, scores, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(scores, out _, out double peak);
            if (peak >= .96 && ++confirmed == 2) return true;
        }
        return false;
    }

    internal static (int? Count, ScreenPoint? Claim, bool Claimed)? ReadProgress(OcrQueue.Word[] words, Mat evidence, Mat current)
    {
        if (FindStable(words, evidence, current, Goal, new(331, 148, 478, 437)) is not { } label) return null;
        return ReadProgressRow(words, evidence, current, new(858, label.Center.Y - 38, 262, 75));
    }

    private static (int? Count, ScreenPoint? Claim, bool Claimed)? ReadProgressRow(
        OcrQueue.Word[] words, Mat evidence, Mat current, Rect row)
    {
        if (FindStable(words, evidence, current, "^已领取$", row) is not null) return (10, null, true);
        if (FindStable(words, evidence, current, "^领取$", row) is { } claim) return (10, claim.Center, false);
        if (FindStable(words, evidence, current, @"^(10|[0-9])/10$", row) is not { } count) return null;
        return (int.Parse(count.Text.Split('/')[0], CultureInfo.InvariantCulture), null, false);
    }

    private static OcrLabels.Hit? FindStable(OcrQueue.Word[] words, Mat evidence, Mat current, string pattern, Rect area)
    {
        foreach (var hit in OcrLabels.Find(words, pattern, area))
            if (OcrLabels.SameGlyphs(evidence, current, hit.Bounds) ||
                OcrLabels.SameGlyphs(evidence, current, hit.Bounds, dark: true))
                return hit;
        return null;
    }

    public void Dispose()
    {
        navigation.Dispose();
        course.Dispose();
        rgba.Dispose();
        bgra.Dispose();
        evidence.Dispose();
        endedLabel?.Dispose();
        endedGray.Dispose();
        endedScores.Dispose();
    }
}
