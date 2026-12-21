using Xunit;
using LongActivity = Ninja3Worker.TimedHandoffTests.LongActivity;

namespace Ninja3Worker;

public sealed class FamilyWarRetrySchedulingTests
{
    private static readonly DateTimeOffset Opening = new(2026, 12, 20, 20, 0, 0, TimeSpan.FromHours(8));

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task WarRetryKeepsTheRaceParkedButLetsDueTimersRun(bool background, bool defer)
    {
        var now = Opening.AddMinutes(-7).ToUniversalTime();
        var messages = new List<string>();
        var events = new List<string>();
        var race = new LongActivity(events, finishOnResume: false);
        var war = new LongActivity([], finishOnResume: false);
        var phase = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0, saves = 0, patrolAtAttempt = 0;
        using var daily = new DailySequence(messages.Add, retryDelay: Qpc.Milliseconds(100), clock: () => now);
        daily.AddLongRunning("家族战", () =>
        {
            switch (++attempts)
            {
                case 1: return new(war, war, phase.Task, () => saves++);
                case 2: throw new TimeoutException("entry");
            }
            var result = defer ? Task.FromException(new ActivityDeferredTodayException("closed")) : Task.CompletedTask;
            var last = new LongActivity([]);
            return new(last, last, result, () => saves++, () => FamilyWarSchedule.NextStart(now));
        }, recheckAt: FamilyWarSchedule.ActiveOrNextStart(now));
        var village = new LongActivity([]);
        daily.AddLongRunning("忍村试炼", () => new(village, village, village.Completion, () => { }, () => now.AddHours(2)),
            recheckAt: Opening.AddMinutes(22).AddSeconds(18), periodic: true);
        daily.Add("通灵兽巡逻", () => { patrolAtAttempt = attempts; return null; }, recheckAt: Opening.AddMinutes(24), periodic: true);
        daily.AddLongRunning("周末活动", () => new(race, race, race.Completion, () => { }),
            afterOtherTasks: background, background: background, multiplayer: true);

        using var touch = new TouchLoop(new MockTouch());
        await touch.Initialized;
        long index = 0;
        await Until(() => race.Decisions > 0);
        now = Opening.AddMinutes(-6);
        race.Safe = race.AtHome = true;
        await Until(() => race.Parked);
        now = Opening;
        await Until(() => war.Decisions > 0);
        now = Opening.AddMinutes(22).AddSeconds(18);
        war.Safe = war.AtHome = true;
        await Until(() => village.Decisions > 0);
        Assert.True(war.Parked);
        now = Opening.AddMinutes(22).AddSeconds(49);
        village.Complete();
        await Until(() => !war.Parked);
        Assert.True(race.Parked);

        now = Opening.AddMinutes(23).AddSeconds(36);
        phase.SetException(new TimeoutException("phase"));
        await Until(() => messages.Any(message => message.Contains("phase")));
        Assert.True(race.Parked);
        Assert.Equal(0, patrolAtAttempt);
        now = Opening.AddMinutes(24);
        await Until(() => !race.Parked);
        Assert.Equal(1, patrolAtAttempt);
        Assert.Equal(3, attempts);
        Assert.Equal(defer ? 0 : 1, saves);
        Assert.Equal(["settled", "home", "resumed"], events);

        async Task Until(Func<bool> ready)
        {
            long deadline = Qpc.Now + Qpc.Milliseconds(3000);
            while (!ready() && Qpc.Now < deadline)
            {
                Assert.True(touch.TryStamp(++index, out var frame));
                daily.Recognize(frame, []);
                daily.Decide(frame, touch);
                await Task.Delay(2);
            }
            Assert.True(ready(), string.Join(" → ", messages));
        }
    }
}
