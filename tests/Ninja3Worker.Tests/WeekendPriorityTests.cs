using Xunit;
using LongActivity = Ninja3Worker.TimedHandoffTests.LongActivity;

namespace Ninja3Worker;

public sealed class WeekendPriorityTests
{
    // Saturday within the Xumi season. Register in RunDaily order, with its real
    // opening predicates and flags. Only the activities' game I/O is simulated.
    private static readonly DateTimeOffset Saturday = new(2026, 12, 5, 9, 0, 0, TimeSpan.FromHours(8));
    private const string Preparation = "深渊备战", Rotation = "周末活动";

    [Theory]
    [InlineData("multiplayer=unlimited,samescreen=daily,oni=daily,brawl=daily", false)]
    [InlineData("multiplayer=daily,samescreen=unlimited,oni=daily,brawl=unlimited", true)]
    public async Task RotateBeforePreparationWithoutBypassingOtherDailyWork(string options, bool background)
    {
        using var run = new Schedule(Saturday);
        var daily = run.Daily;
        daily.Add("邮件奖励", () => run.Visit("邮件奖励"));
        daily.AddLongRunning("清理 S 级召令悬赏", () => run.Visit("清理 S 级召令悬赏"), highPriority: true);
        daily.Add("通灵兽巡逻", () => run.Visit("通灵兽巡逻"), periodic: true);
        daily.AddLongRunning(Preparation, () => run.Visit(Preparation));
        daily.AddLongRunning("须弥幻境", () => run.Visit("须弥幻境"), eligible: () => XumiTrials.IsOpen(run.Now));
        run.RegisterRotation(options);
        daily.Add("战令奖励", () => run.Visit("战令奖励"));

        await run.Until(() => daily.Completion.IsCompleted);
        string[] tail = background ? ["战令奖励", Rotation, Preparation] : [Rotation, Preparation, "战令奖励"];
        Assert.Equal(["清理 S 级召令悬赏", "邮件奖励", "通灵兽巡逻", "须弥幻境", .. tail], run.Visits.ToArray());
    }

    [Fact]
    public void SundayCountdownIsRecheckedAtNineEvenFromAnUtcClock()
    {
        var opening = Saturday.AddDays(1);
        var early = opening.AddMinutes(-4).AddSeconds(21).ToUniversalTime();
        Assert.True(WeekendRotation.IsOpen(early));
        Assert.False(WeekendRace.IsOpen(early));
        Assert.Equal(opening, WeekendRotation.NextCheck(early));
        Assert.Equal(opening.AddMinutes(-5), WeekendRotation.NextCheck(opening.AddMinutes(-15)));
        Assert.Equal(opening.AddMinutes(10), WeekendRotation.NextCheck(opening));
    }

    [Fact]
    public async Task UnconfirmedRotationAllowsPreparationUntilItsTenMinuteRecheck()
    {
        using var run = new Schedule(Saturday);
        var preparation = new LongActivity([]);
        run.Daily.AddLongRunning(Preparation, () => run.Visit(Preparation, preparation));
        var scan = new LongActivity([]);
        scan.Complete();
        run.RegisterRotation("multiplayer=daily", scan, () => Saturday.AddMinutes(10));

        await run.Until(() => preparation.Decisions >= 2);
        Assert.Equal([Rotation, Preparation], run.Visits.ToArray());
        run.Now = Saturday.AddMinutes(10).AddSeconds(-1);
        run.Tick();
        Assert.False(preparation.Requested);
        run.Now = Saturday.AddMinutes(10);
        run.Tick();
        Assert.True(preparation.Requested);
        Assert.False(preparation.Parked);
    }

    [Theory]
    [InlineData("周末竞速")]
    [InlineData("讨伐鬼族")]
    [InlineData("周末活动")]
    public async Task DirectWeekendEntriesLeadPreparation(string label)
    {
        using var run = new Schedule(Saturday);
        var daily = run.Daily;
        daily.AddLongRunning(Preparation, () => run.Visit(Preparation));
        daily.AddLongRunning(label, () => run.Visit(label), eligible: () => label switch
        {
            "周末竞速" => WeekendRace.IsOpen(run.Now),
            "讨伐鬼族" => WeekendOni.IsOpen(run.Now),
            _ => WeekendBrawl.IsOpen(run.Now)
        }, checkDailyBeforeOpening: label == "周末竞速");
        await run.Until(() => daily.Completion.IsCompleted);
        Assert.Equal([label, Preparation], run.Visits.ToArray());
    }

    [Fact]
    public async Task DueWarAndPeriodicChecksStillLeadRotation()
    {
        using var run = new Schedule(Saturday.AddHours(11));
        var daily = run.Daily;
        daily.AddLongRunning("家族战", () => run.Visit("家族战"),
            recheckAt: FamilyWarSchedule.ActiveOrNextStart(run.Now));
        daily.Add("小屋修炼", () => run.Visit("小屋修炼"), recheckAt: run.Now.AddMinutes(-1), periodic: true);
        daily.AddLongRunning("清理 S 级召令悬赏", () => run.Visit("清理 S 级召令悬赏"), highPriority: true);
        daily.AddLongRunning("忍村试炼", () => run.Visit("忍村试炼"), periodic: true);
        daily.Add("通灵兽巡逻", () => run.Visit("通灵兽巡逻"), periodic: true);
        daily.AddLongRunning(Preparation, () => run.Visit(Preparation));
        run.RegisterRotation("multiplayer=unlimited");

        await run.Until(() => daily.Completion.IsCompleted);
        Assert.Equal(["家族战", "小屋修炼", "清理 S 级召令悬赏", "忍村试炼", "通灵兽巡逻", Rotation, Preparation],
            run.Visits.ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SundayBeforeNineDoesNotInterruptForDisabledOniOrAnEarlyRaceRewardCheck(bool rotation)
    {
        using var run = new Schedule(Saturday.AddDays(1).AddMinutes(-3));
        var preparation = new LongActivity([]);
        run.Daily.AddLongRunning(Preparation, () => run.Visit(Preparation, preparation));
        if (rotation)
            run.RegisterRotation("samescreen=unlimited,brawl=unlimited");
        else
            run.Daily.AddLongRunning("周末竞速", () => run.Visit("周末竞速"),
                eligible: () => WeekendRace.IsOpen(run.Now), checkDailyBeforeOpening: true);
        await run.Until(() => run.Visits.Count > 0);
        Assert.Equal([Preparation], run.Visits.ToArray());
        await run.Until(() => preparation.Decisions >= 2);
        Assert.False(preparation.Requested);
        run.Now = Saturday.AddDays(1);
        run.Tick();
        Assert.True(preparation.Requested);
    }

    [Theory]
    [InlineData("samescreen=unlimited")]
    [InlineData("brawl=unlimited")]
    public async Task ClosedWeekendDoesNotDelayPreparationAndOpeningWaitsForASafeHandoff(string options)
    {
        using var run = new Schedule(Saturday.AddSeconds(-1));
        var events = new List<string>();
        var preparation = new LongActivity(events);
        run.Daily.AddLongRunning(Preparation, () => run.Visit(Preparation, preparation));
        run.RegisterRotation(options);

        await run.Until(() => preparation.Decisions >= 2);
        Assert.False(preparation.Requested);
        run.Now = Saturday;
        run.Tick();
        Assert.True(preparation.Requested);
        Assert.False(preparation.Leaving);
        preparation.Safe = true;
        run.Tick();
        Assert.True(preparation.Leaving);
        Assert.False(preparation.Parked);
        Assert.Equal([Preparation], run.Visits.ToArray());

        preparation.AtHome = true;
        run.Tick();
        Assert.True(preparation.Parked);
        await run.Until(() => run.Daily.Completion.IsCompleted);
        Assert.Equal([Preparation, Rotation], run.Visits.ToArray());
        Assert.Equal(["settled", "home", "resumed"], events);
        Assert.Equal(1, preparation.DisposeCount);
    }

    [Theory]
    [InlineData("multiplayer=unlimited")]
    [InlineData("brawl=unlimited")]
    public async Task FiveMinutePreparationRecheckCannotInterruptRotationOrOvertakeItsResume(string options)
    {
        using var run = new Schedule(Saturday);
        var events = new List<string>();
        var weekend = new LongActivity(events, finishOnResume: false);
        run.Daily.Add("小屋修炼", () => run.Visit("小屋修炼"), recheckAt: Saturday.AddMinutes(6), periodic: true);
        run.Daily.AddLongRunning(Preparation, () => run.Visit(Preparation), recheckAt: Saturday.AddMinutes(5));
        run.RegisterRotation(options, weekend);

        await run.Until(() => weekend.Decisions >= 2);
        run.Now = Saturday.AddMinutes(5);
        run.Tick();
        Assert.False(weekend.Requested);
        run.Now = Saturday.AddMinutes(6);
        run.Tick();
        Assert.True(weekend.Requested);
        weekend.Safe = weekend.AtHome = true;
        run.Tick();
        Assert.True(weekend.Parked);
        await run.Until(() => !weekend.Parked);
        run.Tick();
        Assert.False(weekend.Requested);
        Assert.Equal([Rotation, "小屋修炼"], run.Visits.ToArray());
        Assert.Equal(["settled", "home", "resumed"], events);

        weekend.Complete();
        await run.Until(() => run.Daily.Completion.IsCompleted);
        Assert.Equal([Rotation, "小屋修炼", Preparation], run.Visits.ToArray());
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task WarOpeningParksMultiplayerSixMinutesAheadAndResumesAfterWar(bool rotation, int days)
    {
        var opening = Saturday.AddDays(days).AddHours(11).ToUniversalTime();
        using var run = new Schedule(opening.AddMinutes(-6).AddTicks(-1));
        var events = new List<string>();
        var weekend = new LongActivity(events, finishOnResume: false);
        var war = new LongActivity([]);
        run.Daily.AddLongRunning("家族战", () => run.Visit("家族战", war, () => FamilyWarSchedule.NextStart(run.Now)),
            recheckAt: FamilyWarSchedule.ActiveOrNextStart(run.Now));
        run.Daily.Add("小屋修炼", () => run.Visit("小屋修炼"), recheckAt: opening.AddMinutes(-3), periodic: true);
        run.Daily.AddLongRunning(Preparation, () => run.Visit(Preparation));
        string label = rotation ? Rotation : "周末竞速";
        if (rotation) run.RegisterRotation("multiplayer=unlimited,brawl=daily", weekend);
        else run.Daily.AddLongRunning(label, () => run.Visit(label, weekend), multiplayer: true);

        await run.Until(() => weekend.Decisions >= 2);
        Assert.False(weekend.Requested);
        run.Now = opening.AddMinutes(-6);
        run.Tick();
        Assert.True(weekend.Requested);
        Assert.False(weekend.Leaving);
        weekend.Safe = true;
        run.Tick();
        Assert.True(weekend.Leaving);
        Assert.False(weekend.Parked);
        weekend.AtHome = true;
        run.Tick();
        Assert.True(weekend.Parked);
        run.Now = opening.AddMinutes(-3);
        await run.Until(() => run.Visits.Count == 2);
        run.Now = opening.AddTicks(-1);
        for (int i = 0; i < 12; i++) { run.Tick(); await Task.Delay(2); }
        Assert.Equal([label, "小屋修炼"], run.Visits.ToArray());
        Assert.True(weekend.Parked);

        run.Now = opening;
        await run.Until(() => war.Decisions > 0);
        Assert.Equal([label, "小屋修炼", "家族战"], run.Visits.ToArray());
        Assert.True(weekend.Parked);
        war.Complete();
        await run.Until(() => !weekend.Parked);
        run.Tick();
        Assert.False(weekend.Requested);
        Assert.Equal(["settled", "home", "resumed"], events);
    }

    [Theory]
    [InlineData("multiplayer=unlimited", true, 0, true)]
    [InlineData("multiplayer=unlimited", false, 0, false)]
    [InlineData("multiplayer=unlimited", true, 2, false)]
    [InlineData("brawl=unlimited,samescreen=daily", true, 1, false)]
    public async Task WarOpeningOnlyBlocksNewMultiplayerOnEnabledWeekends(
        string options, bool enabled, int days, bool held)
    {
        var opening = Saturday.AddDays(days).AddHours(11);
        using var run = new Schedule(opening.AddMinutes(-2));
        if (enabled)
            run.Daily.AddLongRunning("家族战", () => run.Visit("家族战"),
                recheckAt: FamilyWarSchedule.ActiveOrNextStart(run.Now));
        var activity = new LongActivity([]);
        string label = days == 2 ? "周末竞速" : Rotation;
        if (days == 2)
            run.Daily.AddLongRunning(label, () => run.Visit(label, activity),
                eligible: () => WeekendRace.IsOpen(run.Now), multiplayer: true);
        else run.RegisterRotation(options, activity);
        await run.Initialized;
        if (held)
        {
            for (int i = 0; i < 12; i++) { run.Tick(); await Task.Delay(2); }
            Assert.Empty(run.Visits);
            run.Now = opening;
            await run.Until(() => activity.Decisions > 0);
            Assert.Equal(["家族战", Rotation], run.Visits.ToArray());
        }
        else
        {
            await run.Until(() => activity.Decisions > 0);
            Assert.Equal([label], run.Visits.ToArray());
            Assert.False(activity.Requested);
        }
    }

    private sealed class Schedule : IDisposable
    {
        private readonly TouchLoop touch = new(new MockTouch());
        private long sequence;
        public DateTimeOffset Now { get; set; }
        public DailySequence Daily { get; }
        public Task Initialized => touch.Initialized;
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Visits = new();

        public Schedule(DateTimeOffset now)
        {
            Now = now;
            Daily = new(_ => { }, clock: () => Now);
        }

        public void RegisterRotation(string options, LongActivity? activity = null, Func<DateTimeOffset?>? recheckAt = null)
        {
            var enabled = WeekendRotation.ParseOptions(options);
            bool background = enabled.GetValueOrDefault("brawl") == "unlimited";
            Daily.AddLongRunning(Rotation, () => Visit(Rotation, activity, recheckAt),
                eligible: () => WeekendRotation.IsOpen(Now, enabled.ContainsKey("oni")),
                squad: 10, afterOtherTasks: background, background: background, multiplayer: enabled.ContainsKey("multiplayer"));
        }

        public DailySequence.Entry? Visit(string label, LongActivity? activity = null, Func<DateTimeOffset?>? recheckAt = null)
        {
            Visits.Enqueue(label);
            return activity is null ? null : new(activity, activity, activity.Completion, () => { }, recheckAt);
        }

        public void Tick()
        {
            Assert.True(touch.TryStamp(++sequence, out var frame));
            Daily.Recognize(frame, []);
            Daily.Decide(frame, touch);
        }

        public async Task Until(Func<bool> done)
        {
            await touch.Initialized;
            long deadline = Qpc.Now + Qpc.Milliseconds(3000);
            while (!done() && Qpc.Now < deadline)
            {
                Tick();
                await Task.Delay(2);
            }
            Assert.True(done(), string.Join(" → ", Visits));
        }

        public void Dispose()
        {
            Daily.Dispose();
            touch.Dispose();
        }
    }
}
