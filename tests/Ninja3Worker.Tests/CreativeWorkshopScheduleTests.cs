using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class CreativeWorkshopScheduleTests
{
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    private const string Preview = "tests/fixtures/evidence/2026-11-29/ocr-static/06-workshop-home.png";

    [Theory]
    [InlineData(3, 12, 0, false)]  // Thursday, after the tasks refresh
    [InlineData(4, 23, 59, false)]
    [InlineData(5, 8, 59, false)]
    [InlineData(5, 9, 0, true)]
    [InlineData(6, 0, 0, true)]
    [InlineData(6, 23, 59, true)]
    [InlineData(7, 0, 0, false)]
    public void ChallengesRunOnlyDuringTheBeijingWeekend(int day, int hour, int minute, bool open)
    {
        var utc = new DateTimeOffset(2026, 12, day, hour, minute, 0, Beijing).ToUniversalTime();
        Assert.Equal(open, CreativeWorkshop.IsOpen(utc));
    }

    [Fact]
    public void ThursdayRefreshKeepsSaturdayProgressKeyAndSaturdayWakeup()
    {
        var refresh = new DateTimeOffset(2026, 12, 3, 5, 0, 0, Beijing);
        var opening = new DateTimeOffset(2026, 12, 5, 9, 0, 0, Beijing);
        Assert.Equal(new DateOnly(2026, 11, 28), CreativeWorkshop.ChallengeWeek(refresh.AddTicks(-1)));
        Assert.Equal(new DateOnly(2026, 12, 5), CreativeWorkshop.ChallengeWeek(refresh));
        Assert.Equal(CreativeWorkshop.ChallengeWeek(refresh), CreativeWorkshop.ChallengeWeek(opening.AddDays(1)));
        Assert.Equal(opening, CreativeWorkshop.NextWeek(refresh));
        Assert.Equal(opening.AddDays(7), CreativeWorkshop.NextWeek(opening));
    }

    [LocalWorkshopPreview]
    public async Task AlreadySelectedThursdayPreviewYieldsToNextTaskWithoutInputOrProgress()
    {
        string root = Repository!;
        var thursday = new DateTimeOffset(2026, 12, 3, 12, 0, 0, Beijing);
        using var preview = Cv2.ImRead(Path.Combine(root, Preview));
        var pixels = SimulationReplay.ToCapture(preview);
        var directory = Directory.CreateTempSubdirectory("workshop-preview-");
        try
        {
            await using var ocr = new OcrQueue(simulatedDelayMs: 1);
            var dailyProgress = new DailyProgress(root, 0, directory.FullName);
            using var daily = new DailySequence(_ => { }, clock: () => thursday);
            string? result = null;
            // A running older Worker can already have selected the workshop when the policy is updated.
            daily.Add("创意工坊周任务", () =>
            {
                var workshop = new CreativeWorkshop(Path.Combine(root, "assets"), ocr, _ => { }, dailyProgress, () => thursday);
                return new(workshop, workshop, workshop.Completion, () => result = workshop.CompletionStatus,
                    () => CreativeWorkshop.NextWeek(thursday));
            });
            var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            daily.Add("后续任务", () => { next.SetResult(); return null; });
            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            long sequence = 0;
            long deadline = Qpc.Now + Qpc.Milliseconds(5000);
            while (!next.Task.IsCompleted && Qpc.Now < deadline && device.Presses.IsEmpty)
            {
                Assert.True(touch.TryStamp(++sequence, out var frame));
                daily.Recognize(frame, pixels);
                daily.Decide(frame, touch);
                await Task.Delay(2);
            }
            Assert.Empty(device.Presses);
            Assert.True(next.Task.IsCompletedSuccessfully);
            Assert.Contains("未开放", result);
            Assert.Equal(0, ocr.Submissions);
            Assert.Empty(directory.EnumerateFiles());
        }
        finally { directory.Delete(recursive: true); }
    }

    private static string? Repository
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "worker/Ninja3Worker.csproj"))) return dir.FullName;
            return null;
        }
    }

    private sealed class LocalWorkshopPreviewAttribute : FactAttribute
    {
        public LocalWorkshopPreviewAttribute()
        {
            if (Repository is not { } root || !File.Exists(Path.Combine(root, Preview)))
                Skip = "需要本地工坊页面回放截图。";
        }
    }
}
