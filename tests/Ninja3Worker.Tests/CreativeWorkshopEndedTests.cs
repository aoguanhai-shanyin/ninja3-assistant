using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class CreativeWorkshopEndedTests
{
    private const string ActiveFrames = "tests/fixtures/evidence/2026-11-29/ocr-static";
    private const string Ended = "tests/fixtures/evidence/2026-12-12/workshop/challenge-ended.png";
    private const string Template = "assets/workshop/challenge-ended.png";

    [LocalWorkshopEnded]
    public void EndedBadgesOnlyMatchWhenMultipleCardsAreClosed()
    {
        string root = Repository!;
        using var label = Cv2.ImRead(Path.Combine(root, Template), ImreadModes.Grayscale);
        using var ended = ReadUpright(root, Ended);
        using var open = ReadUpright(root, $"{ActiveFrames}/07-workshop-challenge.png");
        using var gray = new Mat();
        using var scores = new Mat();
        Assert.True(CreativeWorkshop.HasEndedBadges(ended, label, gray, scores));
        Assert.False(CreativeWorkshop.HasEndedBadges(open, label, gray, scores));

        using var oneBadge = open.Clone();
        var region = new Rect(375, 643, 78, 33);
        using var source = new Mat(ended, region);
        using var target = new Mat(oneBadge, region);
        source.CopyTo(target);
        Assert.False(CreativeWorkshop.HasEndedBadges(oneBadge, label, gray, scores));
    }

    [LocalWorkshopEnded]
    public async Task VerifiedEndedChallengeReturnsHomeAndDefersWithoutOcrOrProgress()
    {
        string root = Repository!;
        var saturday = new DateTimeOffset(2026, 12, 12, 13, 11, 0, TimeSpan.FromHours(8));
        using var closed = Cv2.ImRead(Path.Combine(root, Ended));
        using var hall = Cv2.ImRead(Path.Combine(root, ActiveFrames, "05-hall.png"));
        using var home = Cv2.ImRead(Path.Combine(root, ActiveFrames, "04-home.png"));
        var closedPixels = SimulationReplay.ToCapture(closed);
        var hallPixels = SimulationReplay.ToCapture(hall);
        var homePixels = SimulationReplay.ToCapture(home);
        var directory = Directory.CreateTempSubdirectory("workshop-ended-");
        try
        {
            await using var ocr = new OcrQueue(simulatedDelayMs: 1);
            var messages = new List<string>();
            var progress = new DailyProgress(root, 0, directory.FullName);
            using var workshop = new CreativeWorkshop(Path.Combine(root, "assets"), ocr, messages.Add, progress, () => saturday);
            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            long seq = 0;
            long deadline = Qpc.Now + Qpc.Milliseconds(5000);
            while (!workshop.Completion.IsCompleted && Qpc.Now < deadline)
            {
                Assert.True(touch.TryStamp(++seq, out var frame));
                var pixels = device.Presses.Count switch { 0 => closedPixels, 1 => hallPixels, _ => homePixels };
                workshop.Recognize(frame, pixels);
                workshop.Decide(frame, touch);
                await Task.Delay(20);
            }

            Assert.Equal(new[] { new ScreenPoint(57, 45), new ScreenPoint(77, 53) }, device.Presses);
            Assert.Contains(messages, value => value.Contains("本期工坊挑战已结束"));
            Assert.True(workshop.Completion.IsFaulted);
            var error = Assert.IsType<ActivityDeferredTodayException>(workshop.Completion.Exception!.GetBaseException());
            Assert.Contains("等待下期", error.Message);
            Assert.Equal(0, ocr.Submissions);
            Assert.Empty(directory.EnumerateFiles());
        }
        finally { directory.Delete(recursive: true); }
    }

    private static Mat ReadUpright(string root, string relative)
    {
        using var bgr = Cv2.ImRead(Path.Combine(root, relative));
        var rgba = new Mat();
        Cv2.CvtColor(bgr, rgba, ColorConversionCodes.BGR2RGBA);
        return rgba;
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

    private sealed class LocalWorkshopEndedAttribute : FactAttribute
    {
        public LocalWorkshopEndedAttribute()
        {
            if (Repository is not { } root || new[] { Ended, Template,
                    $"{ActiveFrames}/04-home.png", $"{ActiveFrames}/05-hall.png",
                    $"{ActiveFrames}/07-workshop-challenge.png" }.Any(file => !File.Exists(Path.Combine(root, file))))
                Skip = "需要本地工坊进行中与结束页面回放。";
        }
    }
}
