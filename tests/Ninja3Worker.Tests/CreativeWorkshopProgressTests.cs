using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class CreativeWorkshopProgressTests
{
    private const string Tasks = "tests/fixtures/evidence/2026-11-29/ocr-static/08-workshop-tasks.png";

    [LocalWorkshopOcr]
    public async Task OpenSaturdayTaskReadsRemainingProgressAndClosesPanel()
    {
        string assets = Path.Combine(Repository!, "assets");
        using var page = Cv2.ImRead(Path.Combine(Repository!, Tasks));
        // Replace only the claimed badge on the ten-game task with a pending progress row.
        using var progress = new Mat(page, new Rect(861, 248, 257, 82));
        using var target = new Mat(page, new Rect(861, 456, 257, 82));
        progress.CopyTo(target);
        var fill = page.At<Vec3b>(475, 1010);
        Cv2.Rectangle(page, new Rect(1005, 458, 108, 39), new Scalar(fill.Item0, fill.Item1, fill.Item2), -1);
        Cv2.PutText(page, "3/10", new Point(1014, 488), HersheyFonts.HersheySimplex, .9, new Scalar(95, 55, 22), 2, LineTypes.AntiAlias);
        var pixels = SimulationReplay.ToCapture(page);
        var messages = new List<string>();
        var saturday = new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.FromHours(8));
        await using var ocr = new OcrQueue(assets);
        using var workshop = new CreativeWorkshop(assets, ocr, messages.Add, clock: () => saturday);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        long deadline = Qpc.Now + Qpc.Milliseconds(8000);
        while (device.Presses.IsEmpty && Qpc.Now < deadline)
        {
            Assert.True(touch.TryStamp(++sequence, out var frame));
            workshop.Recognize(frame, pixels);
            workshop.Decide(frame, touch);
            await Task.Delay(40);
        }
        Assert.Contains("创意工坊单人游玩 3/10。", messages);
        Assert.Equal(new ScreenPoint(1146, 78), Assert.Single(device.Presses));
        Assert.False(workshop.Completion.IsCompleted);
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

    private sealed class LocalWorkshopOcrAttribute : FactAttribute
    {
        public LocalWorkshopOcrAttribute()
        {
            if (Repository is not { } root || !File.Exists(Path.Combine(root, Tasks)) ||
                !File.Exists(Path.Combine(root, "assets/ocr/ppocrv6-small/det.onnx")))
                Skip = "需要本地工坊每周任务画面和 OCR 模型。";
        }
    }
}
