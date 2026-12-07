using OpenCvSharp;

namespace Ninja3Worker;

internal enum BattlePassSection { None, Introduction, Levels, Monthly, Daily, LevelReward, UpgradeOffer, SprintNotice }

internal readonly record struct BattlePassPage(BattlePassSection Section, bool DailyPending, bool MonthlyPending, bool LevelsPending)
{
    public static readonly ScreenPoint Open = new(53, 198);
    public static readonly ScreenPoint Proceed = new(653, 621);
    public static readonly ScreenPoint DismissPromotion = new(1100, 42);
    public static readonly ScreenPoint Close = new(61, 53);
    public static readonly ScreenPoint DailyTab = new(1148, 92);
    public static readonly ScreenPoint MonthlyTab = new(924, 92);
    public static readonly ScreenPoint LevelsTab = new(697, 92);
    public static readonly ScreenPoint ClaimAllLevels = new(646, 654);
    public static readonly ScreenPoint ConfirmLevelReward = new(398, 639);
    private static readonly (int X, BattlePassSection Section)[] Tabs =
        [(600, BattlePassSection.Levels), (825, BattlePassSection.Monthly), (1050, BattlePassSection.Daily)];
    private static readonly int[] DailyMilestones = [709, 825, 941, 1057, 1173];

    public static BattlePassPage Read(Mat image)
    {
        // The end-of-season sprint notice overlays the tabs with a cyan banner and white border.
        if (WeekendVision.Share(image, new(250, 218, 96, 42), SprintSky) > .75 &&
            WeekendVision.Share(image, new(1010, 245, 68, 42), SprintSky) > .75 &&
            WeekendVision.Share(image, new(1128, 212, 3, 151), static p => WeekendVision.Minimum(p) > 232) > .55 &&
            WeekendVision.Share(image, new(180, 95, 690, 98), static p => WeekendVision.Minimum(p) >= 235) > .23 &&
            WeekendVision.Share(image, new(350, 655, 150, 22), static p => WeekendVision.Maximum(p) < 50) > .8)
            return new(BattlePassSection.SprintNotice, false, false, false);
        // The level payout has a blue confirm button and a separate gold upgrade button.
        if (WeekendVision.Share(image, new(285, 621, 47, 36),
                static p => p.Item0 < 100 && p.Item1 is > 124 and < 167 && p.Item2 > 180) > .8 &&
            WeekendVision.Share(image, new(957, 620, 40, 35),
                static p => p.Item0 > 220 && p.Item1 > 120 && p.Item2 < 148) > .8 &&
            WeekendVision.Share(image, new(308, 577, 350, 4),
                static p => WeekendVision.Minimum(p) >= 235) > .55 &&
            WeekendVision.Share(image, new(470, 50, 335, 72),
                static p => WeekendVision.Minimum(p) >= 235) > .25)
            return new(BattlePassSection.LevelReward, false, false, false);

        // The purchase promotion shares the intro shell, but has a white heading and a dark reward grid.
        if (WeekendVision.Share(image, new(1130, 138, 115, 4), static p => WeekendVision.Minimum(p) >= 238) > .75 &&
            WeekendVision.Share(image, new(600, 115, 495, 20), static p => WeekendVision.Minimum(p) > 220) > .16 &&
            WeekendVision.Share(image, new(850, 215, 28, 33), static p => WeekendVision.Maximum(p) < 100) > .25 &&
            WeekendVision.Share(image, new(541, 606, 30, 28), IsGold) > .8)
            return new(BattlePassSection.UpgradeOffer, false, false, false);

        if (WeekendVision.Share(image, new(515, 138, 735, 4), static p => WeekendVision.Minimum(p) >= 238) > .85 &&
            WeekendVision.Share(image, new(548, 603, 52, 34), IsGold) > .85)
            return new(BattlePassSection.Introduction, false, false, false);

        if (WeekendVision.Share(image, new(535, 70, 42, 26),
                static p => p.Item0 is > 37 and < 110 && p.Item1 is > 119 and < 178 && p.Item2 > 169) < .8)
            return default;
        var selected = BattlePassSection.None;
        int matches = 0;
        foreach ((int x, BattlePassSection section) in Tabs)
        {
            Rect tab = new(x, 86, 22, 16);
            if (WeekendVision.Share(image, tab, IsSelectedTab) > .8)
            {
                selected = section;
                matches++;
            }
            else if (WeekendVision.Share(image, tab,
                         static p => p.Item0 < 55 && p.Item1 is > 50 and < 108 && p.Item2 is > 100 and < 153) > .8)
                matches++;
        }
        return matches == 3 && selected != BattlePassSection.None
            ? new(selected, HasBadge(image, new(1252, 57, 10, 10)), HasBadge(image, new(1026, 57, 10, 10)),
                selected == BattlePassSection.Levels && HasBadge(image, new(700, 624, 36, 21)))
            : default;
    }

    public static ScreenPoint? FindDailyClaim(Mat image, int progress)
    {
        for (int i = DailyMilestones.Length - 1; i >= 0; i--)
        {
            int x = DailyMilestones[i];
            if (progress < (i + 1) * 10 || DailyClaimed(image, x)) continue;
            // A bright border alone also appears on some already-collected cards.
            if (WeekendVision.Share(image, new(x - 23, 580, 46, 4),
                    static p => p.Item0 > 220 && p.Item1 > 200 && p.Item2 > 128) > .42)
                return new(x, 612);
        }
        return null;
    }

    public static bool AllEarnedDailyClaimed(Mat image, int progress) =>
        DailyMilestones.Take(Math.Clamp(progress / 10, 0, DailyMilestones.Length)).All(x => DailyClaimed(image, x));

    internal static bool DailyClaimed(Mat image, int x)
    {
        // The collected icon is a small yellow check disc with a dark ring/mark.
        Rect mark = new(x + 18, 578, 16, 18);
        return WeekendVision.Share(image, mark, static p => p.Item0 >= 220 && p.Item1 >= 170 && p.Item2 < 100) > .20 &&
            WeekendVision.Share(image, mark, static p => WeekendVision.Maximum(p) < 55) > .20;
    }

    public static bool IsGold(Vec4b p) => p.Item0 > 226 && p.Item1 is > 174 and < 242 && p.Item2 < 153;

    private static bool SprintSky(Vec4b p) => p.Item0 is > 115 and < 215 && p.Item1 > p.Item0 + 25 && p.Item2 > p.Item1 + 12;

    private static bool IsSelectedTab(Vec4b p) => p.Item0 > 228 && p.Item1 > 206 && p.Item2 is > 133 and < 192;

    private static bool HasBadge(Mat image, Rect area) => WeekendVision.Share(image, area,
        static p => p.Item0 > 179 && p.Item1 < 85 && p.Item2 < 70) > .23;
}

internal sealed class BattlePassRewards(string assets, OcrQueue ocr) : IActivityStatus
{
    public static IActivityStatus Create(string assets, OcrQueue ocr) =>
        new BattlePassRewards(assets, ocr);

    private static readonly Rect MonthlyList = new(340, 224, 878, 441);
    private static readonly Rect[] MonthlyClaimColumns = [new(649, 219, 102, 467), new(1100, 219, 105, 467)];
    private readonly GameScreenReader reader = new(assets, freeAttempts: true);
    private readonly Mat rgba = new();
    private readonly Mat bgra = new();
    private readonly Mat evidence = new();
    private readonly Mat beforeScroll = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private BattlePassPage page;
    private GameScreen screen;
    private (GameScene Scene, BattlePassSection Tab) previous;
    private FrameStamp? request;
    private long generation;
    private long startedAt;
    private long nextAction;
    private bool receivedRewards;
    private bool receivedExperience;
    private int? pendingMilestone;
    private Rect? pendingMonthly;
    private int? pendingMonthlyPoints;
    private bool leaving;
    private bool dailyChecked;
    private bool monthlyChecked;

    public Task Completion => completion.Task;
    public int CaptureRate => FrameLoop.MenuRate;
    public string CompletionStatus { get; private set; } = "";
    public bool CanReceiveBountyInvite => screen.IsBountyInviteCheckpoint || page.Section is
        BattlePassSection.Daily or BattlePassSection.Monthly or BattlePassSection.Levels;

    public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels)
    {
        screen = reader.ReadMuMu(stamp, pixels, rgba);
        page = BattlePassPage.Read(rgba);
    }

    public void Decide(FrameStamp stamp, TouchLoop touch)
    {
        if (completion.Task.IsCompleted) return;
        long now = Qpc.Now;
        if (generation != stamp.Generation)
        {
            generation = stamp.Generation;
            request = null;
            startedAt = now;
        }
        if (previous != (screen.Scene, page.Section))
        {
            previous = (screen.Scene, page.Section);
            touch.ChangeScene(stamp);
            return;
        }
        if (now - startedAt > Qpc.Milliseconds(60_000))
        {
            completion.TrySetException(new TimeoutException("战令页面或奖励状态长时间没有变化。"));
            return;
        }
        if (now < nextAction) return;
        if (page.Section == BattlePassSection.Daily && pendingMilestone is { } x && BattlePassPage.DailyClaimed(rgba, x))
        {
            receivedExperience = true;
            pendingMilestone = null;
        }
        if (page.Section is BattlePassSection.UpgradeOffer or BattlePassSection.SprintNotice)
        {
            // Never touch the shared centre button: here it starts a paid purchase.
            Tap(BattlePassPage.DismissPromotion);
            return;
        }
        if (page.Section == BattlePassSection.LevelReward)
        {
            if (Tap(BattlePassPage.ConfirmLevelReward)) receivedRewards = true;
            return;
        }
        if (screen.Is(GameScene.Reward) && screen.Find(GameControl.ConfirmResult) is { } confirm)
        {
            if (Tap(confirm)) ConfirmPayout();
            return;
        }
        if (page.Section == BattlePassSection.None && screen.Is(GameScene.Home))
        {
            if (leaving)
            {
                CompletionStatus = (receivedExperience, receivedRewards) switch
                {
                    (true, true) => "战令经验和奖励已领取。",
                    (true, false) => "战令经验已领取，当前没有等级奖励可领。",
                    (false, true) => "战令奖励已领取。",
                    _ => "战令经验和奖励已检查，没有可领取项目。"
                };
                completion.TrySetResult();
            }
            else
                Tap(BattlePassPage.Open);
            return;
        }
        if (leaving)
        {
            if (page.Section == BattlePassSection.Levels) Tap(BattlePassPage.Close);
            return;
        }
        bool dailyPending = page.DailyPending && !dailyChecked;
        bool monthlyPending = page.MonthlyPending && !monthlyChecked;
        if (page.Section == BattlePassSection.Levels && !dailyPending && !monthlyPending)
        {
            if (page.LevelsPending) Tap(BattlePassPage.ClaimAllLevels, 1000);
            else if (Tap(BattlePassPage.Close)) leaving = true;
            return;
        }
        if (page.Section is BattlePassSection.Levels or BattlePassSection.Monthly or BattlePassSection.Daily)
        {
            if (dailyPending && page.Section != BattlePassSection.Daily)
            {
                Tap(BattlePassPage.DailyTab);
                return;
            }
            if (page.Section == BattlePassSection.Daily && !dailyPending && pendingMilestone is null)
            {
                if (Tap(monthlyPending ? BattlePassPage.MonthlyTab : BattlePassPage.LevelsTab))
                    dailyChecked = true;
                return;
            }
            if (page.Section == BattlePassSection.Levels && monthlyPending)
            {
                Tap(BattlePassPage.MonthlyTab);
                return;
            }
            if (page.Section == BattlePassSection.Monthly && !monthlyPending && pendingMonthly is null)
            {
                if (Tap(BattlePassPage.LevelsTab))
                    monthlyChecked = true;
                return;
            }
        }

        Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        var result = ocr.TakeConfirmed(stamp, candidate => candidate.Frame == request && candidate.Region == "battle-pass");
        if (result is not null)
        {
            request = null;
            if (result.Error is { } error)
            {
                completion.TrySetException(error);
                return;
            }
            if (HandleText(result.Words)) return;
        }
        if (request is not { } sent || ocr.RequestExpired(sent, now, 850))
        {
            bgra.CopyTo(evidence);
            ocr.Submit(stamp, "battle-pass", bgra);
            request = stamp;
        }

        bool Tap(ScreenPoint point, int delay = 700)
        {
            if (!screen.TapAt(point, touch, holdMs: 70)) return false;
            nextAction = now + Qpc.Milliseconds(delay);
            return true;
        }

        bool HandleText(OcrQueue.Word[] words)
        {
            if (page.Section == BattlePassSection.Introduction)
                return Find("进[阶階][战戰]令", new(530, 180, 655, 65)) is not null &&
                    Find("前往", new(570, 590, 166, 64)) is not null && Tap(BattlePassPage.Proceed);
            if (page.Section == BattlePassSection.Daily)
            {
                var progress = Find("^[0-9]{1,3}$", new(343, 629, 103, 56));
                if (progress is not { } number || !int.TryParse(number.Text, out int current)) return false;
                if (BattlePassPage.FindDailyClaim(rgba, current) is { } milestone)
                {
                    if (!Tap(milestone, 1000)) return false;
                    pendingMilestone = milestone.X;
                    return true;
                }
                // A stale tab badge is not evidence of an uncollected milestone.
                // Leave only after the current progress and every earned card agree.
                if (!BattlePassPage.AllEarnedDailyClaimed(rgba, current)) return false;
                if (!Tap(monthlyPending ? BattlePassPage.MonthlyTab : BattlePassPage.LevelsTab)) return false;
                dailyChecked = true;
                return true;
            }
            if (page.Section != BattlePassSection.Monthly)
            {
                if (Find("恭[喜熹][获獲]得", new(530, 72, 220, 90)) is null ||
                    Find("确[定認认]", new(528, 612, 225, 65), dark: true) is not { } reward)
                    return false;
                if (!Tap(reward.Center)) return false;
                ConfirmPayout();
                return true;
            }

            var available = Find("可获得试炼点数[:：]?[0-9]+", new(303, 121, 329, 62), dark: true);
            int? points = available is { } counter && int.TryParse(new string(counter.Text.Reverse()
                .TakeWhile(char.IsAsciiDigit).Reverse().ToArray()), out int amount) ? amount : null;
            if (pendingMonthly is { } prior && (Find("已领取", prior, dark: true) is not null ||
                pendingMonthlyPoints is { } before && points is { } after && after < before))
            {
                receivedExperience = true;
                pendingMonthly = null;
                pendingMonthlyPoints = null;
                if (!monthlyPending && Tap(BattlePassPage.LevelsTab))
                {
                    monthlyChecked = true;
                    return true;
                }
            }
            foreach (var column in MonthlyClaimColumns)
            {
                if (Find("[领領]取", column, dark: true) is { } claim &&
                    WeekendVision.Share(rgba, claim.Bounds, BattlePassPage.IsGold) > .28)
                {
                    if (!Tap(claim.Center)) return false;
                    pendingMonthly = new Rect(column.X - 10, claim.Bounds.Y - 17, column.Width + 20, claim.Bounds.Height + 34);
                    pendingMonthlyPoints = points;
                    return true;
                }
            }
            // A red dot can outlive the last claim. Verify the end of the list before changing tabs.
            if (!OcrLabels.SameGlyphs(evidence, bgra, MonthlyList, 5)) return false;
            using var list = new Mat(bgra, MonthlyList);
            if (!beforeScroll.Empty() && OcrLabels.SameGlyphs(beforeScroll, list, new(0, 0, list.Width, list.Height), 5))
            {
                if (!Tap(BattlePassPage.LevelsTab)) return false;
                monthlyChecked = true;
                return true;
            }
            if (!touch.Swipe(stamp, new(806, 643), new(806, 309))) return false;
            list.CopyTo(beforeScroll);
            nextAction = now + Qpc.Milliseconds(850);
            return true;

            OcrLabels.Hit? Find(string pattern, Rect area, bool dark = false)
            {
                foreach (var hit in OcrLabels.Find(words, pattern, area))
                    if (OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds, 8, dark)) return hit;
                return null;
            }
        }

        void ConfirmPayout()
        {
            if (pendingMilestone is not null || pendingMonthly is not null)
            {
                receivedExperience = true;
                pendingMilestone = null;
                pendingMonthly = null;
                pendingMonthlyPoints = null;
            }
            else receivedRewards = true;
        }
    }

    public void Dispose()
    {
        beforeScroll.Dispose();
        evidence.Dispose();
        bgra.Dispose();
        rgba.Dispose();
        reader.Dispose();
    }
}
