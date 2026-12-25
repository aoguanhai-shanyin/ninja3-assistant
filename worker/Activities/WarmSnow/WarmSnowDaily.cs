using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class WarmSnowDaily(string assets, Action<string> status, bool exploreAfterDaily = false,
    Func<DateTimeOffset>? clock = null) : IActivity, IDeferredActivityHandoff, IInvitationResume
{
    public static IActivity Create(string assets, Action<string> status, bool explore) =>
        new WarmSnowDaily(assets, status, explore);

    private readonly GameScreenReader reader = new(assets, navigation: true, warmSnow: true);
    private readonly WarmSnowCombat combat = new(assets);
    private readonly WarmSnowRopeDodge dodge = new();
    private readonly WarmSnowClaimFlow claims = new();
    private readonly WarmSnowSafeRoom safeRoom = new();
    private readonly VerifiedPageWait<WarmSnowPanel> pageWait = new();
    private string? stalledAt;
    private WarmSnowTalentFlow? talents;
    private bool settledForTalents;
    private readonly Mat rgba = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ActivityHandoff handoff = new();
    private WarmSnowDailyPage page;
    private WarmSnowRunPage run;
    private WarmSnowBattleControls? controls;
    private long nextAction, nextGroundDodgeAt, started, lastTransition, generation, lastBattle;
    private long awaitingSince;
    private Task<bool>? pending;
    private WarmSnowRunPage? pendingPortal;
    private bool pendingRoomMenu;
    private long roomMenuDeadline;
    private WarmSnowClaimAction pendingClaim;
    private const string UnknownState = "加载或未知";
    private string previous = "", lastConfirmedState = "";
    private bool readTasks = true, leaving, solved, visitHadBattle, checkReachedSafeRoom, portalIssued, schoolSelected;
    private bool pickBare, bareBook, verifyEquippedRelic, resultCounted, difficultyVerified;
    private int? relics, kills;
    private bool relicTaskClaimed, killTaskClaimed;
    private int relicOpportunities, killOpportunities;
    private int moveSteps, rooms, rounds, relicProbes, blankPortalTries;
    private bool inspectedRelic, approachedRestStatue, pendingRestStatue;
    private string? deferred;

    public Task Completion => completion.Task;
    public int CaptureRate => FrameLoop.MenuRate;
    public CaptureContext CaptureMode => controls is not null || lastBattle > 0 &&
        (Qpc.Now - lastBattle < Qpc.Milliseconds(3_000) || combat.AwaitingVisibleBranch(Qpc.Now))
        ? CaptureContext.Combat : pageWait.Active && Qpc.Now < nextAction
            ? CaptureContext.Responsive : CaptureContext.Work;
    public bool Parked => handoff.Parked;
    public bool IsExtra => false;
    public void RequestHandoff(bool requested) => handoff.Requested = requested;
    public void Resume()
    {
        handoff.Reset();
        readTasks = !exploreAfterDaily || !solved;
        lastTransition = Qpc.Now;
    }

    public bool RecognizesOwnScene => controls is not null || run.Stage != WarmSnowRunStage.Unknown ||
        page.Panel is not (WarmSnowPanel.Unknown or WarmSnowPanel.Home or WarmSnowPanel.Hall);

    public void ResumeAfterInvitation(long elapsed)
    {
        // Preserve room progress, claims and portal intent. The next input generation
        // already clears outstanding presses and combat plans.
        if (started != 0) started += elapsed;
        lastTransition = Qpc.Now;
        lastBattle = nextAction = nextGroundDodgeAt = 0;
    }

    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        GameScreenReader.CopyUpright(pixels, rgba);
        (page, controls, run) = reader.ReadWarmSnowFrame(rgba, relics, kills,
            bareBook && relics == 3, preferCombat: lastBattle != 0 || portalIssued, explore: exploreAfterDaily,
            skipRoomRelic: exploreAfterDaily && (inspectedRelic || relicProbes >= 3), skipBlankPortal: blankPortalTries >= 2,
            difficultyVerified: difficultyVerified);
        bool pendingDaily = !exploreAfterDaily && !readTasks && !solved && WarmSnowSafeRoom.HasPendingDaily(relics, kills);
        if (run.Stage == WarmSnowRunStage.SafeRoom)
            run = WarmSnowSafeRoom.Resolve(reader, rgba, run, exploreAfterDaily, pendingDaily);
        else if (pendingDaily && run.Stage == WarmSnowRunStage.Unknown && page.Panel == WarmSnowPanel.Unknown && controls is null)
            run = WarmSnowSafeRoom.ChapterConfirmation(reader);
        // A resumed daily can have only an unlabelled door at the screen edge.
        // Prefer all regular room targets and require the actual daily readback.
        // A confirmed approach can expose the door without hiding the statue.
        bool byStatue = pendingDaily && approachedRestStatue;
        if (!exploreAfterDaily && !readTasks && blankPortalTries < 2 && run.Exit is not null &&
            (run.Stage == WarmSnowRunStage.SafeRoom || byStatue && run.Stage == WarmSnowRunStage.RestStatueApproach) &&
            (byStatue || safeRoom.CanUseDailyPortal(relics, kills, relicTaskClaimed, killTaskClaimed)) &&
            WarmSnowUnlabelledPortal.Read(rgba) is { } door)
            run = new(WarmSnowRunStage.Portal, door, run.Exit, Unlabelled: true);
    }

    public void Decide(FrameStamp frame, TouchLoop touch) => Decide(frame, touch, Qpc.Now);

    internal void Decide(FrameStamp frame, TouchLoop touch, long now)
    {
        if (completion.Task.IsCompleted || Parked) return;
        if (page.Panel == WarmSnowPanel.Maintenance)
        {
            completion.TrySetException(new ActivityMaintenanceException());
            return;
        }
        if (started == 0) lastTransition = started = now;
        if (generation != frame.Generation)
        {
            generation = frame.Generation;
            pageWait.Reset();
            pending = null;
            pendingPortal = null;
            pendingRoomMenu = false;
            pendingRestStatue = false;
            pendingClaim = WarmSnowClaimAction.None;
            claims.Reset();
            combat.Stop(frame, touch);
            dodge.Stop(frame, touch);
        }
        if (pending is { IsCompleted: false } && now - awaitingSince < Qpc.Milliseconds(1200)) return;
        if (pending is not null)
        {
            if (pending.IsCompletedSuccessfully && pending.Result)
            {
                claims.ConfirmDispatch(pendingClaim, now);
                if (pendingPortal is { } portal)
                {
                    portalIssued = true;
                    if (portal.Unlabelled) blankPortalTries++;
                    rooms++;
                }
                // The server can take over 30 s to open inventory before a temporary
                // exit. Allow one bounded wait only for a dispatched recovery tap.
                if (pendingRoomMenu && roomMenuDeadline == 0)
                    roomMenuDeadline = awaitingSince + Qpc.Milliseconds(45_000);
                if (pendingRestStatue)
                {
                    approachedRestStatue = true;
                    blankPortalTries = 0;
                }
            }
            pending = null;
            pendingPortal = null;
            pendingRoomMenu = false;
            pendingRestStatue = false;
            pendingClaim = WarmSnowClaimAction.None;
        }

        string state = controls is not null ? "战斗" : page.Panel != WarmSnowPanel.Unknown ?
            page.Panel.ToString() : run.Stage == WarmSnowRunStage.Unknown ? UnknownState : run.Stage.ToString();
        bool transitioned = ConfirmTransition(state, ref lastConfirmedState);
        if (transitioned) lastTransition = now;
        if (state != previous)
        {
            previous = state;
            status("雪落忍界：" + state);
        }
        bool eventOpen = WarmSnowDailyPage.IsOpen(clock?.Invoke() ?? DateTimeOffset.UtcNow);
        if (!eventOpen || BudgetReached(now - started, rooms, rounds, exploreAfterDaily))
            deferred ??= "雪落忍界已到本次验证上限或活动结束，保留未完成日常。";
        else if (stalledAt == UnknownState && !handoff.Returning && !leaving &&
            (controls is not null || transitioned && (page.Panel == WarmSnowPanel.RunResults ||
                run.Stage is WarmSnowRunStage.Chest or WarmSnowRunStage.BookLoot or WarmSnowRunStage.RelicLoot or WarmSnowRunStage.Portal)))
        {
            // A late battle HUD or new loot before the hard timeout supersedes the pending
            // unknown-screen exit. Revisiting an unchanged safe room or the menus does not.
            stalledAt = deferred = null;
            status($"恢复成功 · 雪落忍界 · 重新确认本局进度（{state}），继续探索。");
        }
        if (deferred is null && !handoff.Returning && safeRoom.ConfirmProgress(page, run, controls is not null))
            status($"恢复成功 · 雪落忍界 · 续跑后已确认新的进展（{state}）。");
        if (controls is not null && now - lastTransition > Qpc.Milliseconds(660_000))
        {
            combat.Stop(frame, touch);
            dodge.Stop(frame, touch);
            completion.TrySetException(new ActivityDeferredTodayException("雪落单场未出现结算，保留现场。"));
            return;
        }
        if (controls is { } hud)
        {
            pageWait.Reset();
            visitHadBattle = true;
            inspectedRelic = approachedRestStatue = false;
            relicProbes = blankPortalTries = 0;
            lastBattle = now;
            var active = new GameScreen(frame, GameScene.Battle);
            dodge.Update(active, touch, rgba, hud);
            if (dodge.Submitted != WarmSnowRopeDodge.Threat.None)
                status($"雪落忍界：已提交{(hud.BelowRope ? "上翻" : "下翻")}躲避（{(dodge.Submitted == WarmSnowRopeDodge.Threat.Beam ? "横向光束" : "红色飞弹")}）。");
            combat.Decide(active, touch, rgba, hud, status);
            if (!hud.OnRope && now >= nextGroundDodgeAt)
            {
                nextGroundDodgeAt = now + Qpc.Milliseconds(210);
                var cue = new Rect(429, 445, 130, 76);
                if (GapAhead(rgba) || WeekendVision.Share(rgba, cue, static p =>
                        p.Item0 > 185 && p.Item1 is > 75 and < 205 && p.Item2 < 85, step: 2) > .026)
                    active.TapAt(hud.Right, touch, finger: 2, holdMs: 40);
            }
            return;
        }
        // A character's cast animation temporarily covers the movement HUD.
        // Keep only its validated branch controller active; never send navigation
        // or weapon touches on an unconfirmed frame.
        if (lastBattle > 0 && run.Stage == WarmSnowRunStage.Unknown && page.Panel == WarmSnowPanel.Unknown &&
            combat.AwaitingVisibleBranch(now))
        {
            combat.ContinueVisibleBranch(new GameScreen(frame, GameScene.Battle), touch, rgba, status);
            return;
        }
        // While the battle HUD was confirmed, its frames were progress.
        // Start the navigation watchdog from the last active battle frame,
        // not from the first frame of a long fight.
        if (lastBattle > 0)
            lastTransition = Math.Max(lastTransition, lastBattle);
        if (lastBattle > 0 && (run.Stage != WarmSnowRunStage.Unknown || page.Panel != WarmSnowPanel.Unknown ||
            now - lastBattle > Qpc.Milliseconds(3_000)))
        {
            combat.Stop(frame, touch);
            dodge.Stop(frame, touch);
            lastBattle = 0;
        }

        if (deferred is null && now - lastTransition > Qpc.Milliseconds(69_000))
        {
            deferred = $"雪落忍界卡在 {state}，未确认下一步。";
            stalledAt = state;
            status(state == UnknownState ? "自动恢复 · 雪落忍界 · 连续 69 秒未识别画面，等待确认本局进度。" :
                "恢复失败 · 雪落忍界 · " + deferred);
        }
        if (now - lastTransition > Qpc.Milliseconds(90_000) && now >= roomMenuDeadline)
        {
            completion.TrySetException(new ActivityDeferredTodayException(deferred ?? "雪落忍界未确认进度。"));
            return;
        }
        if (now < nextAction && !pageWait.Confirm(frame, page.Panel)) return;
        pageWait.Reset();
        nextAction = 0;

        var claim = claims.Decide(page, now);
        if (claim.Point is { } claimButton)
        {
            Tap(claimButton, 950, claim.Action);
            return;
        }
        if (claims.AwaitingReward) return;

        if (page.Panel == WarmSnowPanel.DailyTasks)
        {
            relics = page.Relics;
            kills = page.Monsters;
            relicTaskClaimed = page.RelicsClaimed;
            killTaskClaimed = page.MonstersClaimed;
            relicOpportunities = killOpportunities = 0;
            bool complete = relicTaskClaimed && killTaskClaimed;
            if (readTasks)
                status($"雪落忍界日常：圣物 {relics?.ToString() ?? "待确认"}/3{(page.RelicsClaimed ? "（已领取）" : "")}，" +
                    $"击杀 {kills?.ToString() ?? "待确认"}/3{(page.MonstersClaimed ? "（已领取）" : "")}。");
            solved |= complete;
            leaving |= LeaveAfterDaily(solved, exploreAfterDaily) || deferred is not null;
            checkReachedSafeRoom = false;
            readTasks = false;
            Tap(page.Close, destination: WarmSnowPanel.Landing);
            return;
        }
        if (page.Panel == WarmSnowPanel.Home)
        {
            if (leaving || handoff.Returning || deferred is not null)
            {
                if (handoff.Returning && !leaving && deferred is null) handoff.ConfirmHome();
                else if (solved && stalledAt is null)
                {
                    if (exploreAfterDaily && deferred is not null) status(deferred);
                    completion.TrySetResult();
                }
                else completion.TrySetException(new ActivityDeferredTodayException(deferred!));
            }
            else Tap(page.Next, destination: WarmSnowPanel.Hall);
            return;
        }

        if (page.Panel is WarmSnowPanel.Landing or WarmSnowPanel.Hall)
        {
            resultCounted = false;
            if (handoff.Requested) handoff.TryBegin();
            if (page.Panel == WarmSnowPanel.Hall)
            {
                bool exit = leaving || handoff.Returning || deferred is not null;
                Tap(exit ? page.Close : page.Next, destination: exit ? WarmSnowPanel.Home : WarmSnowPanel.Landing);
            }
            else
            {
                ScreenPoint? solo = !leaving && !handoff.Returning && deferred is null && eventOpen && !readTasks
                    ? reader.Match("warm-snow/solo") : null;
                var action = WarmSnowReturnFlow.LandingAction(page, readTasks, leaving, handoff.Returning,
                    deferred is not null, eventOpen, solo);
                if (action.HasValue && action == solo)
                {
                    if (Tap(action, 2700)) approachedRestStatue = false;
                }
                else Tap(action, destination: action == page.Close ? WarmSnowPanel.Hall : WarmSnowPanel.DailyTasks);
            }
            return;
        }

        if (page.Panel is WarmSnowPanel.RunResults or WarmSnowPanel.Talents or WarmSnowPanel.RunExitMenu)
        {
            if (page.Panel == WarmSnowPanel.Talents && exploreAfterDaily && settledForTalents &&
                !handoff.Requested && !leaving && deferred is null)
            {
                talents ??= new();
                var action = talents.Next(reader, rgba, status);
                if (action.Kind == WarmSnowTalentFlow.ActionKind.Tap)
                {
                    Tap(action.Point, 650);
                    return;
                }
                if (action.Kind is WarmSnowTalentFlow.ActionKind.ScrollUp or WarmSnowTalentFlow.ActionKind.ScrollDown)
                {
                    bool up = action.Kind == WarmSnowTalentFlow.ActionKind.ScrollUp;
                    if (touch.Swipe(frame, new(429, up ? 126 : 480), new(429, up ? 480 : 126), durationMs: 350))
                        nextAction = now + Qpc.Milliseconds(950);
                    return;
                }
                settledForTalents = false;
                talents = null;
            }
            if (page.Panel == WarmSnowPanel.RunResults)
            {
                if (!resultCounted && (exploreAfterDaily || !readTasks))
                {
                    rounds++;
                    resultCounted = true;
                    settledForTalents = exploreAfterDaily;
                    talents = null;
                    if (exploreAfterDaily) rooms = 0;
                }
                schoolSelected = pickBare = bareBook = difficultyVerified = false;
                moveSteps = 0;
            }
            if (page.Panel == WarmSnowPanel.RunExitMenu && handoff.Requested) handoff.TryBegin();
            readTasks = !exploreAfterDaily || !solved || checkReachedSafeRoom;
            visitHadBattle = false;
            Tap(WarmSnowReturnFlow.FindReturn(page), 1800,
                destination: page.Panel == WarmSnowPanel.RunExitMenu ? WarmSnowPanel.Landing : WarmSnowPanel.Unknown);
            return;
        }

        if (run.Stage == WarmSnowRunStage.Unknown) return;

        if (run.Stage == WarmSnowRunStage.BossConfirm)
        {
            if (handoff.Requested) handoff.TryBegin();
            if (handoff.Returning || deferred is not null)
                Tap(run.Exit);
            else if (portalIssued)
                Tap(run.Point, 2800);
            return;
        }

        // Only hand off after a room is visibly safe, never from a fight.
        if (handoff.Requested) handoff.TryBegin();
        if (visitHadBattle && run.Exit is not null)
        {
            visitHadBattle = false;
            if (!solved)
                checkReachedSafeRoom |= ShouldRecheckProgress(killTaskClaimed, kills, ++killOpportunities);
        }
        if (verifyEquippedRelic && run.Stage is not (WarmSnowRunStage.Equip or WarmSnowRunStage.EmptySlot) && run.Exit is not null)
        {
            verifyEquippedRelic = false;
            if (!solved)
                checkReachedSafeRoom |= ShouldRecheckProgress(relicTaskClaimed, relics, ++relicOpportunities);
        }
        if (!handoff.Returning && run.Stage is WarmSnowRunStage.ClearGuide or WarmSnowRunStage.ClearConfirm)
        {
            Tap(run.Point, run.Stage == WarmSnowRunStage.ClearConfirm ? 2800 : 1400);
            return;
        }
        // Check both rows once before taking an unlabelled exit with relics outstanding.
        if (!readTasks && !leaving && !handoff.Requested && !handoff.Returning && deferred is null &&
            !checkReachedSafeRoom && (exploreAfterDaily || !relicTaskClaimed && blankPortalTries < 2) &&
            safeRoom.TryRecheck(run, now - lastTransition, exploreAfterDaily ? null : rgba))
        {
            checkReachedSafeRoom = true;
            status("自动恢复 · 雪落忍界 · 安全房未确认下一步，暂时离开复查日常后尝试继续本局。");
        }
        if (deferred is not null || handoff.Returning || checkReachedSafeRoom)
        {
            if (Tap(run.Exit, 1600))
                pendingRoomMenu = deferred is not null && run.Stage == WarmSnowRunStage.SafeRoom;
            return;
        }

        if (run.Stage == WarmSnowRunStage.DifficultyKeep)
        {
            // Only the reopened panel's 「保留当前难度」 plus 「细雪」
            // confirms the saved setting; preview or touch delivery is not proof.
            if (Tap(run.Point, 950) && !difficultyVerified)
            {
                difficultyVerified = true;
                moveSteps = 0;
                status("雪落忍界：已确认当前难度为细雪（1/5）。");
            }
            return;
        }
        if (run.Stage is WarmSnowRunStage.DifficultyOpen or WarmSnowRunStage.DifficultyEarlier
            or WarmSnowRunStage.DifficultySelect or WarmSnowRunStage.DifficultyUnknown)
        {
            Tap(run.Point, 950);
            return;
        }

        if ((run.Stage is WarmSnowRunStage.Statue or WarmSnowRunStage.StatueApproach) && schoolSelected)
        {
            Tap(new ScreenPoint(75, 570), 1250);
            return;
        }
        if ((run.Stage is WarmSnowRunStage.TempleWalk or WarmSnowRunStage.StatueApproach or WarmSnowRunStage.DifficultyBacktrack) && ++moveSteps > 24)
        {
            completion.TrySetException(new ActivityDeferredTodayException(difficultyVerified ? "雪落佛堂未找到宗派或出口。" : "雪落佛堂未能确认细雪难度，未开始战斗。"));
            return;
        }
        if (exploreAfterDaily && run.RelicPreview) inspectedRelic = true;
        if (run.Stage == WarmSnowRunStage.SkipLoot && !portalIssued) return;
        if (run.Stage == WarmSnowRunStage.SafeRoom) return;
        if (run.Stage == WarmSnowRunStage.RestStatueApproach && approachedRestStatue) return;
        if (run.Stage == WarmSnowRunStage.Portal)
        {
            // Recognize ran before this frame consumed the previous press receipt.
            if ((!run.Unlabelled || blankPortalTries < 2) && Tap(run.Point, 2100))
                pendingPortal = run;
            return;
        }
        if (Tap(run.Point, run.Stage switch
        {
            WarmSnowRunStage.TempleExit or WarmSnowRunStage.SkipLoot or WarmSnowRunStage.ChapterConfirm => 2900,
            WarmSnowRunStage.EmptySlot or WarmSnowRunStage.Equip or WarmSnowRunStage.Gear when exploreAfterDaily => 680,
            _ => 1150
        }))
        {
            if (run.Stage == WarmSnowRunStage.SchoolSelected)
            {
                schoolSelected = true;
                moveSteps = 0;
            }
            if (run.Stage == WarmSnowRunStage.RestStatueApproach) pendingRestStatue = true;
            if (run.Stage == WarmSnowRunStage.Equip) verifyEquippedRelic = true;
            if (run.Stage == WarmSnowRunStage.RelicLoot) relicProbes++;
            if (run.Stage == WarmSnowRunStage.Chest)
            {
                approachedRestStatue = false;
                inspectedRelic = false;
                relicProbes = blankPortalTries = 0;
            }
            if (run.Stage == WarmSnowRunStage.BookSelect) pickBare = run.BareBook;
            if (run.Stage == WarmSnowRunStage.BookConfirm) { bareBook |= pickBare; pickBare = false; }
            if (run.Stage is WarmSnowRunStage.Chest or WarmSnowRunStage.TempleWalk) portalIssued = false;
        }

        bool Tap(ScreenPoint? point, int interval = 1250, WarmSnowClaimAction action = WarmSnowClaimAction.None,
            WarmSnowPanel destination = WarmSnowPanel.Unknown)
        {
            if (point is not { } target) return false;
            var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!new GameScreen(frame, GameScene.Unknown).TapAt(target, touch, finger: 3, holdMs: 38, pressed: receipt))
                return false;
            pending = receipt.Task;
            if (destination != WarmSnowPanel.Unknown) pageWait.Begin(frame, destination, pending, 38);
            pendingClaim = action;
            awaitingSince = now;
            nextAction = now + Qpc.Milliseconds(interval);
            return true;
        }
    }

    // A short occlusion can hide the current scene; rediscovering that same scene
    // is not forward progress and must not indefinitely postpone recovery.
    internal static bool ConfirmTransition(string state, ref string lastConfirmed)
    {
        if (state == UnknownState || state == lastConfirmed) return false;
        lastConfirmed = state;
        return true;
    }

    // Room/equipment transitions schedule a progress check, but never prove
    // a task increment. Only the actual daily panel is authoritative.
    internal static bool ShouldRecheckProgress(bool claimed, int? lastProgress, int opportunities) =>
        !claimed && opportunities > 0 && (lastProgress is null || lastProgress.Value + opportunities >= 3);

    internal static bool LeaveAfterDaily(bool claimed, bool explore) => claimed && !explore;

    internal static bool BudgetReached(long elapsed, int rooms, int rounds, bool explore) =>
        explore
            ? elapsed > Qpc.Milliseconds(3_600_000) || rooms >= 32 || rounds >= 12
            : elapsed > Qpc.Milliseconds(900_000) || rooms >= 18 || rounds >= 5;

    private static bool GapAhead(Mat pixels)
    {
        // Bright snow beneath the runner with a missing platform just ahead.
        static bool snow(Vec4b p) => p.Item2 > 155 && p.Item1 > 135 && p.Item0 > 130 && p.Item2 - p.Item0 < 70;
        return snow(pixels.At<Vec4b>(518, 347)) && !snow(pixels.At<Vec4b>(518, 470));
    }

    public void Dispose()
    {
        rgba.Dispose();
        combat.Dispose();
        reader.Dispose();
    }
}
