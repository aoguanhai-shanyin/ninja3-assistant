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

    private sealed class LongActivity(List<string> events) : IFramePolicy, IDeferredActivityHandoff, IDisposable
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
        public void RequestHandoff(bool requested) => Requested = requested;
        public void Resume()
        {
            Parked = false;
            events.Add("resumed");
            completion.SetResult();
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
