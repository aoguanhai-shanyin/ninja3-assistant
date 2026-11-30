using System.Diagnostics;
using OpenCvSharp;

namespace Ninja3Worker;

internal static class RegionalBossPerformanceReplay
{
    private sealed record FrameSample(long Frame, double RecognizeMs, double DecideMs);

    public static async Task<object> Verify(string repository, string assets, int targetFramesPerSecond = 30)
    {
        const string fixture = "tests/fixtures/experiments/2026-11-27/regional-boss-listening/live-region-listening.png";
        if (targetFramesPerSecond is < 1 or > FrameLoop.FullRate)
            throw new ArgumentOutOfRangeException(nameof(targetFramesPerSecond));
        using var image = Cv2.ImRead(Path.Combine(repository, fixture), ImreadModes.Color);
        Check(!image.Empty() && image.Size() == new Size(1280, 720), "Missing the fixed real regional-listening screenshot.");
        using var bgra = new Mat();
        Cv2.CvtColor(image, bgra, ColorConversionCodes.BGR2BGRA);
        Check(RegionalBossChat.Visible(bgra), "The performance fixture is not a recognized chat panel.");
        byte[] pixels = Simulation.ToCapture(image);
        var directory = Directory.CreateTempSubdirectory("ninja3-regional-performance-");
        try
        {
            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            await using var ocr = new OcrQueue(assets);
            var progress = new DailyProgress(directory.FullName, 1, directory.FullName);
            List<string> status = [];
            using var policy = new RegionalBoss(assets, ocr, progress, status: status.Add);
            long sequence = 0;
            var warmup = Stopwatch.StartNew();
            do
            {
                Feed();
                Check(device.DownCount == 0, "The fixed listening fixture caused a mock action during warmup.");
                await Task.Delay(33);
                if (warmup.ElapsedMilliseconds >= 2000 && Listening()) break;
            } while (warmup.ElapsedMilliseconds < 8000);
            warmup.Stop();
            Check(Listening(), "The real OCR fixture did not reach the persistent-listening state during warmup.");
            Check(policy.CaptureRate == FrameLoop.FullRate, "Regional recruitment must keep full-speed capture.");
            object ocrBefore = ocr.Metrics();
            using var process = Process.GetCurrentProcess();
            process.Refresh();
            TimeSpan cpuBefore = process.TotalProcessorTime;
            long allocationBefore = GC.GetTotalAllocatedBytes(precise: true);
            long started = Stopwatch.GetTimestamp();
            long nextFrame = started;
            long interval = Stopwatch.Frequency / targetFramesPerSecond;
            List<FrameSample> frames = [];
            while (Stopwatch.GetElapsedTime(started).TotalSeconds < 10)
            {
                frames.Add(Feed());
                nextFrame += interval;
                long now = Stopwatch.GetTimestamp();
                if (nextFrame > now)
                    await Task.Delay(Stopwatch.GetElapsedTime(now, nextFrame));
                else
                    nextFrame = now;
            }
            long ended = Stopwatch.GetTimestamp();
            process.Refresh();
            TimeSpan cpuAfter = process.TotalProcessorTime;
            long allocationAfter = GC.GetTotalAllocatedBytes(precise: true);
            object ocrAfter = ocr.Metrics();
            double wallMs = Stopwatch.GetElapsedTime(started, ended).TotalMilliseconds;
            double cpuMs = (cpuAfter - cpuBefore).TotalMilliseconds;
            int logicalProcessors = Environment.ProcessorCount;
            Check(device.DownCount == 0 && !policy.Completion.IsCompleted && !policy.Parked &&
                progress.ReadRegionalBossWins(DailyProgress.GameDay(DateTimeOffset.UtcNow)) == 0,
                "Performance sampling changed the listening state or progress.");
            return new { verified = true, benchmark = true, gameInput = "MockTouch only", fixture,
                targetFramesPerSecond, warmupMs = warmup.Elapsed.TotalMilliseconds, frames = frames.Count,
                wallMs, cpuMs, logicalProcessors, singleCorePercent = cpuMs / wallMs * 100,
                taskManagerPercent = cpuMs / wallMs * 100 / logicalProcessors,
                actualFramesPerSecond = frames.Count / (wallMs / 1000), cpuMsPerFrame = cpuMs / frames.Count,
                allocatedMiB = (allocationAfter - allocationBefore) / (double)(1 << 20),
                workingSetMiB = process.WorkingSet64 / (double)(1 << 20), privateMiB = process.PrivateMemorySize64 / (double)(1 << 20),
                policyCaptureRate = policy.CaptureRate,
                recognize = Summary(frames.Select(frame => frame.RecognizeMs)),
                decide = Summary(frames.Select(frame => frame.DecideMs)), samples = frames,
                ocrBefore, ocrAfter, status = status.ToArray(),
                note = "Fixed input rate with late frames dropped; whole-process CPU includes OCR and MockTouch threads. " +
                    "Model loading and warmup are excluded. OCR snapshots can include a request in flight at either boundary. No performance pass threshold." };

            bool Listening() => status.Any(message => message.StartsWith("正在地区频道持续监听", StringComparison.Ordinal));
            FrameSample Feed()
            {
                Check(touch.TryStamp(++sequence, out var frame), "Mock input refused a performance frame.");
                long before = Stopwatch.GetTimestamp();
                policy.Recognize(frame, pixels);
                long recognized = Stopwatch.GetTimestamp();
                policy.Decide(frame, touch);
                long decided = Stopwatch.GetTimestamp();
                if (touch.Fault is { } error) throw new InvalidOperationException("Performance mock input failed.", error);
                return new(sequence, Stopwatch.GetElapsedTime(before, recognized).TotalMilliseconds,
                    Stopwatch.GetElapsedTime(recognized, decided).TotalMilliseconds);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static object Summary(IEnumerable<double> source)
    {
        double[] values = source.Order().ToArray();
        return new { count = values.Length, minMs = values[0], meanMs = values.Average(),
            p50Ms = values[(int)Math.Ceiling(values.Length * .5) - 1],
            p95Ms = values[(int)Math.Ceiling(values.Length * .95) - 1], maxMs = values[^1] };
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
