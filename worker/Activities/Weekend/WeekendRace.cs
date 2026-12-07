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
    private readonly BattleNinjutsu ninjutsu = new(NinjutsuMode.Race, assets);
    private readonly RaceAvoidance avoidance = new();
    private readonly WeekendMatchProgress matches = progress ?? new();
    private readonly BattleMovement movement = new();
    private readonly Mat rgba = new();
    private readonly Mat bgra = new();
    private readonly Mat evidence = new();
    private readonly Mat quotaLabel = new();
    private static readonly Rect RaceQuota = new(995, 638, 275, 80);
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly int? target = int.TryParse(mode, out int goal) ? goal : null;
    private readonly string label = activity == "samescreen" ? "同屏竞速" : "多人竞速";
    private WeekendScreen screen;
    private WeekendPhase previous;
    private GameScreen common;
    private DateOnly day;
    private FrameStamp? request;
    private long generation;
    private long nextTap;
    private long lastKnown;
    private long rankingSince;
    private long airUntil;
    private long lastSkills;
    private int hallSwipes;
    private bool checkedTasks;
    private bool armed;
    private bool observedRace;
    private bool recovering;
    private bool weaponUsed;
    private bool leaving;
    private bool yielding;
    private bool quotaExhausted;
    private DateOnly? dailyClaimed;

    public Task Completion => completion.Task;
    public CaptureContext CaptureMode => screen.Phase is WeekendPhase.Ready or WeekendPhase.Race or WeekendPhase.Relay or WeekendPhase.Respawn
        ? CaptureContext.Combat : CaptureContext.Work;
    public static bool IsOpen(DateTimeOffset utc) => utc.UtcDateTime.AddHours(8).Hour is >= 9 and < 23;
    public bool IsExtra => mode != "daily" && dailyClaimed == DailyProgress.GameDay(DateTimeOffset.UtcNow);
    public bool CanYield => !leaving && !armed && checkedTasks && screen.Phase == WeekendPhase.Lobby;
    public bool Parked { get; private set; }

    public void ReturnToHome() => yielding = leaving = true;
    public void Resume() => Parked = leaving = yielding = false;

    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        GameScreenReader.CopyUpright(pixels, rgba);
        screen = vision.Read(frame, rgba);
        common = screen.Phase is WeekendPhase.Unknown or WeekendPhase.Hall
            ? reader.ReadUpright(frame, rgba) : new(frame, GameScene.Unknown);
    }

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        if (Completion.IsCompleted)
            return;
        long now = Qpc.Now;
        DateTimeOffset wall = DateTimeOffset.UtcNow;
        DateOnly today = DailyProgress.GameDay(wall);
        if (day != today)
        {
            day = today;
            matches.ResetForDay(today);
            checkedTasks = false;
        }
        if (generation != frame.Generation)
        {
            generation = frame.Generation;
            ninjutsu.Reset();
            request = null;
            lastKnown = now;
        }
        if (previous != screen.Phase)
        {
            if (screen.Phase is WeekendPhase.Relay or WeekendPhase.Respawn or WeekendPhase.Lobby)
                ninjutsu.Reset();
            previous = screen.Phase;
            rankingSince = screen.Phase == WeekendPhase.Ranking ? now : 0;
            if (screen.Phase == WeekendPhase.Lobby)
                hallSwipes = 0;
            touch.ChangeScene(frame);
            return;
        }
        if (screen.Phase == WeekendPhase.Race && (armed || screen.ControlsVisible))
        {
            armed = observedRace = true;
            lastKnown = now;
            if (!screen.ControlsVisible && !screen.Obscured)
                return;
            ScreenPoint? dodge = recovering && !screen.Obscured ? new(1090, 630) : avoidance.Dodge(rgba, screen.Scores.Peaks, now);
            if (dodge is { } point)
            {
                movement.Stop(frame, touch);
                if (screen.Tap(point, touch, finger: 3, holdMs: 100))
                {
                    recovering = false;
                    airUntil = now + Qpc.Milliseconds(420);
                }
            }
            else if (now >= airUntil)
                movement.RaceSkate(frame, touch);
            UseSkills();
            return;
        }
        movement.Stop(frame, touch);
        if (screen.Phase == WeekendPhase.Respawn)
        {
            if (armed)
                recovering = activity == "samescreen" && observedRace;
            return;
        }
        if (armed && observedRace && screen.Phase is WeekendPhase.Finish or WeekendPhase.Result or
            WeekendPhase.Summary or WeekendPhase.Ranking or WeekendPhase.Lobby)
        {
            matches.Record();
            matchFinished?.Invoke();
            checkedTasks = armed = observedRace = recovering = weaponUsed = false;
            avoidance.Reset();
        }
        if (now < nextTap)
            return;
        if (now - lastKnown > Qpc.Milliseconds(armed ? 75_000 : 25_000))
        {
            completion.TrySetException(new InvalidOperationException($"未确认{label}页面或比赛结算。"));
            return;
        }
        if (screen.Phase is WeekendPhase.Unknown or WeekendPhase.Hall &&
            reader.DeclineTeamInvitation() is { } decline && Tap(decline))
            return;
        if (leaving)
        {
            if (common.Is(GameScene.Home))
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
                if (armed)
                    return;
                if (!checkedTasks)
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
                if (screen.CurrentLayout)
                {
                    if (screen.Scores.Has("start-current") && Tap(new(990, 675), 1400))
                        armed = true;
                    return;
                }
                if (!screen.Scores.Has("match"))
                    return;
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
        Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        var result = ocr.TakeConfirmed(frame, sender => request == sender.Frame);
        if (result is not null || request is { } sent && ocr.RequestExpired(sent, now, 1200))
            request = null;
        if (result?.Error is { } error)
        {
            completion.TrySetException(error);
            return;
        }
        if (result is not null)
        {
            bool Unchanged(Rect bounds) => OcrLabels.SameGlyphs(evidence, bgra, bounds, 8) ||
                OcrLabels.SameGlyphs(evidence, bgra, bounds, 5, dark: true);
            if (screen.Phase == WeekendPhase.Lobby && result.Region == "weekend-quota")
            {
                var remaining = OcrLabels.Find(result.Words, @"(?:剩余|积分场次[^0-9]{0,8})([0-9]{1,2})次",
                    new(0, 0, RaceQuota.Width * 3, RaceQuota.Height * 3));
                if (remaining.Length == 1)
                {
                    Rect b = remaining[0].Bounds;
                    Rect glyphs = new(RaceQuota.X + b.X / 3, RaceQuota.Y + b.Y / 3,
                        Math.Max(1, b.Width / 3), Math.Max(1, b.Height / 3));
                    var number = Regex.Match(remaining[0].Text, "[0-9]{1,2}");
                    if (number.Success && int.TryParse(number.Value, out int left) && Unchanged(glyphs))
                    {
                        if (left == 0)
                            quotaExhausted = leaving = true;
                        else if (Tap(new(1140, 677)))
                            armed = true;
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
            bgra.CopyTo(evidence);
            if (screen.Phase == WeekendPhase.Lobby)
            {
                using var crop = new Mat(bgra, RaceQuota);
                Cv2.Resize(crop, quotaLabel, default, 3, 3, InterpolationFlags.Linear);
                ocr.Submit(frame, "weekend-quota", quotaLabel);
            }
            else
                ocr.Submit(frame, "weekend", bgra);
            request = frame;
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
            ScreenPoint[] weapons = new[] { 380, 900 }.Where(x => WeekendVision.Share(rgba, new(x - 12, 601, 24, 24),
                static p => WeekendVision.Maximum(p) > 185) >= .30).Select(x => new ScreenPoint(x, 630)).ToArray();
            if (weapons.Length == 0)
                weaponUsed = false;
            if (now - lastSkills >= Qpc.Milliseconds(600))
            {
                ScreenPoint[] cards = [new(900, 630), new(520, 630), new(635, 630), new(740, 630)];
                var actions = (weaponUsed ? cards : weapons.Concat(cards)).Distinct().ToArray();
                if (Schedule(actions, 4, 30))
                {
                    lastSkills = now;
                    weaponUsed |= weapons.Length > 0;
                }
            }
            var (ready, followUp) = skillReader.ReadButtons(rgba, onRope: false);
            if (followUp is null)
                ready ??= AbyssVision.FullFamilyGauge(rgba, ninjutsu.LowerPrimary, includePortrait: false) ??
                    ninjutsu.ReadLowerPepper(rgba) ?? (SpellReady(rgba) ? new(55, 60) : null);
            ninjutsu.Update(new(frame, GameScene.Battle), touch, ready, followUp, rgba);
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
        quotaLabel.Dispose();
        reader.Dispose();
        skillReader.Dispose();
        ninjutsu.Dispose();
        evidence.Dispose();
        bgra.Dispose();
        rgba.Dispose();
        vision.Dispose();
    }
}
