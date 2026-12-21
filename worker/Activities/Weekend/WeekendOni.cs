using OpenCvSharp;

namespace Ninja3Worker;

internal sealed partial class WeekendOni(string assets, OcrQueue ocr, int bountySquad, Action<string> status,
    Action? victory = null, Func<DateTimeOffset>? clock = null, bool regionRecruit = false,
    BountySquadMemory? squadMemory = null, WeekendActivityModels? models = null, bool ownsModels = false) : IActivity, IDeferredActivityHandoff
{
    public static IActivity Create(string assets, OcrQueue ocr, int bountySquad, Action<string> status,
        Action? victory = null, Func<DateTimeOffset>? clock = null, bool regionRecruit = false,
        BountySquadMemory? squadMemory = null, WeekendActivityModels? models = null, bool ownsModels = false) =>
        new WeekendOni(assets, ocr, bountySquad, status, victory, clock, regionRecruit, squadMemory, models, ownsModels);

    private const string Name = "讨[伐代]鬼族";
    private static readonly Rect Title = new(0, 0, 540, 105);
    private readonly GameScreenReader navigation = new(assets, navigation: true, freeAttempts: true, dailyBounty: true,
        weekendOni: true, weekendModels: models);
    private readonly BountySquadSelection squad = new(bountySquad, ocr, status, squadMemory, activity: "讨伐鬼族");
    private readonly WeekendOniBattle battle = new(assets);
    private readonly Mat rgba = new(), bgra = new(), evidence = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private OcrQueue.Word[] words = [];
    private FrameStamp? request;
    private BountyRecruitTab? requestedRoster;
    private long generation, nextTap, nextRead, lastProgress, previewSince;
    private int hallSwipes;
    private bool returning, battleArmed;
    private bool handoffRequested, yielding;

    public bool Parked { get; private set; }
    public bool IsExtra => false;
    public void RequestHandoff(bool requested) => handoffRequested = requested;
    public void Resume()
    {
        Parked = yielding = returning = handoffRequested = false;
        hallSwipes = 0;
    }

    private void ConfirmHome()
    {
        if (yielding) Parked = true;
        else if (deferReason is { } reason) completion.TrySetException(new ActivityDeferredTodayException(reason));
        else completion.TrySetResult();
    }
    private string? deferReason, lastStatus;

    public Task Completion => completion.Task;
    public CaptureContext CaptureMode => CaptureContext.Combat;
    public bool CanCheckMaintenance => !battleArmed || !enteredBattle;
    public static bool IsOpen(DateTimeOffset time)
    {
        var local = time.ToOffset(TimeSpan.FromHours(8));
        return local.Hour < 23 && (local.DayOfWeek == DayOfWeek.Saturday && local.Hour >= 9 ||
            local.DayOfWeek == DayOfWeek.Sunday && local.Hour >= 5);
    }

    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        GameScreenReader.CopyUpright(pixels, rgba);
        navigation.SetWeekendFrame(frame);
        if (squad.Active) squad.Observe(frame, rgba);
    }

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        if (Completion.IsCompleted || Parked) return;
        long now = Qpc.Now;
        if (generation != frame.Generation)
        {
            generation = frame.Generation;
            request = null;
            guestRoomHeader.Release();
            lastProgress = now;
            nextRead = nextTap = 0;
        }
        if (invites.ConfirmPress())
        {
            invited = true;
            Report("已发送鬼族 3 星组队邀请，等待队友。");
        }
        if (battleArmed && battle.Update(frame, rgba, touch))
        {
            enteredBattle = true;
            lastProgress = now;
            request = null;
            return;
        }
        if (now < nextTap) return;
        if (now - lastProgress > Qpc.Milliseconds(battleArmed || roomWait.Entered ? 90_000 : 55_000))
            throw new TimeoutException($"未确认讨伐鬼族页面进度，上一步为{lastStatus ?? "进入活动"}。");
        if (!yielding && !battleArmed && !IsOpen(clock?.Invoke() ?? DateTimeOffset.UtcNow))
        {
            returning = true;
            deferReason ??= "讨伐鬼族当前未开放。";
        }
        // Navigation, OCR confirmation and roster lookup all read this same frame.
        navigation.PrepareUprightGray(rgba);
        if (squad.Active)
        {
            bool inRoom = IsCaptainRoom(rgba) || joiningRegionTeam &&
                GuestRoomHeaderMatches() && navigation.ReadTeamRoomFooter(frame) is not null;
            squad.Update(new(frame, inRoom ? GameScene.TeamRoom : GameScene.Unknown), touch);
            return;
        }
        if (!battleArmed && navigation.DeclineTeamInvitation() is { } decline)
        {
            request = null;
            Tap(frame, touch, decline);
            return;
        }
        if (joiningRegionTeam && !enteredBattle && GuestRoomHeaderMatches() &&
            navigation.ReadTeamRoomFooter(frame) is { } guestRoom)
        {
            request = null;
            UpdateGuestRoom(guestRoom, touch, now);
            return;
        }
        bool hall = !battleArmed && navigation.IsHall();
        if (hall && (returning || lookingForRegionTeam))
        {
            request = null;
            Tap(frame, touch, new(77, 53), 1200);
            return;
        }
        if (hall && navigation.OpenOniHallCard() is { } card)
        {
            request = null;
            if (Tap(frame, touch, card, 1200))
            {
                previewSince = 0;
                Report("进入讨伐鬼族活动。");
            }
            return;
        }
        if (!battleArmed && navigation.Match("weekend-oni/intro") is not null &&
            (returning || lookingForRegionTeam ? new ScreenPoint(65, 53) : navigation.Match("weekend-oni/enter")) is { } enter)
        {
            request = null;
            Tap(frame, touch, enter, 1200);
            return;
        }
        bool lobby = navigation.ReadOniLobby();
        // A confirmed lobby is the boundary after result handling and before opening the next room.
        if (handoffRequested && lobby && !returning && !battleArmed && !joiningRegionTeam)
            yielding = returning = true;
        if (!battleArmed && lobby && (returning || lookingForRegionTeam))
        {
            request = null;
            Tap(frame, touch, new(62, 48), 1000);
            return;
        }
        if (!battleArmed && returning && navigation.IsLoginHome(allowDailyVariant: true))
        {
            request = null;
            ConfirmHome();
            return;
        }
        string regionName = lobby ? "oni-lobby" : "weekend-oni";
        var result = ocr.TakeConfirmed(frame, item => item.Frame == request && item.Region == regionName);
        if (result is not null)
        {
            request = null;
            if (result.Error is not null) throw new InvalidOperationException("读取讨伐鬼族页面失败。", result.Error);
            Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
            words = result.Words;
            Navigate(frame, touch, lobby);
            if (lobby && (returning || lookingForRegionTeam)) return;
        }
        if (request is { } pending && ocr.RequestExpired(pending, now, 2200)) request = null;
        if (request is not null || now < nextTap || now < nextRead || Completion.IsCompleted) return;
        if (result is null) Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        bgra.CopyTo(evidence);
        requestedRoster = BountyRosterPage.Read(frame, rgba, hasFamilyTab: false)?.Tab;
        if (lobby) ocr.Submit(frame, regionName, bgra, new Rect(0, 298, 685, 422));
        else ocr.Submit(frame, regionName, bgra);
        request = frame;
        nextRead = now + Qpc.Milliseconds(260);
    }

    private void Navigate(FrameStamp frame, TouchLoop touch, bool lobby)
    {
        if (Find("贡献礼包[1-4]", new(320, 155, 640, 205)) is not null &&
            Find("任务币|随机", new(330, 320, 625, 215)) is not null &&
            Tap(frame, touch, new(1024, 556))) return;
        if (Find("恭喜获得", new(455, 55, 382, 125)) is not null &&
            Tap(frame, touch, Find("确定", new(487, 583, 300, 117))?.Center)) return;
        if (Find("同意", new(660, 480, 325, 103)) is not null &&
            Tap(frame, touch, Find("拒绝", new(300, 480, 320, 103))?.Center)) return;
        if (Find("确定离开队伍", new(470, 325, 358, 104)) is not null &&
            Tap(frame, touch, Find("^确定$", new(680, 480, 260, 96))?.Center)) return;
        if (Find("小队搭配", Title) is not null &&
            Find("方案列表", new(270, 638, 212, 82)) is not null &&
            Tap(frame, touch, new(48, 35))) return;
        if (ReadRegionTeam(frame, touch)) return;
        if (ActOnOniPage(frame, touch, lobby)) return;

        if (Find("集会所", new(117, 0, 265, 112)) is not null || navigation.IsHall())
        {
            if (returning || lookingForRegionTeam)
            {
                Tap(frame, touch, new(77, 53), 1200);
                return;
            }
            if (Find(Name, new(248, 118, 1027, 125)) is { } sign &&
                Tap(frame, touch, new(sign.Center.X, 390), 1200))
            {
                previewSince = 0;
                Report("进入讨伐鬼族活动。");
                return;
            }
            if (hallSwipes >= 3)
                throw new InvalidOperationException("集会所未找到本期讨伐鬼族活动。");
            if (new GameScreen(frame, GameScene.Hall).BrowseHall(touch, moveLeft: true))
            {
                hallSwipes++;
                nextTap = Qpc.Now + Qpc.Milliseconds(2300);
                lastProgress = Qpc.Now;
            }
            return;
        }
        if ((Find("决斗场", new(950, 573, 285, 109)) is not null &&
            Find("集会所", new(738, 574, 200, 100)) is not null) || navigation.IsLoginHome())
        {
            if (returning)
            {
                ConfirmHome();
            }
            else if (lookingForRegionTeam)
                Tap(frame, touch, Find("聊天", new(20, 409, 90, 92)) is not null ? new(52, 446) : null, 700);
            else Tap(frame, touch, new GameScreen(frame, GameScene.Home).Find(GameControl.OpenGatheringHall), 1200);
            return;
        }
        if (Find(Name, new(260, 119, 555, 188)) is not null && Find("活动商店", new(1150, 20, 130, 91)) is not null)
        {
            if (returning || lookingForRegionTeam) Tap(frame, touch, new(65, 53), 1000);
            else if (Find("那就主动出击吧", new(936, 602, 314, 107)) is { } first)
                Tap(frame, touch, first.Center);
            else if (Find("一定要注意安全|这次我们就主动出击", new(418, 475, 660, 88)) is not null)
                Tap(frame, touch, new(1100, 653));
            else if (Find("前往活动", new(900, 580, 330, 109)) is { } enter)
                Tap(frame, touch, enter.Center, 1200);
            else if (Find("查看详情", new(900, 580, 330, 109)) is not null)
            {
                Report("讨伐鬼族仍显示开放前预告，等待挑战入口刷新。");
                long now = Qpc.Now;
                if (previewSince == 0) previewSince = now;
                else if (now - previewSince >= Qpc.Milliseconds(3000))
                    Tap(frame, touch, new(65, 53), 1200);
            }
        }
    }

    private OcrLabels.Hit? Find(string pattern, Rect area) =>
        OcrLabels.Find(words, pattern, area).FirstOrDefault(hit =>
            OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds, dark: true) ||
            OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds)) is { Text: not null } match ? match : null;

    private bool Tap(FrameStamp frame, TouchLoop touch, ScreenPoint? point, int wait = 700)
    {
        if (point is not { } at || !new GameScreen(frame, GameScene.Unknown).TapAt(at, touch, holdMs: 65)) return false;
        nextTap = Qpc.Now + Qpc.Milliseconds(wait);
        lastProgress = Qpc.Now;
        return true;
    }

    private void Report(string message)
    {
        if (message == lastStatus) return;
        lastStatus = message;
        lastProgress = Qpc.Now;
        status(message);
    }

    public void Dispose()
    {
        navigation.Dispose();
        if (ownsModels) models?.Dispose();
        squad.Dispose();
        battle.Dispose();
        guestRoomHeader.Dispose();
        rgba.Dispose();
        bgra.Dispose();
        evidence.Dispose();
    }
}
