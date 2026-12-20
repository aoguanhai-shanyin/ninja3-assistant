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
        }
        finally { folder.Delete(true); }
    }
}
