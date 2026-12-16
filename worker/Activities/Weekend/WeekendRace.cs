using System.Collections.Immutable;
using System.Text.RegularExpressions;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class WeekendRace(string assets, OcrQueue ocr, WeekendModel model, string activity, string mode,
    WeekendMatchProgress? progress = null, Action? matchFinished = null, bool ownsModel = false)
    : IActivity, IActivityCheckpoint
{
    public static IActivity Create(string assets, OcrQueue ocr, WeekendModel model, string activity, string mode,
        WeekendMatchProgress? progress = null, Action? matchFinished = null, bool ownsModel = false) =>
        new WeekendRace(assets, ocr, model, activity, mode, progress, matchFinished, ownsModel);

    private readonly WeekendVision vision = new(assets, model);
    private readonly GameScreenReader reader = new(assets, navigation: true, freeAttempts: true, reverseBounty: true);
    private readonly BattleNinjutsuReader skillReader = new(assets);
    private readonly BattleKernel combat = new(assets, NinjutsuMode.Race, requireBossBar: false);
    private BattleNinjutsu Ninjutsu => combat.Ninjutsu;
    private readonly RaceAvoidance avoidance = new(cameraTerrain:
        IsScoredSkate(activity, mode, Environment.GetCommandLineArgs()) ||
        activity == "samescreen" && (mode == "review" || mode == "unlimited" &&
        Environment.GetCommandLineArgs().Contains("--weekend-wall-review")) &&
        Environment.GetCommandLineArgs().Contains("--weekend-wall-terrain"));
    private readonly WeekendMatchProgress matches = progress ?? new();
    private readonly RaceTripleSkate triple = new();
    private readonly bool trialTripleSkate = activity == "samescreen" && mode == "unlimited" &&
        Environment.GetCommandLineArgs().Contains("--weekend-wall-review") &&
        Environment.GetCommandLineArgs().Contains("--weekend-triple-skate");
    private readonly Mat rgba = new();
    private readonly Mat bgra = new();
    private readonly Mat evidence = new();
    private readonly Mat quotaLabel = new();
    private static readonly Rect RaceQuota = new(995, 638, 275, 80);
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly int? target = int.TryParse(mode, out int goal) ? goal : null;
    // The flag also supports older Worker hosts whose mode validation predates review.
    private readonly bool reviewOne = activity == "samescreen" &&
        (mode == "review" || mode == "4" && Environment.GetCommandLineArgs().Contains("--weekend-review"));
    private readonly bool wallReview = activity == "samescreen" && mode == "unlimited" &&
        Environment.GetCommandLineArgs().Contains("--weekend-wall-review");
    private readonly bool continuousWallReview = activity == "samescreen" && mode == "unlimited" &&
        Environment.GetCommandLineArgs().Contains("--weekend-wall-review") &&
        Environment.GetCommandLineArgs().Contains("--weekend-wall-continuous");
    private readonly bool scoredSkate = IsScoredSkate(activity, mode, Environment.GetCommandLineArgs());
    private readonly bool trialCameraTerrain = IsScoredSkate(activity, mode, Environment.GetCommandLineArgs()) || activity == "samescreen" &&
        (mode == "review" || mode == "unlimited" && Environment.GetCommandLineArgs().Contains("--weekend-wall-review")) &&
        Environment.GetCommandLineArgs().Contains("--weekend-wall-terrain");
    private readonly bool trialWallTwoTap = IsScoredSkate(activity, mode, Environment.GetCommandLineArgs()) || activity == "samescreen" &&
        (mode == "review" || mode == "unlimited" && Environment.GetCommandLineArgs().Contains("--weekend-wall-review")) &&
        Environment.GetCommandLineArgs().Contains("--weekend-wall-two-tap");
    private readonly bool trialFreshFrames = IsScoredSkate(activity, mode, Environment.GetCommandLineArgs()) || activity == "samescreen" &&
        (mode == "review" || mode == "unlimited" && Environment.GetCommandLineArgs().Contains("--weekend-wall-review")) &&
        Environment.GetCommandLineArgs().Contains("--weekend-wall-fresh");
    private readonly bool trialNoScheduledDrop = activity == "samescreen" && mode == "unlimited" &&
        Environment.GetCommandLineArgs().Contains("--weekend-wall-review") &&
        Environment.GetCommandLineArgs().Contains("--weekend-wall-no-drop");
    private readonly bool trialOpening = IsScoredSkate(activity, mode, Environment.GetCommandLineArgs()) || activity == "samescreen" &&
        (mode == "review" || Environment.GetCommandLineArgs().Any(argument =>
            argument is "--weekend-review" or "--weekend-sprint-test"));
    private readonly string openingAssets = ResolveOpeningAssets(assets, activity, mode, Environment.GetCommandLineArgs());
    private readonly string label = activity == "samescreen" ? "同屏竞速" : "多人竞速";
    private WeekendScreen screen;
    private WeekendPhase previous;
    private GameScreen common;
    private DateOnly day;
    private FrameStamp? request;
    private long generation;
    private long nextTap;
    private long queueRequestedAt;
    private long loadSeenAt;
    private long admissionSeenAt;
    private bool admissionVisible;
    private int queueRetries;
    private int reviewSettlements;
    private long lastKnown;
    private long rankingSince;
    private long airUntil;
    private long nextPitReportAt;
    private long nextWallReportAt;
    private long duplicateSince;
    private bool duplicateRaceFrame;
    private long lastSkills;
    private int hallSwipes;
    private bool checkedTasks;
    private bool armed;
    private bool observedRace;
    private bool liveControlsSeen;
    private bool recovering;
    private bool leaving;
    private bool yielding;
    private bool quotaExhausted;
    private DateOnly? dailyClaimed;
    private RaceOpeningCue? opening;
    private bool openingUnavailable;
    private readonly RaceOpeningBurst openingBurst = new();
    private bool openingLabel;
    private long crossingStarted;
    private long crossingUntil;

    public Task Completion => completion.Task;
    public CaptureContext CaptureMode => trialOpening && openingBurst.Active(Qpc.Now)
        ? CaptureContext.Responsive
        : screen.Phase is WeekendPhase.Ready or WeekendPhase.Race or WeekendPhase.Relay or WeekendPhase.Respawn
            ? CaptureContext.Combat : CaptureContext.Work;
    public static bool IsOpen(DateTimeOffset utc) => utc.UtcDateTime.AddHours(8).Hour is >= 9 and < 23;
    public bool IsExtra => mode != "daily" && dailyClaimed == DailyProgress.GameDay(DateTimeOffset.UtcNow);
    public bool CanYield => !leaving && !armed && checkedTasks && screen.Phase == WeekendPhase.Lobby;
    public bool Parked { get; private set; }

    public void ReturnToHome() => yielding = leaving = true;
    public void Resume()
    {
        Parked = leaving = yielding = false;
        // Time spent parked for another activity is not time spent entering this lobby.
        lastKnown = Qpc.Now;
    }

    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        duplicateRaceFrame = trialFreshFrames && !openingBurst.Active(frame.CapturedAt) && (screen.Phase is WeekendPhase.Race or WeekendPhase.Respawn) &&
            screen.Frame.Generation == frame.Generation && IsSameCapture(pixels, rgba);
        if (duplicateRaceFrame)
        {
            if (duplicateSince == 0) duplicateSince = screen.Frame.CapturedAt;
            return;
        }
        if (duplicateSince != 0 && frame.CapturedAt - duplicateSince >= Qpc.Milliseconds(240))
        {
            avoidance.ForgetTerrainContinuity();
            ProtocolOutput.Publish("status", $"同屏竞速复盘：连续重复画面后恢复（{System.Diagnostics.Stopwatch.GetElapsedTime(duplicateSince, frame.CapturedAt).TotalMilliseconds:F0}ms）。");
        }
        duplicateSince = 0;
        GameScreenReader.CopyUpright(pixels, rgba);
        screen = vision.Read(frame, rgba);
        openingLabel = false;
        admissionVisible = activity == "samescreen" && armed && !observedRace &&
            WeekendVision.HasRaceAdmission(rgba);
        if (admissionVisible) admissionSeenAt = frame.CapturedAt;
        if (activity == "samescreen" && screen.Phase == WeekendPhase.Unknown && !observedRace &&
            loadSeenAt == 0 && WeekendVision.IsRaceLoadingGrid(rgba))
        {
            loadSeenAt = frame.CapturedAt;
            armed = true;
            ProtocolOutput.Publish("status", "同屏竞速：已识别选手加载页，等待开赛。");
        }
        if (trialOpening && armed && (queueRequestedAt > 0 || loadSeenAt > 0) &&
            !openingBurst.Started && RaceOpeningBurst.Allows(screen.Phase, liveControlsSeen))
        {
            if (opening is null && !openingUnavailable)
            {
                opening = RaceOpeningCue.TryLoad(openingAssets);
                openingUnavailable = opening is null;
            }
            openingLabel = opening?.HasLaunchLabel(rgba) == true;
        }
        common = screen.Phase is WeekendPhase.Unknown or WeekendPhase.Hall
            ? reader.ReadUpright(frame, rgba) : new(frame, GameScene.Unknown);
    }

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        if (Completion.IsCompleted || duplicateRaceFrame)
            return;
        long now = Qpc.Now;
        DateTimeOffset wall = DateTimeOffset.UtcNow;
        DateOnly today = DailyProgress.GameDay(wall);
        if (day != today)
        {
            day = today;
            if (reviewOne && lastKnown == 0)
                ProtocolOutput.Publish("status", "同屏竞速：仅一局，结算返回大厅即停。");
            matches.ResetForDay(today);
            checkedTasks = false;
        }
        if (generation != frame.Generation)
        {
            generation = frame.Generation;
            Ninjutsu.Reset();
            combat.ResetWeapons(frame, touch);
            request = null;
            if (lastKnown == 0)
                lastKnown = now;
        }
        if (admissionVisible)
        {
            lastKnown = now;
            return;
        }
        if (openingLabel && armed && openingBurst.Start(frame.CapturedAt))
            ProtocolOutput.Publish("status", "同屏竞速：识别到超级加速，开始连续点击约 5 秒。");
        // Respawn can be visible for only one recognized frame. Latch it before
        // the scene-change return, otherwise that entire event is lost.
        if (trialCameraTerrain && ShouldLatchRespawn(screen.Phase, armed, observedRace))
        {
            if (!recovering)
            {
                avoidance.ForgetTerrainContinuity();
                ProtocolOutput.Publish("status", "同屏竞速：操作键消失，等待疑似复活后恢复。");
            }
            recovering = true;
            combat.Movement.Stop(frame, touch);
        }
        if (previous != screen.Phase)
        {
            if (screen.Phase is WeekendPhase.Relay or WeekendPhase.Respawn or WeekendPhase.Lobby)
                Ninjutsu.Reset();
            combat.ResetWeapons(frame, touch);
            lastSkills = 0;
            previous = screen.Phase;
            rankingSince = screen.Phase == WeekendPhase.Ranking ? now : 0;
            if (screen.Phase == WeekendPhase.Lobby)
                hallSwipes = 0;
            // A generation change cancels queued touch plans; clear their local deadlines too.
            combat.Movement.Stop(frame, touch);
            if (trialTripleSkate) triple.Reset(frame, touch);
            crossingStarted = crossingUntil = airUntil = 0;
            touch.ChangeScene(frame);
            return;
        }
        if (openingBurst.CanTap(screen.Phase, liveControlsSeen, frame.CapturedAt, now) &&
            screen.Tap(new(1055, 380), touch, finger: 0, holdMs: 40))
            openingBurst.Tapped(now);
        if (openingBurst.Active(now) && !liveControlsSeen &&
            screen.Phase is WeekendPhase.Unknown or WeekendPhase.Ready or WeekendPhase.Respawn)
            return;
        if (screen.Phase == WeekendPhase.Race && (armed || screen.ControlsVisible))
        {
            armed = true;
            liveControlsSeen |= screen.ControlsVisible;
            observedRace |= liveControlsSeen;
            lastKnown = now;
            if (!screen.ControlsVisible && !screen.Obscured)
                return;
            if (trialCameraTerrain && recovering && !CanResumeAfterRespawn(screen))
                return;
            if (trialTripleSkate)
            {
                if (recovering) recovering = false;
                avoidance.Dodge(rgba, screen.Scores.Peaks, frame.CapturedAt, vision.UprightGray);
                bool possibleGap = avoidance.RaceGapAhead;
                bool landing = !screen.Obscured && (screen.GroundSlideVisible && !possibleGap ||
                    avoidance.HasSkateLanding(vision.UprightGray));
                var action = triple.Update(frame, touch, now, possibleGap, landing);
                if (action == RaceTripleSkate.Action.SlideAfterGap)
                    ProtocolOutput.Publish("status", "同屏竞速三跳：确认落脚点，立即下滑接下一轮。");
                UseSkills();
                return;
            }
            bool respawnJump = recovering && !screen.Obscured;
            // Wait for both taps and the landing before evaluating the next obstacle.
            // A discarded dodge must not spend the next obstacle's cooldown.
            if (crossingUntil != 0 && (now >= crossingUntil ||
                now - crossingStarted >= Qpc.Milliseconds(320) && screen.GroundSlideVisible))
                crossingStarted = crossingUntil = 0;
            ScreenPoint? dodge = respawnJump ? new(1090, 630) : crossingUntil == 0
                ? avoidance.Dodge(rgba, screen.Scores.Peaks, frame.CapturedAt, vision.UprightGray) : null;
            if (dodge is { } point)
            {
                combat.Movement.Stop(frame, touch);
                // Gap crossing needs a second up/down edge. A held jump replaces
                // the skating pair but cannot trigger the airborne second jump.
                bool roofGap = !respawnJump && avoidance.LastDodge == "roof-gap";
                bool pit = !respawnJump && avoidance.LastDodge is "pit" or "roof-gap";
                bool tallRoof = !respawnJump && avoidance.LastDodge == "roof";
                bool wallHazard = !respawnJump && avoidance.LastDodge is "wall" or "roof";
                bool twoStage = pit || tallRoof || wallHazard && trialWallTwoTap;
                bool submitted = twoStage
                    ? touch.Submit(roofGap ? CreateCrossingJump(frame, point, Qpc.Now, 220) :
                        CreatePitJump(frame, point, Qpc.Now))
                    : screen.Tap(point, touch, finger: 3, holdMs: 100);
                if (submitted)
                {
                    recovering = false;
                    airUntil = now + Qpc.Milliseconds(420);
                    if (activity == "samescreen" && twoStage)
                    {
                        crossingStarted = now;
                        crossingUntil = now + Qpc.Milliseconds(700);
                    }
                    if (trialCameraTerrain && respawnJump)
                        ProtocolOutput.Publish("status", "同屏竞速：跳键重新出现，已提交恢复跳跃。");
                    if (wallReview && wallHazard && now >= nextWallReportAt)
                    {
                        nextWallReportAt = now + Qpc.Milliseconds(1000);
                        ProtocolOutput.Publish("status", tallRoof
                            ? "同屏竞速：识别到高屋顶前沿，提前两段跳。"
                            : trialWallTwoTap ? "同屏竞速复盘：命中墙体规则，已提交两段跳。"
                            : "同屏竞速复盘：命中墙体规则，已提交原动作。");
                    }
                    if (pit && now >= nextPitReportAt)
                    {
                        ProtocolOutput.Publish("status", roofGap
                            ? "同屏竞速：识别到屋檐间断口，延后第二跳。"
                            : "同屏竞速：识别到断面，已提交两段跳。");
                        nextPitReportAt = now + Qpc.Milliseconds(4000);
                    }
                }
            }
            else if (now >= airUntil && crossingUntil == 0)
            {
                // A terrain hint alone must not revoke the jump/slide cycle.
                // Only an actual dodge plan takes over above.
                combat.Movement.RaceSkate(frame, touch);
                // Compare the same jump cadence without the timed slide contact. In the air this
                // control changes to a down arrow, so the same contact can cut a gap jump short.
                // Leave the independent jump finger and explicit hazard actions untouched.
                if (trialNoScheduledDrop) touch.Revoke(frame, 1);
            }
            UseSkills();
            return;
        }
        combat.Movement.Stop(frame, touch);
        if (trialTripleSkate) triple.Reset(frame, touch);
        if (screen.Phase == WeekendPhase.Respawn)
        {
            if (armed && !trialCameraTerrain)
                recovering = activity == "samescreen" && observedRace;
            return;
        }
        if (armed && observedRace && screen.Phase is WeekendPhase.Finish or WeekendPhase.Result or
            WeekendPhase.Summary or WeekendPhase.Ranking or WeekendPhase.Lobby)
        {
            matches.Record();
            reviewSettlements++;
            queueRequestedAt = 0;
            loadSeenAt = admissionSeenAt = 0;
            queueRetries = 0;
            openingBurst.Reset();
            matchFinished?.Invoke();
            checkedTasks = armed = observedRace = liveControlsSeen = recovering = false;
            avoidance.Reset();
        }
        if (now < nextTap)
            return;
        if (EntryWaitExpired(lastKnown, loadSeenAt, now, armed))
        {
            completion.TrySetException(new InvalidOperationException($"未确认{label}页面或比赛结算。"));
            return;
        }
        if (screen.Phase is WeekendPhase.Unknown or WeekendPhase.Hall &&
            reader.DeclineTeamInvitation() is { } decline && Tap(decline))
            return;
        if (leaving)
        {
            if ((screen.Phase is WeekendPhase.Result or WeekendPhase.ResultProfile or WeekendPhase.Finish or
                WeekendPhase.Summary) && screen.ContinueAfterRace is { } settling)
                Tap(settling);
            else if (common.Is(GameScene.Home))
            {
                if (yielding)
                    Parked = true;
                else if (quotaExhausted)
                    completion.TrySetException(new ActivityDeferredTodayException("今日竞速积分场次已用完，剩余目标暂缓。"));
                else
                    completion.TrySetResult();
            }
            else if (screen.Phase == WeekendPhase.Hall || screen.Phase == WeekendPhase.Unknown && reader.IsHall())
                Tap(new(50, 45));
            else if (screen.Phase == WeekendPhase.Tasks)
                Tap(screen.CloseDailyTasks);
            else if (screen.Phase == WeekendPhase.Lobby)
                Tap(new(65, 45));
            return;
        }
        if (screen.ContinueAfterRace is { } proceed)
        {
            if (screen.Phase == WeekendPhase.Ranking && now - rankingSince >= Qpc.Milliseconds(60_000))
                Tap(new(45, 45), 1800);
            else
                Tap(proceed, screen.Phase == WeekendPhase.Ranking ? 1800 : 750);
            return;
        }
        switch (screen.Phase)
        {
            case WeekendPhase.Relay:
                if (armed && Tap(new(640, 702)))
                    recovering = false;
                return;
            case WeekendPhase.Reward:
                Tap(new(640, 644));
                return;
            case WeekendPhase.Tasks:
                if (screen.DailyClaimed)
                    dailyClaimed = day;
                if (screen.CanClaim)
                    Tap(screen.CollectDailyRewards);
                else if (screen.DailyClaimed && mode == "daily")
                    leaving = true;
                else if (Tap(screen.CloseDailyTasks))
                    checkedTasks = true;
                return;
            case WeekendPhase.Introduction:
                Tap(new(1065, 635));
                return;
            case WeekendPhase.Lobby:
                if (ShouldStopForReview(reviewOne || wallReview && !continuousWallReview, reviewSettlements))
                {
                    completion.TrySetResult(); // Stop at the verified lobby before any requeue.
                    return;
                }
                if (armed)
                {
                    bool visibleStart = screen.HasMatchButton;
                    if (observedRace || !visibleStart || !CanRetryQueue(queueRequestedAt, now, admissionSeenAt, loadSeenAt))
                        return;
                    if (queueRetries >= 2)
                    {
                        completion.TrySetException(new InvalidOperationException("已验证仍在竞速大厅，两次补发匹配未获游戏确认。"));
                        return;
                    }
                    queueRetries++;
                    armed = false;
                }
                if (!reviewOne && !wallReview && !scoredSkate && !checkedTasks)
                {
                    Tap(screen.OpenDailyTasks);
                    return;
                }
                if (IsExtra && matches.Completed >= target)
                {
                    leaving = true;
                    return;
                }
                if (!IsOpen(wall))
                {
                    ReturnToHome();
                    return;
                }
                bool startVisible = screen.HasMatchButton;
                if (!startVisible)
                    return;
                if (screen.CurrentLayout && !reviewOne && !wallReview && !scoredSkate)
                {
                    StartMatch();
                    return;
                }
                break;
            case WeekendPhase.Ready:
                if (Tap(new(640, 579), 1400))
                    armed = true;
                return;
            case WeekendPhase.Unknown when common.Is(GameScene.Home):
                Tap(new(864, 612));
                return;
            case WeekendPhase.Hall:
                break;
            case WeekendPhase.Unknown when reader.IsHall():
                break;
            default:
                return;
        }
        bool inLobby = screen.Phase == WeekendPhase.Lobby;
        var result = ocr.TakeConfirmed(frame, sender => request == sender.Frame);
        if (result is not null || request is { } sent && ocr.RequestExpired(sent, now, 1200))
            request = null;
        if (result?.Error is { } error)
        {
            completion.TrySetException(error);
            return;
        }
        if (result is not null || request is null)
        {
            if (inLobby)
            {
                using var crop = new Mat(rgba, RaceQuota);
                Cv2.CvtColor(crop, bgra, ColorConversionCodes.RGBA2BGRA);
            }
            else
                Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        }
        if (result is not null)
        {
            bool Unchanged(Rect bounds) => OcrLabels.SameGlyphs(evidence, bgra, bounds, 8) ||
                OcrLabels.SameGlyphs(evidence, bgra, bounds, 5, dark: true);
            if (screen.Phase == WeekendPhase.Lobby && result.Region == "weekend-quota")
            {
                var area = new Rect(0, 0, RaceQuota.Width * 3, RaceQuota.Height * 3);
                var remaining = OcrLabels.Find(result.Words, @"(?:剩余|积分场次[^0-9]{0,8})([0-9]{1,2})次", area);
                if (remaining.Length == 1)
                {
                    var number = Regex.Match(remaining[0].Text, "[0-9]{1,2}");
                    var digits = OcrLabels.Find(result.Words, @"(?<=剩余)[0-9]{1,2}(?=次)", area);
                    bool confirmed = StableQuotaGlyphs(evidence, bgra, QuotaBounds(remaining[0].Bounds)) ||
                        (digits.Length == 1 && digits[0].Text == number.Value &&
                         SameGreenDigits(evidence, bgra, QuotaBounds(digits[0].Bounds)));
                    if (number.Success && int.TryParse(number.Value, out int left) && confirmed)
                    {
                        if (wallReview)
                        {
                            if (left == 0) StartMatch();
                            else completion.TrySetException(new ActivityDeferredTodayException(
                                "卡墙复盘只允许非计分场，当前仍有计分机会。"));
                            return;
                        }
                        if (left == 0)
                            quotaExhausted = leaving = true;
                        else if (left <= 25 || activity != "samescreen")
                            StartMatch();
                        return;
                    }
                }
            }
            else if (reader.IsHall() || screen.Phase == WeekendPhase.Hall)
            {
                var title = OcrLabels.Find(result.Words, label, new(900, 100, 380, 130));
                if (title.Length == 1 && Unchanged(title[0].Bounds) &&
                    (screen.Scores.Has("entry") || screen.Scores.Has("entry-current")) && Tap(new(1130, 390)))
                    return;
                if (hallSwipes < 3 && touch.Swipe(frame, new(1150, 410), new(300, 410)))
                {
                    hallSwipes++;
                    nextTap = now + Qpc.Milliseconds(850);
                    return;
                }
                if (hallSwipes >= 3)
                {
                    completion.TrySetException(new ActivityDeferredTodayException($"集会所三次查找后未确认{label}入口，今日暂缓。"));
                    return;
                }
            }
        }
        if (request is null)
        {
            if (screen.Phase == WeekendPhase.Lobby)
            {
                bgra.CopyTo(evidence);
                Cv2.Resize(bgra, quotaLabel, default, 3, 3, InterpolationFlags.Linear);
                ocr.Submit(frame, "weekend-quota", quotaLabel);
            }
            else
            {
                bgra.CopyTo(evidence);
                ocr.Submit(frame, "weekend", bgra);
            }
            request = frame;
        }

        void StartMatch()
        {
            if (!Tap(screen.CurrentLayout ? new(990, 675) : new(1140, 677), 1400))
                return;
            armed = true;
            queueRequestedAt = now;
            loadSeenAt = admissionSeenAt = 0;
            openingBurst.Reset();
        }

        bool Tap(ScreenPoint point, int wait = 750)
        {
            if (!screen.Tap(point, touch))
                return false;
            nextTap = now + Qpc.Milliseconds(wait);
            lastKnown = now;
            return true;
        }

        void UseSkills()
        {
            // Outer buttons are weapons. Keep the three middle utility slots on
            // the existing cadence without replacing a submitted weapon touch.
            bool castWeapon = combat.TryWeapon(new(frame, GameScene.Battle), touch, rgba, innerY: null,
                hold: 25, suppressed: lastSkills != 0 && now - lastSkills < Qpc.Milliseconds(105));
            if (!castWeapon && frame.CapturedAt - combat.LastWeapon >= Qpc.Milliseconds(75) &&
                now - lastSkills >= Qpc.Milliseconds(600) &&
                Schedule([new(520, 630), new(635, 630), new(740, 630)], 4, 30))
                lastSkills = now;
            // Ninjutsu and two-stage obstacle jumps share touch finger 5. An update
            // on the next frame otherwise replaces the pending second jump.
            if (crossingUntil != 0)
                return;
            Ninjutsu.ObserveCharacter(rgba, frame.CapturedAt);
            var (ready, followUp) = skillReader.ReadButtons(rgba, onRope: false);
            if (followUp is null)
                ready ??= AbyssVision.FullFamilyGauge(rgba, Ninjutsu.LowerPrimary, includePortrait: false) ??
                    Ninjutsu.ReadLowerPepper(rgba) ?? (SpellReady(rgba) ? new(55, 60) : null);
            combat.UpdateNinjutsu(new(frame, GameScene.Battle), touch, ready, followUp, rgba);
        }

        bool Schedule(ScreenPoint[] points, int finger, int interval)
        {
            long expires = frame.CapturedAt + Qpc.Milliseconds(200);
            var steps = ImmutableArray.CreateBuilder<TouchStep>(points.Length);
            for (int i = 0; i < points.Length; i++)
            {
                long due = now + Qpc.Milliseconds(interval * i), release = due + Qpc.Milliseconds(25);
                if (release > expires)
                    break;
                var point = points[i];
                steps.Add(new(point.X, point.Y, due, due + Qpc.Milliseconds(10), release, i == 0, 15));
            }
            return steps.Count > 0 && touch.Submit(new(frame, now, expires, finger, false, steps.ToImmutable()));
        }
    }

    internal static bool ShouldLatchRespawn(WeekendPhase phase, bool armed, bool observedRace) =>
        phase == WeekendPhase.Respawn && armed && observedRace;

    internal static bool CanResumeAfterRespawn(WeekendScreen screen) =>
        screen.Phase == WeekendPhase.Race && screen.ControlsVisible && !screen.Obscured;

    internal static unsafe bool IsSameCapture(ReadOnlySpan<byte> bottomUp, Mat upright)
    {
        const int pitch = FrameLoop.Width * 4;
        if (bottomUp.Length != FrameLoop.Height * pitch || upright.Rows != FrameLoop.Height ||
            upright.Cols != FrameLoop.Width || upright.Type() != MatType.CV_8UC4)
            return false;
        // Probe the changing HUD and foreground first. Full equality is needed before
        // suppressing a decision, but most new frames differ on one of these scanlines.
        if (!SameRow(bottomUp, upright, 86) || !SameRow(bottomUp, upright, 420) || !SameRow(bottomUp, upright, 548))
            return false;
        for (int y = 0; y < FrameLoop.Height; y++)
            if (!SameRow(bottomUp, upright, y)) return false;
        return true;

        static bool SameRow(ReadOnlySpan<byte> input, Mat last, int y) =>
            input.Slice((FrameLoop.Height - 1 - y) * pitch, pitch)
                .SequenceEqual(new ReadOnlySpan<byte>((void*)last.Ptr(y), pitch));
    }

    private static Rect QuotaBounds(Rect b) => new(b.X / 3, b.Y / 3,
        Math.Max(1, (b.Right + 2) / 3 - b.X / 3), Math.Max(1, (b.Bottom + 2) / 3 - b.Y / 3));

    private static bool StableQuotaGlyphs(Mat evidence, Mat current, Rect bounds) =>
        OcrLabels.SameGlyphs(evidence, current, bounds, 8) ||
        OcrLabels.SameGlyphs(evidence, current, bounds, 5, dark: true);

    // Capture just the green foreground of the same dynamic count. Snow and
    // the white shimmer across Start Matching must not validate a different count.
    internal static unsafe bool SameGreenDigits(Mat a, Mat b, Rect bounds)
    {
        if (bounds.X < 0 || bounds.Y < 0 || bounds.Right > a.Width || bounds.Bottom > a.Height ||
            bounds.Width <= 0 || bounds.Height <= 0 || a.Size() != b.Size() || a.Type() != MatType.CV_8UC4 ||
            b.Type() != MatType.CV_8UC4)
            return false;
        int overlap = 0, union = 0;
        for (int y = bounds.Y; y < bounds.Bottom; y++)
        {
            Vec4b* first = (Vec4b*)a.Ptr(y);
            Vec4b* second = (Vec4b*)b.Ptr(y);
            for (int x = bounds.X; x < bounds.Right; x++)
            {
                bool oldDigit = Green(first[x]), currentDigit = Green(second[x]);
                if (oldDigit || currentDigit) union++;
                if (oldDigit && currentDigit) overlap++;
            }
        }
        return union >= 16 && overlap * 100 >= union * 83;

        static bool Green(Vec4b p) => p.Item1 >= 130 && p.Item1 - p.Item0 >= 35 && p.Item1 - p.Item2 >= 25;
    }

    internal static bool EntryWaitExpired(long lastKnown, long loadSeenAt, long now, bool armed) =>
        now - lastKnown > Qpc.Milliseconds(armed ? 75_000 : 25_000) &&
        (loadSeenAt == 0 || now - loadSeenAt > Qpc.Milliseconds(90_000));

    internal static TouchPlan CreatePitJump(FrameStamp frame, ScreenPoint point, long now) =>
        CreateCrossingJump(frame, point, now, 160);

    internal static TouchPlan CreateCrossingJump(FrameStamp frame, ScreenPoint point, long now, int secondTap)
    {
        return new(frame, now, now + Qpc.Milliseconds(secondTap + 40), 5, false,
            [Jump(0), Jump(secondTap)]);

        TouchStep Jump(int offset) => new(point.X, point.Y, now + Qpc.Milliseconds(offset),
            now + Qpc.Milliseconds(offset + 18), now + Qpc.Milliseconds(offset + 35), offset == 0);
    }

    internal static bool ShouldStopForReview(bool reviewMode, int confirmed) => reviewMode && confirmed > 0;

    internal static bool IsScoredSkate(string activity, string mode, string[] args) =>
        activity == "samescreen" && mode == "25" && args.Contains("--weekend-scored-skate") &&
        !args.Contains("--weekend-wall-review");

    internal static string ResolveOpeningAssets(string installedAssets, string activity, string mode, string[] args)
    {
        if (!IsScoredSkate(activity, mode, args) &&
            (activity != "samescreen" || mode != "review" && (mode != "unlimited" ||
            !args.Contains("--weekend-wall-review") || !args.Contains("--weekend-sprint-test"))))
            return installedAssets;
        int option = Array.IndexOf(args, "--weekend-opening-assets");
        return option >= 0 && option + 1 < args.Length && Path.IsPathFullyQualified(args[option + 1])
            ? args[option + 1] : installedAssets;
    }

    internal static bool CanRetryQueue(long requestedAt, long now, long admissionAt = 0, long loadingAt = 0) =>
        requestedAt > 0 && now - requestedAt >= Qpc.Milliseconds(6000) &&
        (admissionAt == 0 || now - admissionAt >= Qpc.Milliseconds(45_000)) &&
        (loadingAt == 0 || now - loadingAt >= Qpc.Milliseconds(90_000));

    private static unsafe bool SpellReady(Mat rgba)
    {
        foreach (int radius in new[] { 40, 42, 46 })
        {
            int white = 0;
            for (int i = 0; i < 48; i++)
            {
                double angle = i * Math.Tau / 48;
                for (int offset = -4; offset <= 4; offset++)
                {
                    int x = 55 + (int)Math.Round((radius + offset) * Math.Cos(angle));
                    int y = 62 + (int)Math.Round((radius + offset) * Math.Sin(angle));
                    if (WeekendVision.Minimum(((Vec4b*)rgba.Ptr(y))[x]) > 170)
                        white++;
                }
            }
            if (white >= 108)
                return true;
        }
        return false;
    }

    public void Dispose()
    {
        if (ownsModel) model.Dispose();
        avoidance.Dispose();
        opening?.Dispose();
        quotaLabel.Dispose();
        reader.Dispose();
        skillReader.Dispose();
        combat.Dispose();
        evidence.Dispose();
        bgra.Dispose();
        rgba.Dispose();
        vision.Dispose();
    }
}


internal sealed class RaceTripleSkate
{
    internal enum Action { None, Jump, Slide, SlideAfterGap }
    private long launched;
    private long nextJump;
    private bool gap;

    internal Action Update(FrameStamp frame, TouchLoop touch, long now, bool possibleGap, bool landing)
    {
        gap |= possibleGap;
        if (launched != 0 && now >= launched + Qpc.Milliseconds(gap && landing ? 335 : 430))
        {
            if (AllowsSlide(now - launched, gap, landing))
            {
                if (!touch.Submit(SlidePlan(frame, now))) return Action.None;
                bool crossed = gap;
                gap = false;
                launched = 0;
                nextJump = now + Qpc.Milliseconds(80);
                return crossed ? Action.SlideAfterGap : Action.Slide;
            }
            // Keep issuing jump edges without a downward input while below is unconfirmed.
            if (now < launched + Qpc.Milliseconds(535)) return Action.None;
        }
        else if (launched != 0)
            return Action.None;

        if (now < nextJump || !touch.Submit(TriplePlan(frame, now))) return Action.None;
        launched = now;
        return Action.Jump;
    }

    internal static bool AllowsSlide(long elapsed, bool possibleGap, bool landing) =>
        possibleGap ? landing && elapsed >= Qpc.Milliseconds(335) : elapsed >= Qpc.Milliseconds(430);

    internal static TouchPlan TriplePlan(FrameStamp frame, long now) =>
        new(frame, now, now + Qpc.Milliseconds(330), 2, true,
            [Jump(now, 0), Jump(now, 145), Jump(now, 290)]);

    private static TouchStep Jump(long now, int offset) => new(1090, 630, now + Qpc.Milliseconds(offset),
        now + Qpc.Milliseconds(offset + 12), now + Qpc.Milliseconds(offset + 34), offset == 0);

    internal static TouchPlan SlidePlan(FrameStamp frame, long now) =>
        new(frame, now, now + Qpc.Milliseconds(70), 1, true,
            [new(190, 620, now, now + Qpc.Milliseconds(12), now + Qpc.Milliseconds(55), true),
             new(190, 700, now + Qpc.Milliseconds(8), now + Qpc.Milliseconds(20),
                 now + Qpc.Milliseconds(55), false)]);

    internal void Reset(FrameStamp frame, TouchLoop touch)
    {
        if (launched != 0 || nextJump != 0) touch.RevokeMovement(frame);
        launched = nextJump = 0;
        gap = false;
    }
}

internal sealed class RaceOpeningBurst
{
    private long until;
    private long next;

    internal bool Started => until > 0;
    internal bool Active(long now) => Started && now < until;
    internal static bool Allows(WeekendPhase phase, bool liveControlsSeen) =>
        phase == WeekendPhase.Race || !liveControlsSeen &&
        phase is WeekendPhase.Unknown or WeekendPhase.Ready or WeekendPhase.Respawn;

    internal bool Start(long capturedAt)
    {
        if (Started) return false;
        until = capturedAt + Qpc.Milliseconds(5000);
        return true;
    }

    internal bool CanTap(WeekendPhase phase, bool liveControlsSeen, long capturedAt, long now) =>
        Allows(phase, liveControlsSeen) && Active(now) && now >= next &&
        now - capturedAt is >= 0 && now - capturedAt < Qpc.Milliseconds(140);

    internal void Tapped(long now) => next = now + Qpc.Milliseconds(75);
    internal void Reset() => until = next = 0;
}

internal sealed class RaceOpeningCue(Mat label, Mat go) : IDisposable
{
    private static readonly Rect LabelBounds = new(1024, 344, 68, 74);
    private static readonly Rect GoBounds = new(510, 286, 300, 154);
    private readonly Mat gray = new();
    private readonly Mat edges = new();
    private readonly Mat score = new();

    public static RaceOpeningCue? TryLoad(string assets)
    {
        string labelPath = Path.Combine(assets, "weekend-race", "opening-label.png");
        string goPath = Path.Combine(assets, "weekend-race", "opening-go.png");
        if (!File.Exists(labelPath) || !File.Exists(goPath))
            return null;
        var label = Cv2.ImRead(labelPath, ImreadModes.Grayscale);
        var go = Cv2.ImRead(goPath, ImreadModes.Grayscale);
        if (label.Size() == LabelBounds.Size && go.Size() == GoBounds.Size)
        {
            var outline = new Mat();
            Cv2.Canny(go, outline, 60, 160);
            go.Dispose();
            return new(label, outline);
        }
        label.Dispose();
        go.Dispose();
        return null;
    }

    public bool HasLaunchLabel(Mat rgba) => Matches(rgba, LabelBounds, label, .90);
    public bool HasGoCue(Mat rgba)
    {
        // The countdown animation keeps the glyph edges but changes opacity,
        // brightness and background themes. Match the outline, not the scene.
        using var crop = new Mat(rgba, GoBounds);
        Cv2.CvtColor(crop, gray, ColorConversionCodes.RGBA2GRAY);
        Cv2.Canny(gray, edges, 60, 160);
        Cv2.MatchTemplate(edges, go, score, TemplateMatchModes.CCoeffNormed);
        return score.At<float>(0, 0) >= .35f;
    }

    private bool Matches(Mat rgba, Rect area, Mat template, double minimum)
    {
        using var crop = new Mat(rgba, area);
        Cv2.CvtColor(crop, gray, ColorConversionCodes.RGBA2GRAY);
        Cv2.MatchTemplate(gray, template, score, TemplateMatchModes.CCoeffNormed);
        return score.At<float>(0, 0) >= minimum;
    }

    public void Dispose()
    {
        label.Dispose();
        go.Dispose();
        score.Dispose();
        edges.Dispose();
        gray.Dispose();
    }
}
