using Xunit;
using LongActivity = Ninja3Worker.TimedHandoffTests.LongActivity;

namespace Ninja3Worker;

public sealed class PeriodicDeadlineTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 20, 12, 19, 0, TimeSpan.FromHours(8));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestartSkipsBothPagesUntilTheFirstDeadlineThenYieldsAtSettlement(bool villageFirst)
    {
        var folder = Directory.CreateTempSubdirectory("Ninja3-Timers-");
        try
        {
            var now = Start;
            var first = villageFirst ? PeriodicCheck.Village : PeriodicCheck.Patrol;
            var later = villageFirst ? PeriodicCheck.Patrol : PeriodicCheck.Village;
            var due = now.AddMinutes(30);
            var next = now.AddMinutes(61);
            DailyProgress Open(int index = 0) => new(folder.FullName, index, folder.FullName);
            var before = Open();
            before.ConfirmPetMaterialsUsed(DailyProgress.GameDay(now), 4);
            before.ConfirmRecheck(first, DailyProgress.GameDay(now), due);
            before.ConfirmRecheck(later, DailyProgress.GameDay(now), next);
            var after = Open();
            Assert.Null(Open(1).ReadRecheck(first, now));
            var events = new List<string>();
            var race = new LongActivity(events);
            var visits = new List<PeriodicCheck>();
            using var daily = new DailySequence(_ => { }, clock: () => now, stayOnline: true);
            foreach (var check in new[] { later, first })
                daily.AddPeriodic(after, check, () =>
                {
                    var done = new LongActivity([]);
                    return new(done, done, Task.CompletedTask, () =>
                    {
                        visits.Add(check);
                        events.Add("timer");
                    }, () => due.AddHours(2));
                });
            daily.AddLongRunning("周末活动", () => new(race, race, race.Completion, () => { }));
            using var touch = new TouchLoop(new MockTouch());
            await touch.Initialized;
            long seq = 0;
            await Until(() => race.Decisions >= 2);
            Assert.Empty(visits);
            now = due.AddTicks(-1);
            Step();
            Assert.False(race.Requested);
            now = due;
            Step();
            Assert.True(race.Requested);
            Assert.Empty(visits);
            race.Safe = true;
            Step();
            Assert.Empty(visits);
            race.AtHome = true;
            await Until(() => Volatile.Read(ref race.DisposeCount) == 1);
            Assert.Equal([first], visits);
            Assert.Equal(["settled", "home", "timer", "resumed"], events);
            Assert.Equal(due.AddHours(2), Open().ReadRecheck(first, now));
            Assert.Equal(next, Open().ReadRecheck(later, now));
            Assert.Equal(4, Open().ReadPetMaterialsUsed(DailyProgress.GameDay(now)));

            void Step()
            {
                Assert.True(touch.TryStamp(++seq, out var stamp));
                daily.Recognize(stamp, []);
                daily.Decide(stamp, touch);
            }

            async Task Until(Func<bool> finished)
            {
                long end = Qpc.Now + Qpc.Milliseconds(4000);
                while (!finished() && Qpc.Now < end) { Step(); await Task.Delay(2); }
                Assert.True(finished());
            }
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FamilyRoomRestartWaitsForRetryOrWeeklyResetButStillAcceptsGuests(bool weekly)
    {
        var folder = Directory.CreateTempSubdirectory("Ninja3-FamilyTimer-");
        try
        {
            var now = Start;
            var due = weekly ? FamilyBoss.NextWeek(now) : now + FamilyBoss.RetryInterval;
            DailyProgress Open(int index = 0) => new(folder.FullName, index, folder.FullName);
            var first = new LongActivity([]);
            var second = new LongActivity([]);
            using var touch = new TouchLoop(new MockTouch());
            await touch.Initialized;
            long seq = 0;
            using (var daily = new DailySequence(_ => { }, clock: () => now, stayOnline: true))
            {
                daily.AddPeriodic(Open(), PeriodicCheck.FamilyBoss, () =>
                    new(first, first, Task.CompletedTask, () => { }, () => due));
                await Until(daily, () => Volatile.Read(ref first.DisposeCount) == 1);
            }
            Assert.Null(Open(1).ReadRecheck(PeriodicCheck.FamilyBoss, now));
            Assert.Equal(due, Open().ReadRecheck(PeriodicCheck.FamilyBoss, now));
            now = now.AddMinutes(5);
            int starts = 0;
            var guest = new LongActivity([]);
            using var restarted = new DailySequence(_ => { }, clock: () => now, stayOnline: true,
                resumeFamilyBossInvitation: () => new(guest, guest, Task.CompletedTask, () => { }));
            restarted.AddPeriodic(Open(), PeriodicCheck.FamilyBoss, () =>
            {
                Interlocked.Increment(ref starts);
                return new(second, second, Task.CompletedTask, () => { }, () => due + FamilyBoss.RetryInterval);
            });
            await Until(restarted, () => restarted.CanAcceptFamilyBossInvitation);
            restarted.AcceptFamilyBossInvitation();
            await Until(restarted, () => Volatile.Read(ref guest.DisposeCount) == 1);
            Assert.Equal(due, Open().ReadRecheck(PeriodicCheck.FamilyBoss, now));
            now = due.AddTicks(-1);
            for (int i = 0; i < 8; ++i) { Step(restarted); await Task.Delay(2); }
            Assert.Equal(0, Volatile.Read(ref starts));
            now = due;
            await Until(restarted, () => Volatile.Read(ref second.DisposeCount) == 1);
            Assert.Equal(1, Volatile.Read(ref starts));
            Assert.Equal(due + FamilyBoss.RetryInterval, Open().ReadRecheck(PeriodicCheck.FamilyBoss, now));

            void Step(DailySequence daily)
            {
                Assert.True(touch.TryStamp(++seq, out var stamp));
                daily.Recognize(stamp, []);
                daily.Decide(stamp, touch);
            }

            async Task Until(DailySequence daily, Func<bool> finished)
            {
                long end = Qpc.Now + Qpc.Milliseconds(4000);
                while (!finished() && Qpc.Now < end) { Step(daily); await Task.Delay(2); }
                Assert.True(finished());
            }
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task StaleFamilyRetryOnRestartKeepsNormalPriorityBehindBounty()
    {
        var folder = Directory.CreateTempSubdirectory("Ninja3-StaleFamilyTimer-");
        try
        {
            var progress = new DailyProgress(folder.FullName, 0, folder.FullName);
            var previous = Start.AddDays(-1);
            progress.ConfirmRecheck(PeriodicCheck.FamilyBoss, DailyProgress.GameDay(previous), previous);
            var order = new System.Collections.Concurrent.ConcurrentQueue<string>();
            using var daily = new DailySequence(_ => { }, clock: () => Start, stayOnline: true);
            var boss = new LongActivity([]);
            var bounty = new LongActivity([]);
            daily.AddPeriodic(progress, PeriodicCheck.FamilyBoss, () =>
                new(boss, boss, Task.CompletedTask, () => order.Enqueue("boss"), () => Start + FamilyBoss.RetryInterval));
            daily.Add("S级悬赏", () => new(bounty, bounty, Task.CompletedTask, () => order.Enqueue("S")), highPriority: true);
            using var touch = new TouchLoop(new MockTouch());
            await touch.Initialized;
            long end = Qpc.Now + Qpc.Milliseconds(4000);
            long seq = 0;
            while (order.Count < 2 && Qpc.Now < end)
            {
                Assert.True(touch.TryStamp(++seq, out var stamp));
                daily.Recognize(stamp, []);
                daily.Decide(stamp, touch);
                await Task.Delay(2);
            }
            Assert.Equal(["S", "boss"], order.ToArray());
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void ExhaustionWaitsForResetAndAnActivePatrolSurvivesIt()
    {
        var folder = Directory.CreateTempSubdirectory("Ninja3-Reset-");
        try
        {
            var before = new DailyProgress(folder.FullName, 1, folder.FullName);
            var reset = new DateTimeOffset(2026, 12, 21, 5, 0, 0, Start.Offset);
            var day = DailyProgress.GameDay(reset.AddSeconds(-1));
            before.ConfirmRecheck(PeriodicCheck.Village, day, null);
            before.ConfirmRecheck(PeriodicCheck.Patrol, day, reset.AddHours(3));
            var after = new DailyProgress(folder.FullName, 1, folder.FullName);
            Assert.Equal(reset, after.ReadRecheck(PeriodicCheck.Village, reset.AddMinutes(-1)));
            Assert.Equal(reset, after.ReadRecheck(PeriodicCheck.Village, reset.AddMinutes(1)));
            Assert.Equal(reset.AddHours(3), after.ReadRecheck(PeriodicCheck.Patrol, reset));
            before.ConfirmRecheck(PeriodicCheck.Patrol, day, null);
            Assert.Equal(reset, after.ReadRecheck(PeriodicCheck.Patrol, reset));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void MissingCorruptOrImpossibleDeadlinesDoNotHideDueWork()
    {
        var folder = Directory.CreateTempSubdirectory("Ninja3-InvalidTimer-");
        try
        {
            var progress = new DailyProgress(folder.FullName, 0, folder.FullName);
            Assert.Null(progress.ReadRecheck(PeriodicCheck.Patrol, Start));
            progress.ConfirmRecheck(PeriodicCheck.Patrol, DailyProgress.GameDay(Start), Start.AddDays(10));
            Assert.Null(progress.ReadRecheck(PeriodicCheck.Patrol, Start));
            File.WriteAllText(Assert.Single(folder.GetFiles()).FullName, "{");
            Assert.Null(progress.ReadRecheck(PeriodicCheck.Patrol, Start));
            progress.ConfirmRecheck(PeriodicCheck.FamilyBoss, DailyProgress.GameDay(Start), Start.AddDays(2));
            Assert.Null(progress.ReadRecheck(PeriodicCheck.FamilyBoss, Start));
        }
        finally { folder.Delete(true); }
    }
}
