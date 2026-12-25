namespace Ninja3Worker;

internal sealed class ActivityDeferredTodayException(string reason) : Exception(reason);
internal sealed class ActivityMaintenanceException() : Exception("服务器维护，当前功能暂时关闭");

internal interface IActivityCheckpoint
{
    bool CanYield { get; }
    bool Parked { get; }
    bool IsExtra { get; }
    bool YieldToNextDaily => false;
    void ReturnToHome();
    void Resume();
}

// Only an activity with its own positive screen evidence can reclaim a run in place.
internal interface IInvitationResume : IFramePolicy
{
    bool RecognizesOwnScene { get; }
    void ResumeAfterInvitation(long elapsed);
}

// Policies that settle and restart in one decision observe dispatch pressure before
// opening another round. The policy still owns the safe exit and homepage check.
internal interface IDeferredActivityHandoff : IActivityCheckpoint
{
    bool AcceptsHandoffRequest => true;
    bool IActivityCheckpoint.CanYield => false;
    void IActivityCheckpoint.ReturnToHome() => RequestHandoff(true);
    void RequestHandoff(bool requested);
}

// Latches an accepted exit even if the competing task stops being eligible during navigation.
internal sealed class ActivityHandoff
{
    public bool Requested { get; set; }
    public bool Returning { get; private set; }
    public bool Parked { get; private set; }

    public bool TryBegin()
    {
        if (!Requested || Returning) return false;
        Returning = true;
        return true;
    }

    public bool ConfirmHome() => Parked = Returning;

    public void Reset() => Requested = Returning = Parked = false;
}

internal sealed class DailySequence(Action<string> status, long? retryDelay = null,
    Func<DateTimeOffset>? clock = null, TaskMenuNavigation? navigation = null,
    Func<char, DailySequence.Entry>? resumeInvitation = null, bool stayOnline = false,
    Func<DailySequence.Entry>? resumeFamilyBossInvitation = null, int invitationSquad = 0) : IFramePolicy, IDisposable
{
    internal sealed record Entry(IFramePolicy Policy, IDisposable Resources, Task Completion, Action Save,
        Func<DateTimeOffset?>? RecheckAt = null);

    private sealed class Work(string label, Func<Entry?> start, bool extras, Func<bool>? eligible,
        DateTimeOffset? recheckAt, bool checkDailyBeforeOpening, bool afterOtherTasks = false, bool highPriority = false,
        int squad = 0, bool background = false, bool idleObserver = false)
    {
        public string Label { get; } = label;
        public Func<Entry?> Start { get; } = start;
        public bool Extras { get; } = extras;
        public Func<bool>? Eligible { get; } = eligible;
        public bool CheckDailyBeforeOpening { get; } = checkDailyBeforeOpening;
        public bool Periodic { get; init; }
        public bool Multiplayer { get; init; }
        public bool AfterOtherTasks { get; } = afterOtherTasks;
        public bool HighPriority { get; } = highPriority;
        public bool Background { get; } = background || idleObserver;
        public bool IdleObserver { get; } = idleObserver;
        public bool IsPreparation { get; } = label == "深渊备战";
        public bool IsWeekend { get; } = label is "周末活动" or "周末竞速" or "讨伐鬼族";
        public int Squad { get; } = squad;
        public DateOnly? LastAttemptDay { get; set; }
        public long RetryAt { get; set; }
        public long LastRun { get; set; }
        public bool Done { get; set; }
        public DateOnly? DeferredDay { get; set; }
        public DateTimeOffset? MaintenanceUntil { get; set; }
        public DateTimeOffset? RecheckAt { get; set; } = recheckAt;
        public bool WakeupClaimed { get; set; }
        public bool NeedsFirstTimerCheck => Periodic && LastRun == 0 && RecheckAt is null;
        public DateTimeOffset? IdleRecruitAt { get; set; }
        public Entry? Parked { get; set; }
        public bool Interrupted { get; set; }
        public bool RunsAsExtra => Parked?.Policy is IActivityCheckpoint checkpoint ? checkpoint.IsExtra : Extras;
    }

    private readonly List<Work> entries = [];
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Entry? active;
    private Work? current;
    private Task<Entry?>? preparing;
    private Task<(Exception? Error, DateTimeOffset? RecheckAt)>? finishing;
    private long sequence;
    private DateOnly day;
    private Exception? activityError;
    private long navigationWait;
    private Work? navigating;
    private Work? equipping;
    private long idleSquadRetryAt;
    private bool reportedWait;
    private bool hasSeenTaskMenu;
    private bool invitationOverlay;
    private MaintenanceState maintenance;
    private (Work Work, long Since)? interruptedForInvite;
    private FrameStamp? interruptedScene;
    private bool waitingForWork;
    private bool reportedDayComplete;

    public bool Empty => entries.Count == 0 && resumeFamilyBossInvitation is null && resumeInvitation is null;
    private bool OpeningFamilyGuest => preparing is not null && current is not null && current.Start == resumeFamilyBossInvitation;
    public int CaptureRate => OpeningFamilyGuest ? FrameLoop.FullRate : active?.Policy.CaptureRate ?? FrameLoop.MenuRate;
    public CaptureContext CaptureMode => OpeningFamilyGuest || invitationOverlay || maintenance == MaintenanceState.Checking || active is null &&
        (navigation?.HasIncomingInvitation == true || navigation?.ObservingReturn == true)
        ? CaptureContext.Responsive : active?.Policy.CaptureMode ?? CaptureContext.Work;
    public Task Completion => completion.Task;
    internal (string? Label, object? Policy, string? Hint) DiagnosticContext =>
        (current?.Label ?? navigating?.Label ?? equipping?.Label, active?.Policy,
            active is null && (navigating is not null || equipping is not null) ? navigation?.EntryDiagnostic : null);
    internal bool KeepPreparedSquad => current is { Squad: > 0 } work && navigation?.NeedsSquad(work.Squad) == false;
    internal bool CanAcceptFamilyBossInvitation => resumeFamilyBossInvitation is not null && preparing is null && finishing is null &&
        (active?.Policy.CanReceiveBountyInvite == true || active is null && (hasSeenTaskMenu || waitingForWork));

    internal void AcceptFamilyBossInvitation()
    {
        if (!CanAcceptFamilyBossInvitation || resumeFamilyBossInvitation is null) return;
        navigating = null;
        StopEquipping();
        waitingForWork = false;
        if (active is not null)
        {
            current!.Parked = active;
            current.Interrupted = true;
            active = null;
            activityError = null;
        }
        current = new Work("族员家族首领邀请", resumeFamilyBossInvitation, extras: false,
            eligible: null, recheckAt: null, checkDailyBeforeOpening: false);
        preparing = Task.Run<Entry?>(current.Start);
    }

    public bool HasLoginDestination(FrameStamp stamp, ReadOnlySpan<byte> pixels)
    {
        navigation?.Recognize(stamp, pixels);
        return navigation is null || navigation.HasEnteredGame;
    }

    public void WaitForLogin()
    {
        navigating = null;
        navigation?.ResetReturn();
        hasSeenTaskMenu = false;
        StopEquipping();
    }

    public void Add(string label, Func<Entry?> start, bool extras = false, Func<bool>? eligible = null,
        DateTimeOffset? recheckAt = null, bool checkDailyBeforeOpening = false, bool afterOtherTasks = false, bool highPriority = false,
        int squad = 0, bool background = false, bool idleObserver = false, bool periodic = false,
        bool multiplayer = false) =>
        entries.Add(new(label, start, extras, eligible, recheckAt, checkDailyBeforeOpening, afterOtherTasks, highPriority, squad, background, idleObserver)
            { Done = recheckAt is not null, Periodic = periodic, Multiplayer = multiplayer });

    public void AddLongRunning(string label, Func<Entry?> start, bool extras = false, Func<bool>? eligible = null,
        DateTimeOffset? recheckAt = null, bool checkDailyBeforeOpening = false, bool afterOtherTasks = false,
        bool highPriority = false, int squad = 0, bool background = false, bool idleObserver = false, bool periodic = false,
        bool multiplayer = false)
    {
        Add(label, () =>
        {
            Entry? entry = start();
            return entry is null ? null : ValidateLongActivity(entry);
        }, extras, eligible, recheckAt, checkDailyBeforeOpening, afterOtherTasks, highPriority, squad, background, idleObserver, periodic, multiplayer);
    }

    internal void AddPeriodic(DailyProgress progress, PeriodicCheck check, Func<Entry> start)
    {
        string label = check switch
        {
            PeriodicCheck.Village => "忍村试炼",
            PeriodicCheck.Patrol => "通灵兽巡逻",
            PeriodicCheck.FamilyBoss => "家族首领",
            _ => throw new ArgumentOutOfRangeException(nameof(check))
        };
        // Waiting for a self-hosted room must not raise its normal scheduling priority.
        bool familyBoss = check == PeriodicCheck.FamilyBoss;
        DateTimeOffset Now() => clock?.Invoke() ?? DateTimeOffset.UtcNow;
        var due = progress.ReadRecheck(check, Now());
        if (due > Now())
            status($"{label}已记录下次检查时间 {due.Value.ToLocalTime():MM-dd HH:mm:ss}。");
        Add(label, () =>
        {
            var started = DailyProgress.GameDay(Now());
            var entry = check == PeriodicCheck.Patrol ? start() : ValidateLongActivity(start());
            // Finish calls this on the background thread only after the task and its save both succeed.
            return entry with
            {
                RecheckAt = () =>
                {
                    var next = entry.RecheckAt?.Invoke();
                    progress.ConfirmRecheck(check, started, next);
                    return next;
                }
            };
        }, extras: familyBoss, recheckAt: due, periodic: !familyBoss);
    }

    internal static Entry ValidateLongActivity(Entry entry)
    {
        if (entry.Policy is IActivityCheckpoint || entry.Completion.IsCompleted) return entry;
        entry.Resources.Dispose();
        throw new InvalidOperationException("长活动未实现安全交接，跳过启动。");
    }

    public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels)
    {
        invitationOverlay = false;
        maintenance = MaintenanceState.None;
        interruptedScene = null;
        if (active is not { } entry)
        {
            if (waitingForWork)
                navigation?.RecognizeIdleInvitation(stamp, pixels);
            else if (preparing is null && finishing is null)
            {
                navigation?.Recognize(stamp, pixels);
                if (navigation?.HasIncomingInvitation != true) CheckInterruptedScene(stamp, pixels);
            }
            return;
        }
        if (activityError is not null)
            return;
        bool running = !entry.Completion.IsCompleted;
        bool familyAbyss = entry.Policy is IFamilyAbyssActivity;
        if (running && navigation?.RecognizeActiveInvitation(stamp, pixels, familyAbyss) == true)
        {
            invitationOverlay = true;
            return;
        }
        try
        {
            if (running && entry.Policy.CanCheckMaintenance &&
                navigation?.Maintenance is { } notice && entries.Contains(current!))
            {
                maintenance = notice.Read(stamp, pixels);
                if (maintenance != MaintenanceState.None) return;
            }
            entry.Policy.Recognize(stamp, pixels);
            if (running && entry.Policy is IBountyActivity { HasExpandedInvitation: true } &&
                navigation?.RecognizeActiveInvitation(stamp, pixels, familyAbyss, confirmedButtons: true) == true)
                invitationOverlay = true;
            else if (running && entry.Policy is IBountyActivity { CanRecheckInterruptedScene: true })
                CheckInterruptedScene(stamp, pixels);
        }
        catch (Exception error) { activityError = error; }
    }

    private void CheckInterruptedScene(FrameStamp stamp, ReadOnlySpan<byte> pixels)
    {
        // Let the accepted popup and its background clear before checking for the original run.
        if (interruptedForInvite is not { } paused || stamp.CapturedAt - paused.Since < Qpc.Milliseconds(1500) ||
            paused.Work.Parked?.Policy is not IInvitationResume policy) return;
        policy.Recognize(stamp, pixels);
        if (policy.RecognizesOwnScene) interruptedScene = stamp;
    }

    public void Decide(FrameStamp stamp, TouchLoop touch)
    {
        DateTimeOffset wall = clock?.Invoke() ?? DateTimeOffset.UtcNow;
        long now = Qpc.Now;
        DateOnly today = DailyProgress.GameDay(wall);
        if (day == today && interruptedScene == stamp && interruptedForInvite is { } paused &&
            paused.Work.Parked is { Policy: IInvitationResume } original)
        {
            if (!touch.ChangeScene(stamp)) return;
            // Discard an unconfirmed guest without saving any bounty progress. The original
            // policy will decide on the next frame under the new input generation.
            string reason = active is null ? "" : $"{current!.Label}未确认入队，";
            active?.Resources.Dispose();
            navigating = null;
            navigation?.ResetReturn();
            StopEquipping();
            current = paused.Work;
            current.Interrupted = false;
            ResumeParked(current, original);
            status($"{reason}已识别{current.Label}画面，继续原任务。");
            return;
        }
        if (active is { } entry)
        {
            // Let a fight or a purchase settle. Discard yesterday's policy at the first safe menu.
            if (activityError is null && day != today && !entry.Completion.IsCompleted && entries.Contains(current!) &&
                entry.Policy is not IDeferredActivityHandoff { AcceptsHandoffRequest: true } &&
                (entry.Policy.CanReceiveBountyInvite || entry.Policy is IActivityCheckpoint { CanYield: true }))
            {
                if (touch.ChangeScene(stamp))
                {
                    entry.Resources.Dispose();
                    active = null;
                    current = null;
                    activityError = null;
                }
                return;
            }
            // The active policy cannot revoke a burst when an overlay consumes its frame.
            if (invitationOverlay || maintenance != MaintenanceState.None) touch.StopRepeatedTaps(stamp);
            if (invitationOverlay && HandleInvitation()) return;
            if (maintenance == MaintenanceState.Checking) return;
            if (maintenance == MaintenanceState.Closed && !entry.Completion.IsCompleted)
                activityError = new ActivityMaintenanceException();
            if (activityError is null && !entry.Completion.IsCompleted)
            {
                try
                {
                    var checkpointState = entry.Policy as IActivityCheckpoint;
                    var deferred = entry.Policy as IDeferredActivityHandoff;
                    bool acceptsHandoff = deferred?.AcceptsHandoffRequest == true;
                    bool canInterrupt = entry.Policy.CanReceiveBountyInvite &&
                        entry.Policy is not IBountyActivity { WaitingForInvitation: true };
                    // A scheduled long run can start before any periodic task has read its timer after a restart.
                    bool checkTimers = acceptsHandoff && ScheduledRun(current!);
                    // Opening a weekend window changes eligibility without necessarily setting a deadline.
                    // Ask the running preparation to finish its round, then apply the same rule when resuming.
                    bool weekendOpening = YieldsToWeekend(current!);
                    bool beforeWar = HoldsForWar(current!);
                    bool interrupt = (acceptsHandoff || canInterrupt || checkpointState?.CanYield == true) &&
                        (acceptsHandoff || current!.RecheckAt is null || current.RecheckAt > wall) &&
                        (weekendOpening || beforeWar || entries.Any(item => item != current &&
                            (Due(item) || checkTimers && item.NeedsFirstTimerCheck || item.HighPriority && !current!.HighPriority ||
                             current is { Background: true, AfterOtherTasks: true } && !item.Background && !item.IdleObserver) && Ready(item)));
                    if (acceptsHandoff)
                    {
                        deferred!.RequestHandoff(interrupt || day != today && entries.Contains(current!));
                        if (weekendOpening && !current!.Interrupted)
                            status("周末活动已到开放时间，已通知深渊备战在局间交接。");
                        if (beforeWar && !current!.Interrupted)
                            status("家族战即将开放，多人竞速在本局结束后暂停匹配。");
                        if (interrupt) current!.Interrupted = true;
                    }
                    if (interrupt && canInterrupt && !acceptsHandoff)
                    {
                        if (touch.ChangeScene(stamp))
                        {
                            current!.Interrupted = true;
                            current.Parked = entry;
                            current = null;
                            active = null;
                        }
                        return;
                    }
                    if (checkpointState is { CanYield: true } checkpoint)
                    {
                        // A daily keeps its turn at ordinary safe points. An empty bounty board
                        // can offer its turn to unstarted work, but two parked boards never eject each other.
                        if (interrupt)
                        {
                            current!.Interrupted = true;
                            checkpoint.ReturnToHome();
                        }
                        else if ((current!.AfterOtherTasks || current.Background) && entries.Any(item => item != current && Ready(item)))
                            checkpoint.ReturnToHome();
                        else if ((checkpoint.IsExtra || checkpoint.YieldToNextDaily) && entries.Any(item =>
                            item != current && Ready(item) && !item.RunsAsExtra &&
                            (!current.HighPriority || item.HighPriority || entry.Policy is IBountyActivity { RewardQuotaExhausted: true }) &&
                            (checkpoint.IsExtra || item.Parked is null)))
                            checkpoint.ReturnToHome();
                    }
                    entry.Policy.Decide(stamp, touch);
                }
                catch (Exception error) { activityError = error; }
            }
            if (activityError is null && !entry.Completion.IsCompleted)
            {
                if (entry.Policy is IActivityCheckpoint { Parked: true } && touch.ChangeScene(stamp))
                {
                    current!.Parked = entry;
                    if (current.Interrupted)
                        status($"{current.Label}已交接，检查到期或优先任务后继续。");
                    if (entry.Policy is IBountyActivity { WaitingForInvitation: true } bounty)
                    {
                        current.IdleRecruitAt = bounty.MayRecruitWhenIdle ? wall.AddSeconds(45) : DateTimeOffset.MaxValue;
                        current.Interrupted = false;
                    }
                    active = null;
                    current = null;
                }
                return;
            }
            if (!touch.ChangeScene(stamp))
                return;
            if (activityError is null && entry.Completion.IsCompletedSuccessfully && entry.Policy is IBountyActivity { FinishedInvitedRound: true })
                foreach (Work waiting in entries)
                {
                    waiting.IdleRecruitAt = null; // A and S share the same friend/family reward rows.
                    if (waiting.Parked?.Policy is IBountyActivity interrupted) interrupted.RecheckTeamRewards();
                }
            active = null;
            var failedEntry = activityError is { } errorWhileRunning
                ? entry with { Completion = Task.FromException(errorWhileRunning) } : entry;
            activityError = null;
            finishing = Task.Run(() => Finish(failedEntry));
            return;
        }
        if (finishing is { } closing)
        {
            if (!closing.IsCompleted)
                return;
            var (failure, recheckAt) = closing.Result;
            finishing = null;
            current!.WakeupClaimed = false;
            if (failure is null)
            {
                current!.Done = true;
                current.RecheckAt = recheckAt;
            }
            else if (failure is ActivityMaintenanceException)
            {
                current.Done = false;
                current.Interrupted = false;
                current.MaintenanceUntil = wall.AddMinutes(5);
                status($"{current.Label} · {failure.Message}，保留进度，5 分钟后复查，期间继续其他任务。");
            }
            else if (failure is ActivityDeferredTodayException)
            {
                current!.DeferredDay = day;
                status($"{current.Label} · {failure.Message} · 本次暂缓，领取进度保留。");
            }
            else
                Retry(current!, failure);
            current = null;
        }
        if (preparing is { } opening)
        {
            if (!opening.IsCompleted)
                return;
            preparing = null;
            if (opening.IsFaulted)
            {
                Retry(current!, opening.Exception!.GetBaseException());
                current = null;
            }
            else
            {
                active = opening.Result;
                if (active is not null)
                {
                    status($"正在检查{current!.Label}。");
                    return;
                }
                current!.Done = true;
                current.WakeupClaimed = false;
                current.RecheckAt = null; // A no-op check consumes the previous wakeup.
                current = null;
            }
        }
        if (day != today)
        {
            if (day != default)
            {
                foreach (Work item in entries)
                {
                    item.Done = item.RecheckAt.HasValue;
                    item.RetryAt = 0;
                    item.LastRun = 0;
                    item.WakeupClaimed = false;
                    item.Parked?.Resources.Dispose();
                    item.Parked = null;
                    item.IdleRecruitAt = null;
                    item.Interrupted = false;
                    item.DeferredDay = null;
                    item.MaintenanceUntil = null;
                    item.LastAttemptDay = null;
                }
                navigating = null;
                interruptedForInvite = null;
                StopEquipping();
                idleSquadRetryAt = 0;
                waitingForWork = false;
                reportedDayComplete = false;
                status("已到北京时间 05:00，开始检查新一天的日常。");
            }
            day = today;
        }
        if (HandleInvitation()) return;
        if (equipping is { } selected && (!Eligible(selected) || HoldsForWar(selected)))
        {
            StopEquipping();
            return;
        }
        if (entries.All(item => item.DeferredDay == day || item.Done && item.RecheckAt is null))
        {
            if (!stayOnline) completion.TrySetResult();
            else if (!reportedDayComplete)
            {
                status("今日任务已处理，保持在线等待邀请及次日 05:00 刷新。");
                reportedDayComplete = true;
            }
            WaitAtHome();
            return;
        }
        var next = equipping ?? entries.Where(item => Ready(item) || item.HighPriority && item.IdleRecruitAt <= wall && Eligible(item))
            .OrderBy(item => WakeBeforeResume(item) ? 0 : item.HighPriority ? 1 : item.IdleObserver ? 7 : item.Background ? 6 :
                item.Interrupted ? 2 : item.AfterOtherTasks ? 5 : item.RunsAsExtra ? 4 : 3)
            .ThenBy(item => item.Interrupted ? -item.LastRun : item.LastRun).FirstOrDefault()
            ?? entries.Where(item => item.IdleRecruitAt <= wall && Eligible(item)).MinBy(item => item.IdleRecruitAt);
        if (next is null)
        {
            navigating = null;
            WaitAtHome();
            return;
        }
        waitingForWork = false;
        if (equipping is null && navigation?.PreparingSquad == true)
        {
            // A scheduled activity takes precedence over preparing to receive invitations.
            navigation.CancelSquadPreparation();
            return;
        }
        var destination = next.Label switch
        {
            "情报模拟战" => TaskMenuDestination.Intelligence,
            "须弥幻境" => TaskMenuDestination.Xumi,
            "深渊备战" => TaskMenuDestination.Abyss,
            "家族深渊挑战" or "家族深渊领奖" => TaskMenuDestination.FamilyAbyss,
            "家族战" => TaskMenuDestination.FamilyWar,
            "家族首领" => TaskMenuDestination.FamilyBoss,
            "雪落忍界单人日常" or "雪落忍界单人探索" => TaskMenuDestination.WarmSnowSolo,
            "邮件奖励" => TaskMenuDestination.Mailbox,
            "小屋修炼" => TaskMenuDestination.House,
            "周末活动" or "讨伐鬼族" => TaskMenuDestination.WeekendActivity,
            "创意工坊周任务" => TaskMenuDestination.CreativeWorkshop,
            "老板娘问答" => TaskMenuDestination.LandladyQuiz,
            "战令奖励" => TaskMenuDestination.BattlePass,
            "地区首领" => TaskMenuDestination.RegionalBoss,
            _ => TaskMenuDestination.Home
        };
        bool needsSquad = navigation?.NeedsSquad(next.Squad) == true;
        var entryDestination = needsSquad ? TaskMenuDestination.Home : destination;
        if (navigation?.PreparingSquad != true &&
            navigation?.ReturnToHome(stamp, touch, entryDestination, status) == true)
        {
            hasSeenTaskMenu |= navigation.AtTaskMenu;
            if (!hasSeenTaskMenu) return;
            if (navigating != next)
            {
                navigating = next;
                navigationWait = stamp.CapturedAt;
                reportedWait = false;
            }
            else if (stamp.CapturedAt - navigationWait >= Qpc.Milliseconds(40_000))
            {
                next.LastRun = ++sequence;
                Retry(next, new TimeoutException($"等待任务入口超时（目标={entryDestination}，{navigation.EntryDiagnostic}，返回={navigation.ReturnDiagnostic}）。"),
                    navigationFailure: true);
                navigation.ResetReturn();
                navigating = null;
            }
            else if (navigation.AwaitingKnownPage && !reportedWait && stamp.CapturedAt - navigationWait >= Qpc.Milliseconds(3000))
            {
                status($"正在等待可识别的任务入口，尚未开始{next.Label}。");
                reportedWait = true;
            }
            else if (reportedWait && stamp.CapturedAt - navigationWait >= Qpc.Milliseconds(8_000) &&
                navigation.RefreshUnknownPage())
                status($"自动恢复 · 任务导航 · {next.Label}入口暂未识别，已清除旧标题并等待新画面。");
            return;
        }
        navigating = null;
        hasSeenTaskMenu = true;
        if (needsSquad && navigation is not null)
        {
            equipping = next;
            try { navigation.PrepareSquad(stamp, touch, next.Squad, next.Label, status); }
            catch (Exception error)
            {
                StopEquipping();
                next.LastRun = ++sequence;
                Retry(next, error);
            }
            return;
        }
        StopEquipping();
        next.LastRun = ++sequence;
        next.LastAttemptDay = day;
        next.WakeupClaimed |= Due(next);
        next.MaintenanceUntil = null;
        next.RetryAt = 0;
        next.IdleRecruitAt = null;
        next.Interrupted = false;
        current = next;
        if (next.Parked is { } parked)
            ResumeParked(next, parked);
        else
            preparing = Task.Run<Entry?>(next.Start);

        void ResumeParked(Work work, Entry parked)
        {
            work.Parked = null;
            active = parked;
            if (interruptedForInvite is { } interruption && interruption.Work == work &&
                parked.Policy is IInvitationResume policy)
            {
                interruptedForInvite = null;
                policy.ResumeAfterInvitation(now - interruption.Since);
            }
            else if (parked.Policy is IActivityCheckpoint { Parked: true } checkpoint) checkpoint.Resume();
        }

        bool YieldsToWeekend(Work item) => item.IsPreparation &&
            entries.Any(other => other.IsWeekend && other.IdleRecruitAt is null && Eligible(other, allowEarlyCheck: false));
        // A multiplayer race plus the return home can take five minutes. Reserve
        // the queue only. The war keeps its actual opening time and other timers
        // remain eligible. Preparation must still yield to the parked weekend.
        // Hold through retry selection too, or a parked race can outrank the retry.
        bool HoldsForWar(Work item) => item.Multiplayer &&
            (item == current ? active : item.Parked)?.Policy is not IWeekendRotation { MayQueueMultiplayer: false } &&
            entries.Any(war => war.Label == "家族战" && war.DeferredDay != day && war.RecheckAt is { } opening &&
                (opening > wall ? war.Done && opening - wall <= TimeSpan.FromMinutes(6)
                    : war.RetryAt != 0 && opening == FamilyWarSchedule.ActiveOrNextStart(wall)));
        bool Ready(Work item) => item.IdleRecruitAt is null && Eligible(item) && !YieldsToWeekend(item) && !HoldsForWar(item) &&
            // Unlimited rotations still wait for ordinary daily work. Waiting for preparation
            // as well would make the two activities block one another.
            (!item.AfterOtherTasks || !entries.Any(other => other != item && !(item.IsWeekend && other.IsPreparation) &&
                (!other.Background || item.IdleObserver && !other.IdleObserver) &&
                !FinishedForNow(other, waitForRetry: item.IdleObserver) &&
                !(item.Background && !item.IdleObserver && other.Extras && other.RetryAt > now)));
        // Idle observers yield to real background jobs, including between retries.
        bool FinishedForNow(Work item, bool waitForRetry) => item.DeferredDay == day || item.MaintenanceUntil > wall ||
            !waitForRetry && item.RetryAt > now && (item.Periodic || item.RecheckAt.HasValue) ||
            item.Done && (item.RecheckAt is null || item.RecheckAt > wall) ||
            item.Eligible?.Invoke() == false && (!item.CheckDailyBeforeOpening || item.LastAttemptDay == day);
        // A parked activity has already used its wakeup; otherwise two due activities
        // could repeatedly park each other without making progress.
        bool Due(Work item) => !item.WakeupClaimed && (item.RecheckAt <= wall || item.MaintenanceUntil <= wall ||
            item.Periodic && item.RetryAt != 0 && item.RetryAt <= now);
        bool ScheduledRun(Work item) => !item.Periodic && item.WakeupClaimed && item.RecheckAt <= wall;
        // Only move a first check ahead of the run that yielded. The checks must not interrupt one another.
        bool WakeBeforeResume(Work item) =>
            item.NeedsFirstTimerCheck && entries.Any(other => other.Interrupted &&
                other.Parked?.Policy is IDeferredActivityHandoff && ScheduledRun(other)) ||
            Due(item) && (item.RetryAt == 0 || item.Periodic &&
                entries.Any(other => other.Interrupted && other.Parked is not null && other.LastRun > item.LastRun));
        bool Eligible(Work item, bool allowEarlyCheck = true) => item.DeferredDay != day && !(item.MaintenanceUntil > wall) &&
            (!item.Done || item.RecheckAt <= wall) && item.RetryAt <= now &&
            (item.Eligible?.Invoke() != false || allowEarlyCheck && item.CheckDailyBeforeOpening && item.LastAttemptDay != day);

        void WaitAtHome()
        {
            if (stayOnline && resumeInvitation is not null && navigation is not null &&
                navigation.NeedsSquad(invitationSquad) && now >= idleSquadRetryAt)
            {
                waitingForWork = false;
                if (navigation.PreparingSquad || !navigation.ReturnToHome(stamp, touch, status: status))
                {
                    try { navigation.PrepareSquad(stamp, touch, invitationSquad, "待接悬赏邀请", status); }
                    catch (Exception error)
                    {
                        navigation.CancelSquadPreparation();
                        idleSquadRetryAt = now + Qpc.Milliseconds(15_000);
                        status(error.Message);
                    }
                }
                return;
            }
            if (!waitingForWork)
                waitingForWork = !stayOnline || navigation?.ReturnToHome(stamp, touch, status: status) != true;
        }

        bool HandleInvitation()
        {
            if (navigation?.HandleIncoming(stamp, touch) != true) return false;
            navigating = null;
            if (navigation.AcceptedInvite is { } invite && resumeInvitation is not null)
            {
                StopEquipping();
                waitingForWork = false;
                if (active is not null)
                {
                    if (entries.Contains(current!))
                    {
                        current!.Parked = active;
                        current.Interrupted = true;
                        if (active.Policy is IInvitationResume) interruptedForInvite = (current, now);
                    }
                    else
                        active.Resources.Dispose();
                    active = null;
                }
                string source = invite.Source == BountySocialGoal.Friend ? "好友" : "族员";
                status($"已同意{source}的{invite.Grade}级悬赏邀请，等待核实队伍和等级。");
                current = new Work($"{invite.Grade}级悬赏邀请", () => resumeInvitation(invite.Grade), extras: false,
                    eligible: null, recheckAt: null, checkDailyBeforeOpening: false, squad: invitationSquad);
                preparing = Task.Run<Entry?>(current.Start);
            }
            return true;
        }
    }

    private void StopEquipping()
    {
        equipping = null;
        navigation?.CancelSquadPreparation();
    }

    private void Retry(Work item, Exception error, bool navigationFailure = false)
    {
        if (!entries.Contains(item))
        {
            status($"{item.Label} · {error.Message} · 继续原任务。");
            return;
        }
        item.Done = false;
        item.WakeupClaimed = false;
        item.Interrupted = false;
        item.LastAttemptDay = null;
        item.RetryAt = Qpc.Now + (retryDelay ?? Qpc.Milliseconds(item.Label == "家族首领"
            ? (int)FamilyBoss.RetryInterval.TotalMilliseconds : 15_000));
        string prefix = navigationFailure ? "恢复失败 · 任务导航 · " : "";
        status($"{prefix}{item.Label} · {error.Message} · 保留进度，稍后重试");
    }

    private static (Exception? Error, DateTimeOffset? RecheckAt) Finish(Entry entry)
    {
        try
        {
            using (entry.Resources)
            {
                entry.Completion.GetAwaiter().GetResult();
                entry.Save();
                return (null, entry.RecheckAt?.Invoke());
            }
        }
        catch (Exception error)
        {
            return (error, null);
        }
    }

    public void Dispose()
    {
        foreach (Work work in entries)
            work.Parked?.Resources.Dispose();
        if (preparing is { } opening)
        {
            try { opening.GetAwaiter().GetResult()?.Resources.Dispose(); }
            catch (Exception error) { status(error.Message); }
        }
        if (finishing is { } closing && closing.GetAwaiter().GetResult().Error is { } failure)
            status(failure.Message);
        if (active is { } entry)
        {
            if (activityError is null && entry.Completion.IsCompletedSuccessfully)
            {
                if (Finish(entry).Error is { } error)
                    status(error.Message);
            }
            else
                entry.Resources.Dispose();
        }
    }
}
