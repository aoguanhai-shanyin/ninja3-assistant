using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class TimedHandoffTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 5, 12, 0, 0, TimeSpan.FromHours(8));

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task DeadlinesWaitForSettlementAndResumeTheSameActivity(bool firstCheckFails, bool activityStartedFromWakeup)
    {
        var now = Start;
        var events = new List<string>();
        var longTask = new LongActivity(events);
        using var daily = new DailySequence(_ => { }, retryDelay: Qpc.Milliseconds(60_000), clock: () => now);
        daily.AddLongRunning("周末活动", () => new(longTask, longTask, longTask.Completion, () => events.Add("saved")),
            recheckAt: activityStartedFromWakeup ? Start : null);
        int houseStarts = 0, petStarts = 0;
        daily.Add("小屋修炼", () =>
        {
            houseStarts++;
            if (firstCheckFails) throw new InvalidOperationException("fixture failure");
            var finished = new LongActivity([]);
            return new(finished, finished, Task.CompletedTask, () => events.Add("house"), () => now.AddHours(1));
        }, recheckAt: Start.AddMinutes(1));
        daily.Add("通灵兽巡逻", () =>
        {
            petStarts++;
            var finished = new LongActivity([]);
            return new(finished, finished, Task.CompletedTask, () => events.Add("pet"), () => now.AddHours(1));
        }, recheckAt: Start.AddMinutes(1));
        using var touch = new TouchLoop(new MockTouch());
        await touch.Initialized;
        long index = 0;
        await PumpUntil(() => longTask.Decisions > 0);
        Assert.False(longTask.Requested);

        now = now.AddMinutes(1);
        for (int i = 0; i < 5; i++) Pump();
        Assert.True(longTask.Requested);
        Assert.False(longTask.Parked);
        Assert.Equal(0, houseStarts);
        Assert.Equal(0, petStarts);

        longTask.Safe = true;
        Pump();
        Assert.True(longTask.Leaving);
        Assert.False(longTask.Parked);
        Assert.Equal(0, houseStarts);

        longTask.AtHome = true;
        await PumpUntil(() => Volatile.Read(ref longTask.DisposeCount) == 1);
        Assert.Equal(firstCheckFails ? ["settled", "home", "pet", "resumed", "saved"] :
            new[] { "settled", "home", "house", "pet", "resumed", "saved" }, events);
        Assert.Equal(1, houseStarts);
        Assert.Equal(1, petStarts);
        Assert.Equal(1, longTask.DisposeCount);

        async Task PumpUntil(Func<bool> stopped)
        {
            long timeout = Qpc.Now + Qpc.Milliseconds(4000);
            while (!stopped() && Qpc.Now < timeout) { Pump(); await Task.Delay(2); }
            Assert.True(stopped());
        }

        void Pump()
        {
            Assert.True(touch.TryStamp(++index, out var frame));
            daily.Recognize(frame, []);
            daily.Decide(frame, touch);
        }
    }


    [Fact]
    public async Task RestartDuringFamilyWarReadsMissingTimersAtTheListAndYieldsAgainForPatrol()
    {
        var now = new DateTimeOffset(2026, 12, 19, 20, 9, 28, TimeSpan.FromHours(8));
        var patrolDue = new DateTimeOffset(2026, 12, 19, 20, 57, 0, now.Offset);
        var events = new List<string>();
        var war = new LongActivity(events, finishOnResume: false);
        var village = new LongActivity([]);
        int starts = 0;
        using var daily = new DailySequence(_ => { }, clock: () => now, stayOnline: true);
        daily.AddLongRunning("家族战", () =>
        {
            Interlocked.Increment(ref starts);
            return new(war, war, war.Completion, () => events.Add("saved"), () => FamilyWarSchedule.NextStart(now));
        }, recheckAt: FamilyWarSchedule.ActiveOrNextStart(now));
        daily.Add("日签到", () => { events.Add("daily"); return null; });
        daily.Add("小屋修炼", () => { events.Add("house"); return null; },
            recheckAt: new DateTimeOffset(2026, 12, 20, 11, 54, 0, now.Offset), periodic: true);
        daily.AddLongRunning("忍村试炼", () => new(village, village, village.Completion,
            () => events.Add("village"), () => patrolDue.AddMinutes(88)), periodic: true);
        daily.Add("通灵兽巡逻", () =>
        {
            var done = new LongActivity([]);
            return new(done, done, Task.CompletedTask, () => events.Add("pet"),
                () => now < patrolDue ? patrolDue : patrolDue.AddHours(1));
        }, periodic: true);
        using var touch = new TouchLoop(new MockTouch());
        await touch.Initialized;
        long sequence = 0;

        await Until(() => war.Decisions >= 3);
        Assert.Empty(events);
        Assert.False(war.Leaving);
        ReturnFromList();
        await Until(() => village.Decisions >= 2);
        Assert.False(village.Requested);
        village.Complete();
        await Until(() => !war.Parked);
        Assert.Equal(["settled", "home", "village", "pet", "resumed"], events);

        now = patrolDue.AddSeconds(-1);
        for (int i = 0; i < 5; i++) Pump();
        Assert.False(war.Requested);
        now = patrolDue;
        for (int i = 0; i < 5; i++) Pump();
        Assert.False(war.Leaving);
        ReturnFromList();
        await Until(() => !war.Parked);
        for (int i = 0; i < 5; i++) Pump();
        Assert.False(war.Requested);
        Assert.Equal(["settled", "home", "village", "pet", "resumed", "settled", "home", "pet", "resumed"], events);
        Assert.Equal(1, starts);
        Assert.False(war.Completion.IsCompleted);

        void ReturnFromList()
        {
            war.Safe = true;
            Pump();
            Assert.True(war.Leaving);
            Assert.False(war.Parked);
            war.AtHome = true;
            Pump();
            Assert.True(war.Parked);
        }

        async Task Until(Func<bool> ready)
        {
            long deadline = Qpc.Now + Qpc.Milliseconds(3000);
            while (!ready() && Qpc.Now < deadline) { Pump(); await Task.Delay(2); }
            Assert.True(ready());
        }

        void Pump()
        {
            Assert.True(touch.TryStamp(++sequence, out var frame));
            daily.Recognize(frame, []);
            daily.Decide(frame, touch);
        }
    }

    [Fact]
    public async Task UnreadTimersKeepTheirFirstVisitOrderOutsideAnActiveTimedRun()
    {
        var events = new List<string>();
        using var daily = new DailySequence(_ => { }, clock: () => Start);
        daily.Add("日签到", () => { events.Add("daily"); return null; });
        daily.Add("通灵兽巡逻", () => { events.Add("pet"); return null; }, periodic: true);
        var race = new LongActivity([]);
        daily.AddLongRunning("周末活动", () => new(race, race, race.Completion, () => { }));
        await RunUntilRaceStarts(daily, race);
        Assert.Equal(["daily", "pet"], events);
        Assert.False(race.Requested);
    }

    [Theory]
    [InlineData("小屋修炼", false)]
    [InlineData("小屋修炼", true)]
    [InlineData("通灵兽巡逻", false)]
    [InlineData("忍村试炼", true)]
    public async Task FailedPeriodicCheckGetsOneTurnBeforeResumingTheRace(string label, bool cached)
    {
        var events = new List<string>();
        var race = new LongActivity(events);
        using var daily = new DailySequence(_ => { }, retryDelay: 0, clock: () => Start);
        int attempts = 0;
        daily.Add(label, () =>
        {
            if (++attempts == 1) throw new InvalidOperationException("first visit failed");
            var done = new LongActivity([]);
            return new(done, done, Task.CompletedTask, () => events.Add("retry"), () => Start.AddHours(1));
        }, recheckAt: cached ? Start : null, periodic: true);
        daily.Add("普通日常", () =>
        {
            var done = new LongActivity([]);
            return new(done, done, Task.CompletedTask, () => events.Add("daily"));
        });
        daily.AddLongRunning("周末竞速", () => new(race, race, race.Completion, () => events.Add("saved")));
        using var touch = new TouchLoop(new MockTouch());
        await touch.Initialized;
        long seq = 0;
        await Until(() => race.Decisions > 0);
        Assert.Equal(["daily"], events);
        Assert.True(race.Requested);
        Assert.Equal(1, attempts);
        race.Safe = race.AtHome = true;
        await Until(() => Volatile.Read(ref race.DisposeCount) == 1);
        Assert.Equal(["daily", "settled", "home", "retry", "resumed", "saved"], events);
        Assert.Equal(2, attempts);

        async Task Until(Func<bool> ready)
        {
            long deadline = Qpc.Now + Qpc.Milliseconds(3000);
            while (!ready() && Qpc.Now < deadline)
            {
                Assert.True(touch.TryStamp(++seq, out var frame));
                daily.Recognize(frame, []);
                daily.Decide(frame, touch);
                await Task.Delay(2);
            }
            Assert.True(ready());
        }
    }

    [Fact]
    public async Task FailedFirstVisitDoesNotHoldTheRotationDuringBackoff()
    {
        var race = new LongActivity([]);
        using var daily = new DailySequence(_ => { }, retryDelay: Qpc.Milliseconds(60_000), clock: () => Start);
        daily.Add("通灵兽巡逻", () => throw new InvalidOperationException("no timer yet"), periodic: true);
        daily.AddLongRunning("周末活动", () => new(race, race, race.Completion, () => { }),
            afterOtherTasks: true, background: true);
        await RunUntilRaceStarts(daily, race);
        Assert.False(race.Requested);
    }

    [Fact]
    public async Task RestartKeepsOverdueHouseAheadOfTheRaceAndSavesTheConfirmedNextRunPerInstance()
    {
        var directory = Directory.CreateTempSubdirectory("Ninja3HouseTimer-");
        try
        {
            var now = new DateTimeOffset(2026, 12, 19, 13, 2, 48, TimeSpan.FromHours(8));
            var due = now.Date.AddHours(12).AddMinutes(52);
            var finish = new DateTimeOffset(due, now.Offset);
            var next = now.AddHours(23);
            var day = DailyProgress.GameDay(now);
            DailyProgress Reopen(int index) => new(directory.FullName, index, directory.FullName);
            Reopen(1).ConfirmHouseDeadline(finish);
            Reopen(1).ConfirmPetMaterialsUsed(day, 4);
            Assert.Null(Reopen(0).ReadHouseDeadline(now));
            Assert.Equal(0, Reopen(0).ReadPetMaterialsUsed(day));
            var afterRestart = Reopen(1);
            Assert.Equal(4, afterRestart.ReadPetMaterialsUsed(day));
            Assert.Equal(finish, afterRestart.ReadHouseDeadline(now));
            var events = new List<string>();
            var race = new LongActivity(events);
            using var daily = new DailySequence(_ => { }, clock: () => now);
            daily.AddLongRunning("周末竞速", () => new(race, race, race.Completion, () => { }));
            daily.Add("小屋修炼", () =>
            {
                var done = new LongActivity([]);
                return new(done, done, Task.CompletedTask, () =>
                {
                    afterRestart.ConfirmHouseDeadline(next);
                    events.Add("renewed");
                }, () => next);
            }, recheckAt: afterRestart.ReadHouseDeadline(now), periodic: true);
            await RunUntilRaceStarts(daily, race);
            Assert.Equal(["renewed"], events);
            Assert.False(race.Requested);
            Assert.Equal(next, Reopen(1).ReadHouseDeadline(now.AddMinutes(1)));
            Assert.Equal(0, Reopen(1).ReadPetMaterialsUsed(day.AddDays(1)));
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(directory.FullName)) File.Delete(file);
            directory.Delete();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstConfirmedHouseTimerCanAdvanceOnlyAPendingRiceCheck(bool waitingForRice)
    {
        var events = new List<string>();
        using var daily = new DailySequence(_ => { }, clock: () => Start);
        int visits = 0;
        daily.AddLongRunning("忍村试炼", () =>
        {
            ++visits;
            var done = new LongActivity([]);
            return new(done, done, Task.CompletedTask, () => events.Add("village"),
                () => waitingForRice ? Start.AddMinutes(150) : null);
        }, periodic: true);
        daily.Add("小屋修炼", () =>
        {
            var done = new LongActivity([]);
            return new(done, done, Task.CompletedTask, () =>
            {
                events.Add("house");
                daily.RecheckSooner("忍村试炼", Start);
            }, () => Start.AddHours(23));
        }, periodic: true);
        var race = new LongActivity(events);
        daily.AddLongRunning("周末竞速", () => new(race, race, race.Completion, () => { }));
        await RunUntilRaceStarts(daily, race);
        Assert.Equal(waitingForRice ? 2 : 1, visits);
        Assert.Equal(waitingForRice ? ["village", "house", "village"] : new[] { "village", "house" }, events);
    }

    private static async Task RunUntilRaceStarts(DailySequence daily, LongActivity race)
    {
        using var touch = new TouchLoop(new MockTouch());
        await touch.Initialized;
        long until = Qpc.Now + Qpc.Milliseconds(3000);
        for (long seq = 1; race.Decisions < 2 && Qpc.Now < until; seq++)
        {
            Assert.True(touch.TryStamp(seq, out var frame));
            daily.Recognize(frame, []);
            daily.Decide(frame, touch);
            await Task.Delay(3);
        }
        Assert.True(race.Decisions >= 2);
    }

    [Fact]
    public void LongActivityWithoutCheckpointCannotTakeTheInputLoop()
    {
        var policy = new NoCheckpoint();
        using var resources = new LongActivity([]);
        Assert.Throws<InvalidOperationException>(() => DailySequence.ValidateLongActivity(
            new(policy, resources, policy.Pending, () => { })));
        Assert.Equal(1, resources.DisposeCount);
    }

    private sealed class NoCheckpoint : IFramePolicy
    {
        public Task Pending { get; } = new TaskCompletionSource().Task;
        public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels) { }
        public void Decide(FrameStamp stamp, TouchLoop touch) =>
            throw new InvalidOperationException("A policy without a checkpoint must never decide.");
    }

    private const string BrawlFrames = "tests/fixtures/evidence/2026-12-05/weekend-brawl-152-live";
    private const string HomeFrame = "tests/fixtures/evidence/2026-11-29/ocr-static/04-home.png";

    private static string Repository()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "worker/Ninja3Worker.csproj"))) return dir.FullName;
        throw new DirectoryNotFoundException("mumu-sflow");
    }

    [BrawlHandoffFixture]
    public async Task BrawlUsesRecognizedExitPagesBeforeParkingWithoutStartingAnotherMatch()
    {
        string repo = Repository();
        string assets = Path.Combine(repo, "assets");
        string Frame(string name) => Path.Combine(repo, BrawlFrames, name + ".png");
        ReplayStep[] steps = [
            new(Frame("lobby"), 50, 45), new(Frame("intro"), 65, 55),
            new(Frame("hall"), 50, 45), new(Path.Combine(repo, HomeFrame))];
        var pixels = steps.Select(step =>
        {
            using var image = Cv2.ImRead(step.File);
            return SimulationReplay.ToCapture(image);
        }).ToArray();
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        var matches = new WeekendMatchProgress();
        long elapsed = Qpc.Now;
        using var brawl = new WeekendBrawl(assets, ocr, "unlimited", matches, _ => { },
            () => throw new InvalidOperationException("No match was played."), () => Start, progressClock: () => elapsed);
        var device = new ReplayDevice(steps, pixels);
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        brawl.RequestHandoff(true);
        int lastIndex = 0;
        for (long i = 1; i <= 350 && !brawl.Parked; i++)
        {
            Assert.True(touch.TryStamp(i, out var frame));
            int nextIndex = device.Index;
            if (lastIndex != nextIndex)
            {
                elapsed += Qpc.Milliseconds(1000);
                lastIndex = nextIndex;
            }
            brawl.Recognize(frame, pixels[nextIndex]);
            brawl.Decide(frame, touch);
            await Task.Delay(5);
        }
        Assert.True(brawl.Parked);
        Assert.False(brawl.Completion.IsCompleted);
        Assert.Equal(3, device.Index);
        Assert.Equal(0, matches.Completed);
        brawl.Resume();
        Assert.False(brawl.Parked);
    }

    private const string StaticFrames = "tests/fixtures/evidence/2026-11-29/ocr-static";

    [MenuHandoffFixtures]
    public async Task WorkshopAndOniYieldFromTheirLobbiesWithoutCompletingTheirGoals()
    {
        string repo = Repository();
        string assets = Path.Combine(repo, "assets");
        string Frame(string name) => Path.Combine(repo, StaticFrames, name + ".png");
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var oni = new WeekendOni(assets, ocr, 0, _ => { }, clock: () => Start);
        await Check(oni, oni, oni.Completion, [new(Frame("15-oni-levels"), 62, 48),
            new(Frame("17-oni-intro-back"), 77, 53), new(Frame("30-home-again"))]);
        using var workshop = new CreativeWorkshop(assets, ocr, _ => { }, clock: () => Start);
        await Check(workshop, workshop, workshop.Completion, [new(Frame("06-workshop-home"), 57, 45),
            new(Frame("05-hall"), 77, 53), new(Frame("30-home-again"))]);

        static async Task Check(IFramePolicy policy, IDeferredActivityHandoff checkpoint, Task completion, ReplayStep[] steps)
        {
            var pixels = steps.Select(step =>
            {
                using var image = Cv2.ImRead(step.File);
                return SimulationReplay.ToCapture(image);
            }).ToArray();
            var device = new ReplayDevice(steps, pixels);
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            checkpoint.RequestHandoff(true);
            long deadline = Qpc.Now + Qpc.Milliseconds(6000);
            for (long i = 1; !checkpoint.Parked && Qpc.Now < deadline; i++)
            {
                Assert.True(touch.TryStamp(i, out var frame));
                policy.Recognize(frame, pixels[device.Index]);
                policy.Decide(frame, touch);
                await Task.Delay(12);
            }
            Assert.True(checkpoint.Parked);
            Assert.False(completion.IsCompleted);
            Assert.Equal(steps.Length - 1, device.Index);
            checkpoint.Resume();
            Assert.False(checkpoint.Parked);
        }
    }

    private sealed class MenuHandoffFixturesAttribute : FactAttribute
    {
        public MenuHandoffFixturesAttribute()
        {
            string repo = Repository();
            if (new[] { "15-oni-levels", "17-oni-intro-back", "30-home-again", "06-workshop-home", "05-hall" }
                .Any(name => !File.Exists(Path.Combine(repo, StaticFrames, name + ".png"))) ||
                !File.Exists(Path.Combine(repo, "assets/workshop/ten-games.png")))
                Skip = "需要本地鬼族和工坊导航回放素材。";
        }
    }

    private sealed class BrawlHandoffFixtureAttribute : FactAttribute
    {
        public BrawlHandoffFixtureAttribute()
        {
            string repo = Repository();
            if (!File.Exists(Path.Combine(repo, HomeFrame)) ||
                !File.Exists(Path.Combine(repo, "assets/weekend-brawl/start.png")) ||
                new[] { "lobby", "intro", "hall" }.Any(name => !File.Exists(Path.Combine(repo, BrawlFrames, name + ".png"))))
                Skip = "需要本地乱斗大厅、介绍、集会所和主页回放素材。";
        }
    }

    internal sealed class LongActivity(List<string> events, bool finishOnResume = true) : IFramePolicy, IDeferredActivityHandoff, IDisposable
    {
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Safe { get; set; }
        public bool AtHome { get; set; }
        public bool IsExtra => false;
        public bool Parked { get; private set; }
        public bool Requested { get; private set; }
        public bool Leaving { get; private set; }
        public int Decisions { get; private set; }
        public int DisposeCount;
        public Task Completion => completion.Task;
        public void Complete() => completion.SetResult();
        public void RequestHandoff(bool requested) => Requested = requested;
        public void Resume()
        {
            Parked = Leaving = Requested = Safe = AtHome = false;
            events.Add("resumed");
            if (finishOnResume) Complete();
        }
        public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels) { }
        public void Decide(FrameStamp stamp, TouchLoop touch)
        {
            Decisions++;
            if (!Leaving && Requested && Safe)
            {
                Leaving = true;
                events.Add("settled");
            }
            if (Leaving && AtHome)
            {
                Parked = true;
                events.Add("home");
            }
        }
        public void Dispose() => DisposeCount++;
    }
}
