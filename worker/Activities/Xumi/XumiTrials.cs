using System.Text.RegularExpressions;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class XumiTrials(string assets, OcrQueue ocr) : IActivity, IActivityCheckpoint
{
    public static IActivity Create(string assets, OcrQueue ocr) =>
        new XumiTrials(assets, ocr);

    private static readonly Rect TaskTitle = new(470, 90, 290, 60);
    private static readonly Rect TaskLabels = new(365, 170, 395, 420);
    private const int StatusLeft = 840, StatusWidth = 220, StatusBandHeight = 28, StatusTile = 130;
    private const string TrialCompleted = "完[成咸]1次(?:方寸|大千)试炼";
    private const string TrialScore = "(?:方寸|大千)试炼累计获得50000分";
    private const int ThirdRunLimit = 2;
    private readonly GameScreenReader reader = new(assets, navigation: true, freeAttempts: true, reverseBounty: true);
    private readonly XumiVision vision = new(assets);
    private readonly BountyBattleReader battleReader = new(assets, XumiCombat.ReadyNinjutsu);
    private readonly BountyBattle battle = new(assets: assets);
    private readonly RopeBossAvoidance avoidance = new(assets);
    private readonly Mat rgba = new();
    private readonly Mat bgra = new();
    private readonly Mat evidence = new();
    private readonly Mat enlarged = new(540, 820, MatType.CV_8UC4, Scalar.All(255));
    private readonly Mat resizing = new();
    private readonly Mat statusGray = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<XumiTrial, int> lastScores = [];
    private readonly Dictionary<XumiTrial, int> unchanged = [];
    private readonly Dictionary<XumiTrial, string> blocked = [];
    private readonly Dictionary<XumiTrial, int> thirdRuns = [];
    private GameScreen common;
    private XumiScreen screen;
    private BountyBattleScreen combat;
    private XumiPhase previous;
    private XumiTrial? selected;
    private XumiTrial? settled;
    private XumiTrial? lastTrial;
    private bool fighting;
    private bool thirdDifficulty;
    private bool wasInCombat;
    private bool leaving;
    private bool yielding;
    private bool checkedSettlement;
    private long started;
    private int unconfirmedStarts;
    private FrameStamp? request;
    private long generation;
    private long lastProgress;
    private long nextInput;
    private int hallSwipes;
    private OcrQueue.Word[]? taskWords;
    private Rect[] statusBands = [];

    private readonly record struct TrialTask(XumiTrial Trial, bool Score, int? Current, int Goal, bool Claimed, ScreenPoint? Claim);
    public Task Completion => completion.Task;
    public CaptureContext CaptureMode => fighting && screen.Phase != XumiPhase.Settled ? CaptureContext.Combat : CaptureContext.Work;
    public bool CanYield => checkedSettlement && !leaving && screen.Phase == XumiPhase.Lobby;
    public bool Parked { get; private set; }
    public bool IsExtra => false;
    public void ReturnToHome() => yielding = leaving = true;
    public void Resume() => Parked = yielding = leaving = checkedSettlement = false;
    public static bool IsOpen(DateTimeOffset now)
    {
        var day = DateOnly.FromDateTime(now.ToOffset(TimeSpan.FromHours(8)).Date);
        return day >= new DateOnly(2026, 11, 19) && day <= new DateOnly(2026, 12, 9);
    }

    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        common = reader.ReadMuMu(frame, pixels, rgba);
        if (fighting && common.Scene is GameScene.Battle or GameScene.Unknown &&
            reader.DeclineTeamInvitation() is null && !XumiVision.RelayVisible(rgba))
            combat = battleReader.Read(frame, rgba);
        else
            combat = new(frame, BountyTerrain.Unconfirmed, null);
        if (combat.Terrain == BountyTerrain.Boss)
            combat = combat with { AdditionalWeapon = XumiCombat.ReadyFormation(rgba) };
        screen = combat.Active ? new(frame, XumiPhase.Unknown) : vision.Read(frame, rgba, reader.IsHall());
    }

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        if (Completion.IsCompleted)
            return;
        long now = Qpc.Now;
        if (generation != frame.Generation)
        {
            generation = frame.Generation;
            request = null;
            taskWords = null;
            lastProgress = now;
        }
        if (screen.Phase != previous || combat.Active != wasInCombat)
        {
            previous = screen.Phase;
            wasInCombat = combat.Active;
            touch.ChangeScene(frame);
            return;
        }
        if (combat.Active)
        {
            started = 0;
            unconfirmedStarts = 0;
            if (!avoidance.Update(combat, rgba, touch, () => battle.Update(new(frame, BountyTerrain.Unconfirmed, null), touch)))
                battle.Update(combat, touch, skillHud: rgba);
            lastProgress = now;
            return;
        }
        battle.Update(new(frame, BountyTerrain.Unconfirmed, null), touch);
        if (now < nextInput)
            return;
        if (now - lastProgress > Qpc.Milliseconds(fighting ? 75_000 : 45_000))
        {
            Fail("未确认须弥幻境下一步或每日任务进度。");
            return;
        }
        if (reader.DeclineTeamInvitation() is { } reject && Tap(reject))
            return;
        if (screen.Phase is XumiPhase.ScoreReset or XumiPhase.ManualTeam)
        {
            Fail("须弥幻境处于手动编队、装备或积分重置界面。");
            return;
        }
        if (leaving)
        {
            if (common.Is(GameScene.Home))
            {
                if (yielding) Parked = true;
                else completion.TrySetResult();
            }
            else if (screen.Phase == XumiPhase.Hall)
                Tap(new(50, 45));
            else if (screen.Phase is XumiPhase.Tasks or XumiPhase.Lobby && screen.Back is { } exit)
                Tap(exit);
            return;
        }
        if (started != 0 && screen.Phase is XumiPhase.Setup or XumiPhase.Lobby)
        {
            if (now - started < Qpc.Milliseconds(8000) && !screen.MissingWeapon)
                return;
            started = 0;
            fighting = false;
            if (!screen.MissingWeapon && ++unconfirmedStarts >= 2)
            {
                Fail("须弥幻境两次未确认成功开战。");
                return;
            }
        }
        switch (screen.Phase)
        {
            case XumiPhase.Relay:
                return;
            case XumiPhase.Guide:
                if (screen.Action is { } advance) Tap(advance);
                return;
            case XumiPhase.NextTrial:
                if (screen.ContinueToSecondBoss is { } next && Tap(next, 1300))
                {
                    battleReader.Reset();
                    avoidance.Reset();
                    fighting = true;
                }
                return;
            case XumiPhase.Settled:
                if (screen.ReturnAfterSettlement is { } close && Tap(close, 1300))
                {
                    if (thirdDifficulty && selected is { } finished)
                        thirdRuns[finished] = thirdRuns.GetValueOrDefault(finished) + 1;
                    thirdDifficulty = false;
                    settled = lastTrial = selected;
                    selected = null;
                    fighting = false;
                    started = 0;
                    battleReader.Reset();
                    avoidance.Reset();
                }
                return;
            case XumiPhase.Hall:
                if (screen.Action is { } door)
                    Tap(door, 1300);
                else if (hallSwipes < 6)
                {
                    ScreenPoint left = new(280, 400), right = new(1080, 400);
                    if (touch.Swipe(frame, hallSwipes < 3 ? right : left, hallSwipes < 3 ? left : right))
                    {
                        hallSwipes++;
                        Progress(900);
                    }
                }
                return;
            case XumiPhase.Lobby:
                hallSwipes = 0;
                fighting = false;
                var link = selected is { } mode ? screen.EnterTrial(mode) : screen.OpenDailyTasks;
                if (link is { } entry && Tap(entry))
                    checkedSettlement = false;
                return;
            case XumiPhase.Setup:
                if (screen.Trial != selected)
                {
                    if (screen.Back is { } back) Tap(back);
                    return;
                }
                if (selected is { } trial && (screen.MissingWeapon ||
                    screen.First == XumiLead.Empty || screen.Second == XumiLead.Empty))
                {
                    if (screen.Back is { } back && Tap(back))
                    {
                        blocked[trial] = screen.MissingWeapon ? "未装备武器" : "队首为空";
                        selected = null;
                    }
                    return;
                }
                if (selected is { } available && screen.StartTrial(available, touch))
                {
                    Progress(1500);
                    battleReader.Reset();
                    avoidance.Reset();
                    fighting = true;
                    thirdDifficulty = screen.Difficulty == 3;
                    started = now;
                }
                return;
        }
        if (!fighting && common.Is(GameScene.Reward) && common.ConfirmResult is { } reward && Tap(reward))
            return;
        if (screen.Phase != XumiPhase.Tasks)
        {
            if (fighting)
                return;
            if (common.Is(GameScene.Home))
                Tap(new(865, 600), 1400);
            else if (common.Is(GameScene.Guide) && common.Entry is { } guide)
                Tap(guide);
            else if (common.Back is { } back)
                Tap(back);
            return;
        }

        Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        var result = ocr.TakeConfirmed(frame, item => request == item.Frame);
        if (result is not null || request is { } sent && ocr.RequestExpired(sent, now, 850))
            request = null;
        if (result?.Error is { } error)
        {
            completion.TrySetException(error);
            return;
        }
        if (result is not null)
        {
            if (result.Region == "xumi-task-status" && taskWords is { } labels)
            {
                var status = result.Words.Where(word =>
                    word.Center.Y / StatusTile < statusBands.Length).Select(word =>
                {
                    int i = word.Center.Y / StatusTile;
                    return word with
                    {
                        X = StatusLeft + (word.X - 50) / 3,
                        Y = statusBands[i].Y + (word.Y - i * StatusTile - 20) / 3,
                        Width = Math.Max(1, word.Width / 3),
                        Height = Math.Max(1, word.Height / 3)
                    };
                }).ToArray();
                var replaced = statusBands.Where(band => status.Any(word =>
                    band.Contains(new Point(word.Center.X, word.Center.Y)))).ToArray();
                var words = labels.Where(word => !replaced.Any(band =>
                    band.Contains(new Point(word.Center.X, word.Center.Y)))).Concat(status).ToArray();
                taskWords = null;
                if (Tasks(words, magnified: true))
                    return;
            }
            else
            {
                if (Tasks(result.Words))
                    return;
                taskWords = result.Words;
                statusBands = OcrLabels.Find(taskWords, TrialCompleted + "|" + TrialScore, TaskLabels)
                    .OrderBy(hit => hit.Center.Y).Select(hit =>
                        new Rect(StatusLeft, hit.Center.Y - 33, StatusWidth, StatusBandHeight)).Take(4).ToArray();
            }
        }
        if (request is null)
        {
            if (taskWords is not null && statusBands.Length == 4 &&
                (OcrLabels.SameGlyphs(evidence, bgra, TaskLabels, 7) ||
                 OcrLabels.SameGlyphs(evidence, bgra, TaskLabels, 7, dark: true)))
            {
                for (int i = 0; i < statusBands.Length; i++)
                {
                    using var crop = new Mat(bgra, statusBands[i]);
                    Cv2.CvtColor(crop, statusGray, ColorConversionCodes.BGRA2GRAY);
                    Cv2.Resize(statusGray, resizing, new(660, 84), interpolation: InterpolationFlags.Cubic);
                    Cv2.Threshold(resizing, resizing, 95, 255, ThresholdTypes.Binary);
                    using var target = new Mat(enlarged, new Rect(50, i * StatusTile + 20, 660, 84));
                    Cv2.CvtColor(resizing, target, ColorConversionCodes.GRAY2BGRA);
                }
                bgra.CopyTo(evidence);
                ocr.Submit(frame, "xumi-task-status", enlarged);
            }
            else
            {
                taskWords = null;
                bgra.CopyTo(evidence);
                ocr.Submit(frame, "xumi-tasks", bgra);
            }
            request = frame;
        }

        bool Tasks(OcrQueue.Word[] words, bool magnified = false)
        {
            if (Find("每日任务", TaskTitle).Length != 1)
                return false;
            List<TrialTask> rows = [];
            ReadRows(TrialCompleted, 1);
            ReadRows(TrialScore, 50_000);
            rows = rows.GroupBy(row => (row.Trial, row.Score)).Where(group => group.Count() == 1)
                .Select(group => group.First()).ToList();
            if (rows.FirstOrDefault(row => row.Claim is not null).Claim is { } claim)
                return Tap(claim);
            if (rows.Count != 4 || rows.Select(row => (row.Trial, row.Score)).Distinct().Count() != 4)
                return false;
            if (rows.All(row => row.Claimed))
            {
                leaving = true;
                return true;
            }
            if (rows.Any(row => !row.Claimed && (row.Current is null || row.Current >= row.Goal)))
                return false;
            if (!magnified && rows.Any(row => row.Score && !row.Claimed))
                return false;
            foreach (var row in rows.Where(row => row.Score))
            {
                int score = row.Claimed ? row.Goal : row.Current!.Value;
                if (settled == row.Trial)
                {
                    unchanged[row.Trial] = score == lastScores.GetValueOrDefault(row.Trial) ? unchanged.GetValueOrDefault(row.Trial) + 1 : 0;
                    var name = row.Trial == XumiTrial.Fangcun ? "方寸" : "大千";
                    ProtocolOutput.Publish("status", $"须弥幻境{name}积分：{score}/{row.Goal}。");
                    if (score < row.Goal && thirdRuns.GetValueOrDefault(row.Trial) >= ThirdRunLimit)
                        blocked[row.Trial] = "第三重已结算两局";
                }
                lastScores[row.Trial] = score;
            }
            checkedSettlement |= settled is not null;
            settled = null;
            var pending = rows.Where(row => !row.Claimed && !blocked.ContainsKey(row.Trial) && unchanged.GetValueOrDefault(row.Trial) < 2)
                .OrderBy(row => row.Score).ThenBy(row => row.Score && row.Trial == lastTrial)
                .ThenBy(row => row.Score ? row.Current : (int)row.Trial).ToArray();
            if (pending.Length == 0)
            {
                if (blocked.Count == 2 || rows.Any(row => row.Score && !row.Claimed &&
                    thirdRuns.GetValueOrDefault(row.Trial) >= ThirdRunLimit))
                    completion.TrySetException(new ActivityDeferredTodayException(
                        string.Join("，", blocked.Select(item =>
                            $"{(item.Key == XumiTrial.Fangcun ? "方寸" : "大千")}{item.Value}")) + "。"));
                else
                    Fail("须弥幻境尚有未领取日常，队伍或进度需要复查。");
                return true;
            }
            if (screen.Back is not { } close || !Tap(close))
                return false;
            selected = pending[0].Trial;
            return true;

            void ReadRows(string pattern, int goal)
            {
                foreach (var label in Find(pattern, TaskLabels))
                {
                    XumiTrial trial = label.Text.Contains("方寸") ? XumiTrial.Fangcun : XumiTrial.Daqian;
                    var bounds = new Rect(780, Math.Max(171, label.Center.Y - 48), 280,
                        Math.Min(590, label.Center.Y + 48) - Math.Max(171, label.Center.Y - 48));
                    string text = OcrLabels.Compact(string.Concat(words.Where(word =>
                        bounds.Contains(new Point(word.Center.X, word.Center.Y))).Select(word => word.Text)));
                    const string progress = @"(?<![0-9/])([0-9]+)/([0-9]+)(?![0-9/])";
                    var digits = Regex.Matches(text, progress);
                    int? count = digits.Count == 1 && Find(progress, bounds).Length == 1 &&
                        int.TryParse(digits[0].Groups[1].Value, out int value) &&
                        int.TryParse(digits[0].Groups[2].Value, out int target) && target == goal && value <= goal ? value : null;
                    bool valid = digits.Count == 0 || count == goal;
                    string status = Regex.Replace(text, progress, "");
                    bool claimed = valid && status == "已领取" && Find("已领取", bounds).Length == 1;
                    ScreenPoint? collect = valid && status is "领取" or "领取奖励" ? Find("(?<!已)领取(?:奖励)?", bounds).FirstOrDefault() is
                        { Bounds.Width: > 0 } hit ? hit.Center : null : null;
                    rows.Add(new(trial, goal != 1, count, goal, claimed, collect));
                }
            }

            OcrLabels.Hit[] Find(string pattern, Rect bounds) => OcrLabels.Find(words, pattern, bounds)
                .Where(hit => OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds, 8) ||
                    OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds, 5, dark: true)).ToArray();
        }

        bool Tap(ScreenPoint point, int wait = 750)
        {
            if (!screen.Tap(point, touch))
                return false;
            Progress(wait);
            return true;
        }

        void Progress(int delay)
        {
            lastProgress = now;
            nextInput = now + Qpc.Milliseconds(delay);
        }
    }

    private void Fail(string text) => completion.TrySetException(new InvalidOperationException(text));

    public void Dispose()
    {
        evidence.Dispose();
        resizing.Dispose();
        statusGray.Dispose();
        enlarged.Dispose();
        bgra.Dispose();
        rgba.Dispose();
        battleReader.Dispose();
        avoidance.Dispose();
        vision.Dispose();
        reader.Dispose();
    }
}
