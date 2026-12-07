using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class WeekendBrawl(string assets, OcrQueue ocr, string mode, WeekendMatchProgress matches,
    Action<string> status, Action matchFinished, Func<DateTimeOffset>? clock = null,
    WeekendActivityModels? models = null, bool ownsModels = false, Func<long>? progressClock = null) : IActivity, IDeferredActivityHandoff
{
    private enum Page { Unknown, Home, Hall, Intro, Lobby, ChestHelp, ChestReward, Queue, MatchConfirm, Prepare, Deck, CardDetail, Battle, Shop, Relay, Trail, BattleEnd, Result }
    private static readonly Rect ChestCounts = new(397, 341, 203, 287);
    private static readonly Rect DeckNames = new(624, 602, 529, 31);
    internal static readonly (string Id, string Name)[] ShopCardIcons =
        [("strength", "强壮"), ("shield", "明王罩"), ("ice", "冰晶护身"), ("substitute", "替身卷轴"),
         ("regeneration", "再生"), ("ghost", "鬼魂之躯"), ("meditation", "冥思")];
    private static readonly (string Id, string Label)[] CardPriority =
        [("strength", "强壮"), ("shield", "明王罩"), ("ice", "冰晶护身"), ("substitute", "替身卷轴"), ("ghost", "鬼魂之躯"),
         ("charge", "忍术瓶"), ("barrage", "单体弹幕"), ("trap", "飞镖陷阱"), ("break", "单体破绽")];
    private static readonly int[] DeckSlots = [663, 769, 875], CardColumns = [672, 815, 958, 1102];
    private readonly GameScreenReader reader = new(assets, navigation: true, weekendBrawl: true, weekendModels: models);
    private readonly BattleNinjutsuReader skillReader = new(assets);
    private readonly BattleNinjutsu ninjutsu = new(NinjutsuMode.Brawl, assets);
    private readonly BattleMovement movement = new();
    private readonly WeekendRopeTraversal rope = new(assets);
    private readonly RaceAvoidance avoidance = new(brawl: true,
        spikeImage: Path.Combine(assets, "weekend-obstacles", "spike.png"));
    private readonly Mat rgba = new(), bgra = new(), evidence = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly int? target = int.TryParse(mode, out int count) ? count : null;
    private Mat? uprightGray;
    private FrameStamp? request;
    private ScreenPoint? action, pointsLabel;
    private ScreenPoint? claimChest, chestHelp;
    private Page page, previous;
    private string? deckCard, pendingCard;
    private long generation, lastProgress, nextTap, dodgeUntil, nextDodgeReport, nextSkill, cardDeadline, nextCard;
    private long ropeSeenAt, nextRoundWaitUntil;
    private readonly long[] cardRetryAt = new long[9];
    private (int Slot, ulong Badge, long At, Task<bool> Pressed)? cardUse;
    private int swipes, deckFree, selectedFrom;
    private bool queued, enteredBattle, confirmedResult, currentStageScored;
    private (string Name, int X, long At, Task<bool> Pressed)? shopPurchase;
    private long shopUnseen;
    private DateOnly rewardsDay;
    private (int Point, int Silver)? chestProgress;
    private bool checkChests = true;
    private bool checkedStrength;
    private bool onRope;
    private bool handoffRequested, yielding;

    public bool IsExtra => false;
    public bool Parked { get; private set; }
    public void RequestHandoff(bool requested) => handoffRequested = requested;
    public void Resume()
    {
        Parked = yielding = handoffRequested = false;
        swipes = 0;
    }

    public Task Completion => completion.Task;
    public CaptureContext CaptureMode => page == Page.Battle ? CaptureContext.Combat :
        queued || page is Page.Hall or Page.Intro or Page.Lobby or Page.MatchConfirm or Page.BattleEnd or Page.Result
            ? CaptureContext.RegionalWatch : CaptureContext.Work;

    public static bool IsOpen(DateTimeOffset wall) => wall.ToOffset(TimeSpan.FromHours(8)).DayOfWeek is
        DayOfWeek.Saturday or DayOfWeek.Sunday && WeekendRace.IsOpen(wall);

    internal static bool RewardGoalMet(string mode, (int Point, int Silver)? progress) => progress is { } claimed &&
        (mode == "daily" && claimed.Point == 3 || mode == "silver" && claimed.Silver == 1);

    public static IActivity Create(string assets, OcrQueue ocr, string mode, WeekendMatchProgress matches,
        Action<string> status, Action matchFinished, WeekendActivityModels? models = null, bool ownsModels = false) =>
        new WeekendBrawl(assets, ocr, mode, matches, status, matchFinished, models: models, ownsModels: ownsModels);

    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        GameScreenReader.CopyUpright(pixels, rgba);
        reader.SetWeekendFrame(frame, rgba);
        uprightGray = reader.PrepareUprightGray(rgba);
        page = Page.Unknown;
        action = pointsLabel = null;
        claimChest = chestHelp = null;
        deckCard = null;
        onRope = false;
        ScreenPoint? Match(string name) => reader.Match("weekend-brawl/" + name);

        if ((reader.OptionalBrawl("shop-title", dimmed: true) ?? reader.OptionalBrawl("shop-title-large", dimmed: true)) is not null)
        {
            page = Page.Shop;
            return;
        }
        if (reader.OptionalBrawl("chest-reward") is not null && reader.OptionalBrawl("chest-confirm") is { } claim &&
            reader.Match("weekend-brawl/lobby-title", dimmed: true) is not null)
        {
            (page, action) = (Page.ChestReward, claim);
            return;
        }
        if (reader.OptionalBrawl("chest-title") is not null && reader.OptionalBrawl("chest-silver") is not null)
        {
            (page, action) = (Page.ChestHelp, new(650, 24));
            return;
        }
        // A loss/advance banner may keep the live HUD behind it instead of fading to black.
        if (WeekendVision.Share(rgba, new(310, 255, 660, 23),
                static p => p.Item0 >= 200 && p.Item1 >= 160 && p.Item0 - p.Item2 >= 34, step: 4) >= .25 &&
            reader.Match("weekend-brawl/battle-end", dimmed: true) is not null)
        {
            (page, action) = (Page.BattleEnd, new(640, 689));
            return;
        }

        // Controls and the progress flag are fixed HUD features; never run OCR in active play.
        ScreenPoint? ropeUp = reader.OptionalBrawl("rope-up");
        var jump = ropeUp ?? reader.Match("battle-jump") ?? reader.OptionalBrawl("jump-rabbit");
        var slide = reader.Match("battle-slide") ?? reader.Match("battle-down");
        bool visibleJump = jump is { } key && BrightControl(key);
        bool normal = visibleJump && slide is not null &&
            (queued || reader.Match("weekend-brawl/track-flag", dimmed: true) is not null ||
                ropeUp is not null && WeekendRopeTraversal.HasRope(uprightGray));
        // A pressed or effect-covered control can miss its template during a confirmed match.
        bool partial = !normal && queued && Enumerable.Range(60, 5).Count(y =>
            WeekendVision.Share(rgba, new(421, y, 409, 1), static p => WeekendVision.Minimum(p) > 216, step: 2) >= .75) >= 2 &&
            (visibleJump || slide is { } low && BrightControl(low) ||
                BrightControl(new(1090, 630)) && BrightControl(new(190, 630)));
        if (normal || partial)
        {
            onRope = ropeUp is not null || WeekendRopeTraversal.HasRope(uprightGray);
            page = Page.Battle;
            return;
        }

        bool BrightControl(ScreenPoint point) => WeekendVision.Share(rgba, new(point.X - 24, point.Y - 24, 48, 48),
            static p => WeekendVision.Minimum(p) > 195, step: 2) >= .10;
        if (reader.OptionalBrawl("relay-title") is not null && reader.OptionalBrawl("relay-skip") is { } skip)
            (page, action) = (Page.Relay, skip);
        else if (reader.OptionalBrawl("trail-finish") is not null && reader.OptionalBrawl("trail-return") is { } back)
            (page, action) = (Page.Trail, back);
        else if (Match("match-title") is not null && Match("match-confirm") is { } accept)
            (page, action) = (Page.MatchConfirm, accept);
        else if (pendingCard is not null && reader.OptionalBrawl("deck-timer", dimmed: true) is not null &&
            reader.OptionalBrawl("equip-card") is { } equip)
            (page, action) = (Page.CardDetail, equip);
        else if (reader.OptionalBrawl("deck") is { } deck)
        {
            page = Page.Deck;
            deckFree = DeckSlots.Count(x => reader.OptionalBrawl("deck-empty", new(x - 28, 291, 56, 56)) is not null);
            if (deckFree > 0 && Math.Abs(deck.X - 637) <= 10)
            {
                foreach (var (id, name) in CardPriority)
                    if (reader.OptionalBrawl("card-" + id) is { } tile && CardColumns.Any(x => Math.Abs(x - tile.X) <= 12))
                    {
                        (deckCard, action) = (name, new(tile.X, 559));
                        break;
                    }
                if (action is null)
                    foreach (int x in CardColumns)
                        if (WeekendVision.Share(rgba, new(x - 36, 508, 72, 22),
                                static p => p.Item2 >= 180 && p.Item1 >= 145, step: 3) >= .75)
                        {
                            (deckCard, action) = ("可装备卡牌", new(x, 559));
                            break;
                        }
            }
        }
        else if (reader.OptionalBrawl("prepare") is not null)
            page = Page.Prepare;
        else if (reader.OptionalBrawl("queue") is not null)
            page = Page.Queue;
        else if (Match("battle-end") is not null && Match("end-continue") is { } afterFade)
            (page, action) = (Page.BattleEnd, afterFade);
        // The same white label sits on a different colored map preview at each settlement.
        else if (reader.Match("weekend-brawl/result-points", dimmed: true) is { } label && Match("result-confirm") is { } done)
            (page, action, pointsLabel) = (Page.Result, done, label);
        else if (reader.BrawlStart() is { } play)
        {
            (page, action) = (Page.Lobby, play);
            chestHelp = reader.OptionalBrawl("chest-help");
            if (reader.OptionalBrawl("chest-ready") is { } chest &&
                WeekendVision.Share(rgba, new(chest.X + 20, chest.Y - 55, 43, 32),
                    static p => p.Item0 >= 190 && p.Item0 - p.Item1 >= 87 && p.Item0 - p.Item2 >= 87,
                    step: 2) >= .15)
                claimChest = chest;
        }
        else if (!queued && reader.BrawlIntro() is { } enter)
            (page, action) = (Page.Intro, enter);
        else if (!queued && reader.IsHall())
            (page, action) = (Page.Hall, Match("hall-card") is { } card ? new(card.X, 390) : null);
        else if (!queued && reader.IsLoginHome(allowDailyVariant: true))
            (page, action) = (Page.Home, new GameScreen(frame, GameScene.Home).Find(GameControl.OpenGatheringHall));
    }

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        if (Completion.IsCompleted || Parked) return;
        DateTimeOffset wall = clock?.Invoke() ?? DateTimeOffset.UtcNow;
        DateOnly today = DailyProgress.GameDay(wall);
        matches.ResetForDay(today);
        if (rewardsDay != today)
        {
            rewardsDay = today;
            chestProgress = null;
            checkChests = true;
        }
        long now = progressClock?.Invoke() ?? Qpc.Now;
        if (generation != frame.Generation)
        {
            generation = frame.Generation;
            ninjutsu.Reset();
            request = null;
            if (lastProgress == 0) lastProgress = now;
        }
        if (previous != page)
        {
            if (previous == Page.Battle) movement.Stop(frame, touch);
            if (page != Page.Unknown) lastProgress = now;
            if (page is Page.Queue or Page.MatchConfirm or Page.Prepare or Page.Deck or Page.Shop) queued = true;
            if (page == Page.Shop) status("忍界乱斗已识别卡片商店。");
            if (page is Page.MatchConfirm or Page.BattleEnd or Page.Result or Page.Lobby)
            {
                rope.Reset();
                ropeSeenAt = 0;
            }
            if (page == Page.Deck) checkedStrength = false;
            if (nextRoundWaitUntil != 0 && page is Page.Queue or Page.MatchConfirm or Page.Prepare or Page.Deck or Page.Battle)
            {
                if (currentStageScored) status("忍界乱斗已识别下一战场，继续本场。");
                currentStageScored = false;
            }
            if (page == Page.Unknown && previous == Page.Result && nextRoundWaitUntil > now)
                status("忍界乱斗已确认本战场结算，等待下一战场或大厅。");
            if (page == Page.Battle)
            {
                nextRoundWaitUntil = 0;
                currentStageScored = false;
                avoidance.Reset();
                dodgeUntil = nextSkill = nextCard = 0;
                Array.Clear(cardRetryAt);
                cardUse = null;
                ninjutsu.Reset();
                pendingCard = null;
            }
            request = null;
            nextTap = 0;
            previous = page;
            touch.ChangeScene(frame);
            return;
        }
        if (page == Page.Battle)
        {
            if (!enteredBattle) status("忍界乱斗已进入战场。");
            enteredBattle = queued = true;
            lastProgress = now;
            if (shopUnseen == 0) shopUnseen = now;
            if (now - shopUnseen >= Qpc.Milliseconds(900)) shopPurchase = null;
            Fight(frame, touch, now);
            return;
        }
        if (!yielding && !queued && !IsOpen(wall)) { completion.TrySetResult(); return; }
        if (now < nextTap) return;
        if (yielding)
        {
            if (page == Page.Home) Parked = true;
            else if (now - lastProgress > Qpc.Milliseconds(35_000))
                throw new TimeoutException("忍界乱斗让出调度时未确认返回主页。");
            else if (page is Page.Hall or Page.Lobby)
                Tap(new(50, 45));
            else if (page == Page.Intro && reader.IsBrawlIntroPage())
                Tap(new(65, 55));
            return;
        }
        // After settlement the client can display scenery without controls for several minutes.
        // Keep this match's state, and wait for a known page without sending any input to the scenery.
        bool nextRoundPending = nextRoundWaitUntil != 0 &&
            page is Page.Unknown or Page.Queue or Page.MatchConfirm or Page.Prepare or Page.Deck;
        if (now - lastProgress > Qpc.Milliseconds(queued ? 120_000 : 35_000))
        {
            if (!nextRoundPending)
                throw new TimeoutException(page == Page.Result ? "忍界乱斗未确认宝箱积分，保留结算。" : "未确认忍界乱斗页面进度。");
            if (now >= nextRoundWaitUntil)
                throw new TimeoutException("忍界乱斗结算后未确认下一战场或大厅。");
        }

        switch (page)
        {
            case Page.Home:
                if (handoffRequested) { Parked = true; break; }
                Tap(action);
                break;
            case Page.Intro:
                Tap(action);
                break;
            case Page.Hall:
                if (handoffRequested)
                {
                    if (Tap(new(50, 45))) yielding = true;
                }
                else if (action.HasValue) Tap(action);
                else if (swipes < 3 && new GameScreen(frame, GameScene.Hall).BrowseHall(touch, moveLeft: true))
                {
                    swipes++;
                    nextTap = now + Qpc.Milliseconds(1500);
                }
                break;
            case Page.MatchConfirm:
            case Page.Relay:
            case Page.Trail:
            case Page.BattleEnd:
            case Page.ChestReward:
                Tap(action);
                break;
            case Page.ChestHelp:
                if (ReadRegion(ChestCounts, "weekend-brawl-chests") is { Error: null } earned &&
                    ShopNumber(earned.Words, evidence, bgra, new(143, 0, 52, 45)) is >= 0 and <= 3 and { } pointBoxes &&
                    ShopNumber(earned.Words, evidence, bgra, new(143, 237, 52, 48)) is >= 0 and <= 1 and { } silverBoxes)
                {
                    if (chestProgress != (pointBoxes, silverBoxes))
                        status($"忍界乱斗日常进度，积分宝箱 {pointBoxes}/3，银箱 {silverBoxes}/1。");
                    chestProgress = (pointBoxes, silverBoxes);
                    checkChests = false;
                    Tap(action);
                }
                else if (now - lastProgress >= Qpc.Milliseconds(2400))
                {
                    checkChests = false;
                    Tap(action);
                }
                break;
            case Page.Deck:
                if (pendingCard is not null && deckFree < selectedFrom)
                {
                    status($"忍界乱斗已核对卡牌装备，当前 {3 - deckFree}/3。");
                    pendingCard = null;
                }
                if (pendingCard is not null && now >= cardDeadline) pendingCard = null;
                if (pendingCard is null && deckFree > 0 && deckCard != "强壮" && !checkedStrength)
                {
                    var names = ReadRegion(DeckNames, "weekend-brawl-deck");
                    if (names is null && now - lastProgress < Qpc.Milliseconds(950)) return;
                    checkedStrength = true;
                    if (names is { Error: null } verified &&
                        OcrLabels.FindStable(verified.Words, evidence, bgra, "(?:高级)?强[壮壯]",
                            new(0, 0, DeckNames.Width, DeckNames.Height)) is { } strength &&
                        CardColumns.Any(x => Math.Abs(x - (strength.Center.X + DeckNames.X)) <= 13))
                        (deckCard, action) = ("强壮", new(strength.Center.X + DeckNames.X, 559));
                }
                if (pendingCard is null && deckFree > 0 && deckCard is not null && Tap(action))
                {
                    pendingCard = deckCard;
                    selectedFrom = deckFree;
                    cardDeadline = now + Qpc.Milliseconds(3200);
                }
                break;
            case Page.CardDetail:
                if (now < cardDeadline) Tap(action, waitMs: 500);
                else pendingCard = null;
                break;
            case Page.Shop:
                shopUnseen = 0;
                var available = ShopOffers(rgba);
                if (shopPurchase is { } purchase)
                {
                    long age = frame.CapturedAt - purchase.At;
                    bool sameOffer(int x) => Math.Abs(x - purchase.X) <= 23;
                    if (age >= Qpc.Milliseconds(100) && purchase.Pressed is { IsCompletedSuccessfully: true, Result: true } &&
                        !available.Any(sameOffer))
                    {
                        status($"忍界乱斗商店已核对购买{purchase.Name}，该卡已不可购买。");
                    }
                    else if (age >= Qpc.Milliseconds(480))
                    {
                        // One rejected purchase must not block the remaining gold badges.
                        var otherOffers = available.Where(x => !sameOffer(x)).ToArray();
                        if (otherOffers.Length != 0) available = otherOffers;
                    }
                    else if (purchase.Pressed is not { IsCompletedSuccessfully: true, Result: false })
                        break;
                    shopPurchase = null;
                }
                if (available.Length == 0) break;
                var offer = ChooseShopOffer(available);
                var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (new GameScreen(frame, GameScene.Unknown).TapAt(new(offer.X, 360), touch, holdMs: 55, pressed: receipt))
                {
                    shopPurchase = (offer.Name, offer.X, frame.CapturedAt, receipt.Task);
                    status($"忍界乱斗商店已按可购买标记提交购买{offer.Name}。");
                }
                break;
            case Page.Result:
                if (!currentStageScored && pointsLabel is { } label)
                {
                    var area = new Rect(label.X + 44, label.Y - 24, Math.Min(275, FrameLoop.Width - label.X - 44), 48);
                    if (Read(area, @"\+?[0-9]{1,4}") is not { } text ||
                        !int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int points)) return;
                    status($"忍界乱斗本战场宝箱积分 +{points}。");
                    currentStageScored = confirmedResult = queued = true;
                    nextRoundWaitUntil = 0;
                }
                if (currentStageScored && Tap(action))
                {
                    // Same result can remain visible after tapping, so don't renew its deadline on every frame.
                    if (nextRoundWaitUntil == 0) nextRoundWaitUntil = now + Qpc.Milliseconds(360_000);
                }
                break;
            case Page.Lobby:
                if (queued)
                {
                    if (enteredBattle && !confirmedResult)
                        throw new InvalidOperationException("忍界乱斗回到大厅前未确认结算，未计入场次。");
                    if (confirmedResult)
                    {
                        matches.Record();
                        matchFinished();
                        checkChests = chestProgress != (3, 1);
                        status($"忍界乱斗已核对本场结算，本次已确认 {matches.Completed} 场。");
                    }
                    queued = enteredBattle = confirmedResult = currentStageScored = false;
                    nextRoundWaitUntil = 0;
                    pendingCard = null;
                }
                if (!IsOpen(wall) || target is { } limit && matches.Completed >= limit)
                {
                    completion.TrySetResult();
                    return;
                }
                if (handoffRequested)
                {
                    if (Tap(new(50, 45))) yielding = true;
                    return;
                }
                if (claimChest is { } reward && Tap(reward, 1100)) return;
                if (checkChests && chestHelp is { } details && Tap(details)) return;
                if (RewardGoalMet(mode, chestProgress))
                {
                    completion.TrySetResult();
                    return;
                }
                if (Tap(action, waitMs: 5000)) queued = true;
                break;
        }

        bool Tap(ScreenPoint? point, int waitMs = 750)
        {
            if (point is not { } p || !new GameScreen(frame, GameScene.Unknown).TapAt(p, touch)) return false;
            nextTap = now + Qpc.Milliseconds(waitMs);
            return true;
        }

        string? Read(Rect area, string pattern)
        {
            if (ReadRegion(area, "weekend-brawl-number") is not { } result) return null;
            if (result.Error is { } error) throw new InvalidOperationException("读取忍界乱斗积分失败。", error);
            return OcrLabels.FindStable(result.Words, evidence, bgra, pattern, new(0, 0, area.Width, area.Height))?.Text;
        }

        OcrQueue.Result? ReadRegion(Rect area, string region)
        {
            using var crop = new Mat(rgba, area);
            Cv2.CvtColor(crop, bgra, ColorConversionCodes.RGBA2BGRA);
            var result = ocr.TakeConfirmed(frame, item => request == item.Frame && item.Region == region);
            if (result is not null)
            {
                request = null;
                return result;
            }
            if (request is { } sent && ocr.RequestExpired(sent, now, 1200)) request = null;
            if (request is null)
            {
                bgra.CopyTo(evidence);
                ocr.Submit(frame, region, bgra);
                request = frame;
            }
            return null;
        }
    }

    internal static int[] ShopOffers(Mat rgba)
    {
        // Purchasable tiles have an orange fish badge. Grey badges have no saturated component.
        const int left = 170, top = 225;
        using var strip = new Mat(rgba, new Rect(left, top, 870, 60));
        using var bgr = strip.CvtColor(ColorConversionCodes.RGBA2BGR);
        using var hsv = bgr.CvtColor(ColorConversionCodes.BGR2HSV);
        using var gold = new Mat();
        Cv2.InRange(hsv, new Scalar(10, 130, 150), new Scalar(38, 255, 255), gold);
        Cv2.FindContours(gold, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        return contours.Where(c => Cv2.ContourArea(c) >= 570).Select(Cv2.BoundingRect)
            .Where(box => box.Width is >= 28 and <= 51 && box.Height is >= 40 and <= 54 && box.Y is >= 7 and <= 26)
            .Select(box => left + box.X + box.Width / 2 + 78).Order().ToArray();
    }

    private static int? ShopNumber(OcrQueue.Word[] words, Mat evidence, Mat current, Rect area) =>
        OcrLabels.FindStable(words, evidence, current, @"^[0-9]{1,4}$", area) is { } value &&
            int.TryParse(value.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int confirmed) ? confirmed : null;

    private (string Name, int X) ChooseShopOffer(int[] available)
    {
        foreach (var (id, name) in ShopCardIcons)
            foreach (int x in available)
            {
                Rect icon = new(x - 52, 310, 104, 103);
                string key = "shop-card-" + id;
                if ((reader.OptionalBrawl(key, icon, dimmed: true) ?? reader.OptionalBrawl(key + "-large", icon, dimmed: true) ??
                    reader.OptionalBrawl(key + "-small", icon, dimmed: true)) is not null) return (name, x);
            }
        return ("可购买卡牌", available[0]);
    }

    private void Fight(FrameStamp frame, TouchLoop touch, long now)
    {
        var screen = new GameScreen(frame, GameScene.Battle);
        if (onRope)
        {
            ropeSeenAt = now;
            movement.Stop(frame, touch);
            if (uprightGray is { } gray && rope.Hop(frame, gray, avoidance.ReadPlayer(rgba), touch, now) && now >= nextDodgeReport)
            {
                status("忍界乱斗识别到绳索，已停止下翻并提交向上脱困。");
                nextDodgeReport = now + Qpc.Milliseconds(1500);
            }
        }
        else if (ropeSeenAt != 0 && now - ropeSeenAt < Qpc.Milliseconds(350))
            movement.Stop(frame, touch);
        else if (now >= dodgeUntil && avoidance.Dodge(rgba, [], frame.CapturedAt, uprightGray) is { } dodge)
        {
            movement.Stop(frame, touch);
            bool doubleJump = avoidance.LastDodge is "pit" or "spike";
            bool submitted = doubleJump ? touch.Submit(new(frame, now, now + Qpc.Milliseconds(200), 5, false,
                [Jump(0), Jump(160)])) : screen.TapAt(dodge, touch, finger: 5, holdMs: 35);
            if (submitted)
            {
                dodgeUntil = now + Qpc.Milliseconds(doubleJump ? 320 : 300);
                if (now >= nextDodgeReport)
                {
                    status(avoidance.LastDodge switch
                    {
                        "pit" => "忍界乱斗识别到前方断面，已提交两段跳。",
                        "spike" => "忍界乱斗识别到地刺，已提交两段跳。",
                        _ => "忍界乱斗识别到近身墙面，已提交跳跃脱困。"
                    });
                    nextDodgeReport = now + Qpc.Milliseconds(1500);
                }
            }

            TouchStep Jump(int offset) => new(dodge.X, dodge.Y, now + Qpc.Milliseconds(offset),
                now + Qpc.Milliseconds(offset + 18), now + Qpc.Milliseconds(offset + 35), offset == 0);
        }
        else if (now >= dodgeUntil)
        {
            // Let the character auto-run up to the obstacle without spending a jump early.
            if (avoidance.BrawlHazardAhead) movement.Stop(frame, touch);
            else movement.RaceSkate(frame, touch);
        }
        var (ready, followUp) = skillReader.ReadButtons(rgba, onRope, frameGray: uprightGray);
        var stage = ninjutsu.UsesHudFollowUp ? ValidNinjutsu(rgba, followUp) : null;
        var primary = stage is null
            ? ValidNinjutsu(rgba, ready) ?? ReadNinjutsu(rgba) ?? ValidNinjutsu(rgba, ninjutsu.ReadLowerPepper(rgba))
            : null;
        ninjutsu.Update(screen, touch, primary, stage, rgba, status: status);
        if (now >= nextSkill)
        {
            var weapon = TeamBattleHud.Ready(rgba, oni: false, 6) ?? TeamBattleHud.Ready(rgba, oni: false, 7);
            bool expanded = Enumerable.Range(0, 3).Any(i => CardReady(rgba, i) is not null || CardReady(rgba, i + 6) is not null);
            int row = expanded ? 6 : 3;
            // Like the race toolbar, a valid press is ignored by the game while a skill is cooling down.
            // Charged cards have their own press/consume checks below.
            var steps = ImmutableArray.CreateBuilder<TouchStep>(4);
            long until = frame.CapturedAt + Qpc.Milliseconds(200);
            if (weapon is { } point) Add(point);
            for (int slot = row; slot < row + 3; slot++)
                if (CardReady(rgba, slot) is null) Add(CardPosition(slot));
            if (steps.Count > 0 && touch.Submit(new(frame, now, until, 4, false, steps.ToImmutable())))
                nextSkill = now + Qpc.Milliseconds(600);

            bool Add(ScreenPoint button)
            {
                long due = now + Qpc.Milliseconds(42 * steps.Count);
                long up = due + Qpc.Milliseconds(34);
                if (up > until) return false;
                steps.Add(new(button.X, button.Y, due, due + Qpc.Milliseconds(13), up, steps.Count == 0));
                return true;
            }
        }
        if (cardUse is { } use)
        {
            ulong? after = CardReady(rgba, use.Slot);
            if (use.Pressed.IsCompletedSuccessfully && use.Pressed.Result && now - use.At >= Qpc.Milliseconds(180) &&
                (after is null || BitOperations.PopCount(after.Value ^ use.Badge) >= 6))
            {
                status($"忍界乱斗卡牌槽 {use.Slot + 1} 已从就绪变为冷却或消耗。");
                cardUse = null;
            }
            else if (use.Pressed.IsCompletedSuccessfully && !use.Pressed.Result || now - use.At >= Qpc.Milliseconds(700))
                cardUse = null;
        }
        if (cardUse is not null || now < nextCard) return;
        for (int slot = 0; slot < cardRetryAt.Length; slot++)
        {
            if (now < cardRetryAt[slot] || CardReady(rgba, slot) is not { } badge) continue;
            var pressed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!screen.TapAt(CardPosition(slot), touch, finger: 3, holdMs: 45, pressed: pressed)) continue;
            cardUse = (slot, badge, now, pressed.Task);
            cardRetryAt[slot] = now + Qpc.Milliseconds(380);
            nextCard = now + Qpc.Milliseconds(140);
            break;
        }
    }

    internal static ScreenPoint? ReadNinjutsu(Mat rgba)
    {
        if ((AbyssVision.IsFullFamilyGauge(rgba, 64, 68, 50) ||
            BattleNinjutsuReader.HasBrawlBlueCharge(rgba, new(64, 68))) && ValidNinjutsu(rgba, new(64, 68)) is { } upper)
            return upper;
        if ((AbyssVision.IsFullFamilyGauge(rgba, 64, 362, 50) ||
            BattleNinjutsuReader.HasBrawlBlueCharge(rgba, new(64, 362))) && ValidNinjutsu(rgba, new(64, 362)) is { } lower)
            return lower;
        return null;
    }

    private static ScreenPoint? ValidNinjutsu(Mat rgba, ScreenPoint? button)
    {
        // The middle portrait switches styles. Never allow a cast there or on a sealed icon.
        if (button is not { X: >= 22 and <= 128 } point || point.Y is not (>= 32 and <= 110 or >= 280 and <= 412))
            return null;
        return BattleNinjutsuReader.IsSealed(rgba, point) ? null : point;
    }

    internal static ulong? CardReady(Mat frame, int slot)
    {
        // The current brawl uses a black charge badge below and right of a usable card.
        // A cooldown digit is centered in the card. It has no such badge.
        var (x, y) = CardPosition(slot);
        int bx = x + 34, by = y + 34;
        int border = 0;
        foreach (var (dx, dy) in BadgeBorder)
            if (WeekendVision.Maximum(frame.At<Vec4b>(by + dy, bx + dx)) < 75) border++;
        if (border >= 6 && WeekendVision.Share(frame, new(x - 22, y - 25, 44, 38),
                static p => WeekendVision.Maximum(p) >= 110 && WeekendVision.Maximum(p) - WeekendVision.Minimum(p) >= 45,
                step: 3) >= .17)
        {
            ulong glyph = 0;
            for (int i = 0; i < 64; i++)
                if (WeekendVision.Minimum(frame.At<Vec4b>(by + i / 8 * 2 - 8, bx + i % 8 * 2 - 8)) >= 182)
                    glyph |= 1UL << i;
            if (BitOperations.PopCount(glyph) is >= 4 and <= 37) return glyph;
        }
        return null;
    }

    private static ScreenPoint CardPosition(int slot) => new(522 + slot % 3 * 112, 568 + slot / 3 * 50);

    private static readonly (int X, int Y)[] BadgeBorder =
        [(-12, 0), (12, 0), (0, -12), (0, 12), (-8, -8), (8, -8), (-8, 8), (8, 8)];

    public void Dispose()
    {
        avoidance.Dispose();
        rope.Dispose();
        reader.Dispose();
        skillReader.Dispose();
        ninjutsu.Dispose();
        if (ownsModels) models?.Dispose();
        evidence.Dispose();
        bgra.Dispose();
        rgba.Dispose();
    }
}
