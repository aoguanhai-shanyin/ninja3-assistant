using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class WeekendRotation(string assets, OcrQueue ocr, IReadOnlyDictionary<string, string> options,
    Func<string, string, Task<DailySequence.Entry>> startActivity, Action<string> status,
    Func<DateTimeOffset>? clock = null) : IWeekendRotation, IDeferredActivityHandoff
{
    public static IWeekendRotation Create(string assets, OcrQueue ocr, IReadOnlyDictionary<string, string> options,
        Func<string, string, Task<DailySequence.Entry>> startActivity, Action<string> status,
        Func<DateTimeOffset>? clock = null) =>
        new WeekendRotation(assets, ocr, options, startActivity, status, clock);

    private static readonly (string Id, string Label, string Pattern)[] Activities =
        [("multiplayer", "多人竞速", "多人竞速"), ("samescreen", "同屏竞速", "同屏竞速"),
         ("oni", "讨伐鬼族", "讨[伐代]鬼族"), ("brawl", "忍界乱斗", "忍界[乱亂][斗鬥]")];
    private static readonly Rect Signs = new(0, 115, 1280, 137), IntroTitle = new(260, 119, 555, 188);
    private readonly GameScreenReader navigation = new(assets, navigation: true, freeAttempts: true,
        weekendOni: true, dailyBounty: true);
    private readonly Mat rgba = new(), bgra = new(), evidence = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DailySequence.Entry? activity;
    private Task<DailySequence.Entry>? starting;
    private Task<bool>? settlementPress;
    private FrameStamp? request;
    private long generation, nextTap, deadline;
    private int swipes;
    private bool leaving;

    public Task Completion => completion.Task;
    public CaptureContext CaptureMode => CaptureContext.Combat;
    public bool CanCheckMaintenance => activity?.Policy.CanCheckMaintenance ?? true;
    public DateTimeOffset? RecheckAt { get; private set; }
    public bool MayQueueMultiplayer { get; private set; } = options.ContainsKey("multiplayer");
    private IActivityCheckpoint? Checkpoint => activity?.Policy as IActivityCheckpoint;
    public bool CanReceiveBountyInvite => activity?.Policy.CanReceiveBountyInvite ?? false;
    private IDeferredActivityHandoff? Deferred => activity?.Policy as IDeferredActivityHandoff;
    public bool AcceptsHandoffRequest => Deferred?.AcceptsHandoffRequest == true;
    public void RequestHandoff(bool requested) => Deferred?.RequestHandoff(requested);
    public bool CanYield => Checkpoint?.CanYield ?? false;
    public bool Parked => Checkpoint?.Parked ?? false;
    public bool IsExtra => Checkpoint?.IsExtra ?? false;
    public bool YieldToNextDaily => Checkpoint?.YieldToNextDaily ?? false;
    public void ReturnToHome() => Checkpoint?.ReturnToHome();
    public void Resume() => Checkpoint?.Resume();
    public void Save() => activity?.Save();

    public static bool IsOpen(DateTimeOffset time, bool includeOni = true) =>
        includeOni && WeekendOni.IsOpen(time) || WeekendBrawl.IsOpen(time);

    internal static DateTimeOffset NextCheck(DateTimeOffset now)
    {
        // On Sunday the Oni window can already be open while racing and brawl
        // still show a countdown. Don't sleep past the next opening.
        var retry = now.AddMinutes(10);
        if (WeekendRace.IsOpen(now) || !WeekendRace.IsOpen(retry)) return retry;
        var local = retry.ToOffset(TimeSpan.FromHours(8));
        return local.AddTicks(-(local.Ticks % TimeSpan.TicksPerHour));
    }

    internal static Dictionary<string, string> ParseOptions(string value)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string option in value.Split(','))
        {
            var pair = option.Split('=');
            if (pair.Length != 2 || !Activities.Any(entry => entry.Id == pair[0]) ||
                !(pair[1] == "daily" || pair is ["brawl", "silver"] || pair[0] != "oni" && (pair[1] == "unlimited" ||
                    int.TryParse(pair[1], out int count) && count is >= 4 and <= 25)) ||
                !options.TryAdd(pair[0], pair[1]))
                throw new ArgumentException("周末自动选择参数必须为不重复的活动与有效目标，例如 multiplayer=daily,samescreen=5,oni=daily。");
        }
        return options;
    }

    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        if (activity is not null) activity.Policy.Recognize(frame, pixels);
        else if (starting is null) GameScreenReader.CopyUpright(pixels, rgba);
    }

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        if (activity is { } active)
        {
            if (active.Completion.IsCompleted)
            {
                active.Completion.GetAwaiter().GetResult();
                completion.TrySetResult();
            }
            else active.Policy.Decide(frame, touch);
            return;
        }
        if (starting is { } pending)
        {
            if (pending.IsCompleted)
            {
                starting = null;
                activity = DailySequence.ValidateLongActivity(pending.GetAwaiter().GetResult());
            }
            return;
        }
        long now = Qpc.Now;
        if (generation != frame.Generation)
        {
            generation = frame.Generation;
            request = null;
            nextTap = 0;
            deadline = now + Qpc.Milliseconds(40_000);
        }
        if (now < nextTap) return;
        if (now >= deadline) throw new TimeoutException("未确认本期周末活动入口。");

        if (BountyRosterPage.Read(frame, rgba, hasFamilyTab: false) is { } roster)
        {
            if (roster.Close(touch)) nextTap = now + Qpc.Milliseconds(850);
            return;
        }
        navigation.PrepareUprightGray(rgba);
        if (navigation.DeclineTeamInvitation() is { } decline)
        {
            request = null;
            Tap(decline);
            return;
        }
        // A delayed bounty result can replace the hall during a swipe. Never act on
        // the old card OCR or repeat a delivered press while the result fades.
        if (navigation.ReadBountyVictory(frame, navigation.Match("result-confirm")) is { ConfirmResult: { } confirmResult })
        {
            request = null;
            if (settlementPress is { } press && (!press.IsCompletedSuccessfully || press.Result) ||
                navigation.AcceptTeamInvitation() is not null) return;
            var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (Tap(confirmResult, receipt)) settlementPress = receipt.Task;
            return;
        }
        if (!leaving && options.ContainsKey("multiplayer") && WeekendRaceGuide.Read(rgba) is not null)
        {
            request = null;
            StartActivity("multiplayer", "多人竞速");
            return;
        }
        bool hall = navigation.IsHall();
        if (hall) settlementPress = null;
        if ((WeekendVision.ReadRaceRecoveryExit(rgba) ?? navigation.ReadBrawlRecoveryExit(rgba) ??
            TaskMenuNavigation.ReadRaceMenuBack(rgba)) is { } recovered)
        {
            request = null;
            Tap(recovered);
            return;
        }
        if (navigation.BrawlStart() is not null || navigation.BrawlIntro() is not null)
        {
            request = null;
            if (leaving) Tap(new(50, 45));
            else StartActivity("brawl", "忍界乱斗");
            return;
        }
        if (hall && navigation.OpenOniHallCard() is not null)
        {
            request = null;
            if (leaving) Tap(new(77, 53));
            else StartActivity("oni", "讨伐鬼族");
            return;
        }
        if (navigation.ReadLoginHome(rgba, allowDailyVariant: true))
        {
            MoveFromHome();
            return;
        }
        Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        var result = ocr.TakeConfirmed(frame, item => item.Frame == request && item.Region == "weekend-rotation");
        if (result is not null)
        {
            request = null;
            if (result.Error is not null) throw new InvalidOperationException("读取周末活动入口失败。", result.Error);
            var words = result.Words;
            bool Has(string pattern, Rect area) => Find(words, evidence, bgra, pattern, area).Any();
            if (IsHome(words, evidence, bgra))
            {
                MoveFromHome();
                return;
            }
            if (hall || Find(words, evidence, bgra, "集会所", new(110, 0, 270, 105)).Any())
            {
                if (leaving) { Tap(new(77, 53)); return; }
                var entry = ReadHall(words, evidence, bgra);
                if (entry is { Open: true } open)
                {
                    StartActivity(open.Id, open.Label);
                    return;
                }
                if (entry is { Open: false })
                    Defer($"本期{entry.Value.Label}尚未开放，稍后再检查。", retry: true);
                else if (swipes >= 3)
                    Defer("未确认开放的周末活动，稍后再检查。", retry: true);
                else if (new GameScreen(frame, GameScene.Hall).BrowseHall(touch, moveLeft: true))
                {
                    swipes++;
                    nextTap = now + Qpc.Milliseconds(1700);
                }
                return;
            }

            if (Has("确定离开队伍", new(470, 325, 358, 104)) &&
                Find(words, evidence, bgra, "^确定$", new(680, 480, 260, 96)).FirstOrDefault() is { Text: not null } confirm)
                Tap(confirm.Center);
            else if (Has("深[渊淵]冒[险險]", new(100, 10, 280, 85)) &&
                Has("备战副本", new(315, 526, 207, 85)))
                Tap(new(52, 56));
            else if (Has("悬赏令", new(95, 10, 280, 85)) &&
                Has("每日悬赏", new(248, 435, 240, 82)) && Has("召令悬赏", new(785, 435, 270, 82)))
                Tap(new(60, 50));
            else if (Has("活动商店", new(1140, 20, 140, 101)) &&
                (Activities.Any(entry => Has(entry.Pattern, IntroTitle)) ||
                    Has("全国排名", new(1050, 110, 220, 72))) ||
                Has("讨[伐代]鬼族", new(90, 0, 255, 95)) &&
                Has("出发|" + WeekendOni.TeamRoomWaiting, new(950, 603, 310, 110)))
                Tap(new(58, 48));
        }
        if (request is { } sent && ocr.RequestExpired(sent, now, 2200)) request = null;
        if (request is null && now >= nextTap)
        {
            bgra.CopyTo(evidence);
            ocr.Submit(frame, "weekend-rotation", bgra);
            request = frame;
        }

        bool Tap(ScreenPoint? point, TaskCompletionSource<bool>? pressed = null)
        {
            if (point is not { } at || !new GameScreen(frame, GameScene.Unknown).TapAt(at, touch, pressed: pressed)) return false;
            nextTap = now + Qpc.Milliseconds(850);
            return true;
        }

        void MoveFromHome()
        {
            settlementPress = null;
            if (leaving) completion.TrySetResult();
            else Tap(new GameScreen(frame, GameScene.Home).Find(GameControl.OpenGatheringHall));
        }

        void Defer(string message, bool retry)
        {
            status(message);
            if (retry) RecheckAt = NextCheck(clock?.Invoke() ?? DateTimeOffset.UtcNow);
            leaving = true;
            Tap(new(77, 53));
        }

        void StartActivity(string id, string label)
        {
            if (options.TryGetValue(id, out string? mode))
            {
                status($"本期周末活动为{label}，使用已配置的目标。");
                MayQueueMultiplayer = id == "multiplayer";
                starting = Task.Run(() => startActivity(id, mode));
            }
            else Defer($"本期周末活动为{label}，该项目未启用。", retry: false);
        }
    }

    internal static bool IsHome(OcrQueue.Word[] words, Mat evidence, Mat current) =>
        Find(words, evidence, current, "决斗场", new(950, 573, 285, 109)).Any() &&
        Find(words, evidence, current, "集会所", new(738, 574, 200, 100)).Any();

    internal static (string Id, string Label, bool Open)? ReadHall(OcrQueue.Word[] words, Mat evidence, Mat current)
    {
        var candidates = new List<(string Id, string Label, bool Open)>();
        foreach (var (id, label, pattern) in Activities)
        {
            foreach (var sign in Find(words, evidence, current, pattern, Signs))
            {
                int x = sign.Center.X;
                var footer = new Rect(Math.Max(0, x - 148), 625, Math.Min(1280, x + 148) - Math.Max(0, x - 148), 65);
                bool open = Find(words, evidence, current, "后结束|活动开启中", footer).Any();
                bool closed = Find(words, evidence, current, "开启倒计时", footer).Any();
                if (open != closed) candidates.Add((id, label, open));
            }
        }
        var opened = candidates.Where(entry => entry.Open).ToArray();
        return opened.Length == 1 ? opened[0] : candidates.Count == 1 ? candidates[0] : null;
    }

    private static IEnumerable<OcrLabels.Hit> Find(OcrQueue.Word[] words, Mat evidence, Mat current, string pattern, Rect area) =>
        OcrLabels.Find(words, pattern, area).Where(hit => OcrLabels.SameGlyphs(evidence, current, hit.Bounds) ||
            OcrLabels.SameGlyphs(evidence, current, hit.Bounds, dark: true));

    public void Dispose()
    {
        try { (activity ?? starting?.GetAwaiter().GetResult())?.Resources.Dispose(); }
        finally
        {
            navigation.Dispose();
            evidence.Dispose();
            bgra.Dispose();
            rgba.Dispose();
        }
    }
}
