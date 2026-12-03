using System.Collections.Concurrent;
using OpenCvSharp;

namespace Ninja3Worker;

internal static partial class ActivitySettlementReplay
{
    private static async Task<object> VerifyNavigationTimeout(string repository, string assets)
    {
        const string scenes = "tests/fixtures/runtime/intelligence-simulation/runs/20261123-103048-947400/";
        using var homeImage = Cv2.ImRead(Path.Combine(repository, scenes, "000000-home-home.png"));
        using var hallImage = Cv2.ImRead(Path.Combine(repository, scenes, "000002-hall-hall.png"));
        var home = SimulationReplay.ToCapture(homeImage);
        var hall = SimulationReplay.ToCapture(hallImage);
        byte[] loading = new byte[FrameLoop.BufferSize];
        var started = new ConcurrentQueue<string>();
        var messages = new List<string>();
        using var navigation = new TaskMenuNavigation(assets);
        using var tasks = new DailySequence(messages.Add, retryDelay: 0, navigation: navigation);
        tasks.Add("一", () => { started.Enqueue("一"); return null; });
        tasks.Add("二", () => { started.Enqueue("二"); return null; });
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0, epoch = Qpc.Now - Qpc.Milliseconds(180_000);
        Present(loading, 0);
        Present(loading, 41);
        Present(hall, 42);
        Present(loading, 47);
        tasks.WaitForLogin();
        Present(loading, 91);
        if (messages.Any(m => m.Contains("超时")) || !started.IsEmpty)
            throw new InvalidOperationException("Cold start or re-login used a task's navigation timeout.");
        Present(hall, 92);
        Present(loading, 134);
        for (int i = 0; i < 30 && !tasks.Completion.IsCompleted; i++)
        {
            Present(home, 135 + i);
            await Task.Delay(10);
        }
        if (!tasks.Completion.IsCompletedSuccessfully || !started.SequenceEqual(["二", "一"]) ||
            messages.Count(m => m.Contains("超时")) != 1 || device.DownCount != 0)
            throw new InvalidOperationException($"Navigation did not skip then retry: {string.Join(", ", messages)}");
        return new { verified = true, untouchedDuringColdStart = true, resumedAfterLogin = true, started = started.ToArray() };

        void Present(byte[] frame, int elapsedSeconds)
        {
            if (!touch.TryStamp(++sequence, out var stamp)) throw new InvalidOperationException("Unable to stamp navigation replay.");
            stamp = stamp with { CapturedAt = epoch + Qpc.Milliseconds(elapsedSeconds * 1000) };
            tasks.Recognize(stamp, frame);
            tasks.Decide(stamp, touch);
        }
    }
}
