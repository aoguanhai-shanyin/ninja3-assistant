using OpenCvSharp;

namespace Ninja3Worker;

internal static partial class ActivitySettlementReplay
{
    private sealed class NextDaily : IFramePolicy, IDisposable
    {
        public TaskCompletionSource Done { get; } = new();
        public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels) { }
        public void Decide(FrameStamp stamp, TouchLoop touch) => Done.TrySetResult();
        public void Dispose() { }
    }

    private static async Task<object> VerifyMaintenance(string repository, string assets, OcrQueue ocr)
    {
        const string root = "tests/fixtures/evidence/2026-12-17/maintenance/";
        byte[] closed = Read(root + "102629875-index1.png");
        byte[] expanded = Read(root + "102821827-index1.png");
        byte[] prayer = Read(root + "020714-before.png");
        byte[] faded = Read(root + "020714-trigger.png");
        long sequence = 0;
        await CheckNotice(prayer, faded, MaintenanceState.Closed);
        await CheckNotice(expanded, closed, MaintenanceState.Closed);
        await CheckNotice(closed, faded, MaintenanceState.None);
        // Remove only the transient band for the control frame, retaining the real portal and page anchors.
        byte[] courtyard = (byte[])closed.Clone();
        for (int y = 234; y < 284; y++)
            Array.Clear(courtyard, ((FrameLoop.Height - 1 - y) * FrameLoop.Width + 280) * 4, 720 * 4);
        var now = new DateTimeOffset(2026, 12, 17, 10, 26, 0, TimeSpan.FromHours(8));
        var messages = new List<string>();
        using var navigation = new TaskMenuNavigation(assets, ocr);
        using var daily = new DailySequence(messages.Add, clock: () => now, navigation: navigation);
        int started = 0, saved = 0, otherSaved = 0;
        daily.AddLongRunning("深渊备战", () =>
        {
            Interlocked.Increment(ref started);
            var policy = new AbyssPreparation(assets, ocr);
            return new(policy, policy, policy.Completion, () => Interlocked.Increment(ref saved));
        });
        daily.Add("家族首领", () =>
        {
            var next = new NextDaily();
            return new(next, next, next.Done.Task, () => Interlocked.Increment(ref otherSaved));
        }, afterOtherTasks: true);

        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        await Pump(() => device.UpCount == 1, () => courtyard);
        // The notice grows, then lingers over the same courtyard as the next task starts.
        await Pump(() => otherSaved == 1 || device.DownCount > 1, () => sequence % 2 == 0 ? closed : expanded);
        if (device.DownCount != 1 || device.LastPoint != new ScreenPoint(1141, 435) || saved != 0 ||
            messages.Count(m => m.Contains("维护")) != 1 || daily.Completion.IsCompleted)
            throw new InvalidOperationException($"Maintenance must stop portal taps and preserve progress. " +
                $"Presses: {string.Join(", ", device.Presses)}. {string.Join(" / ", messages)}");
        now = now.AddSeconds(299);
        for (int i = 0; i < 5; i++) await Tick(courtyard);
        if (started != 1 || daily.Completion.IsCompleted)
            throw new InvalidOperationException("Maintenance retry was lost or started early.");
        now = now.AddSeconds(1);
        await Pump(() => device.UpCount == 2, () => courtyard);
        if (started != 2 || device.LastPoint != new ScreenPoint(1141, 435) || saved != 0)
            throw new InvalidOperationException("The portal was not retried after maintenance.");
        return new { verified = true, fadedPrayer = true, changedPageRejected = true,
            started, saved, otherSaved, portalPresses = device.DownCount, messages };

        async Task CheckNotice(byte[] notice, byte[] next, MaintenanceState expected)
        {
            var reader = new MaintenanceNotice(ocr);
            long before = ocr.Submissions;
            if (reader.Read(new(++sequence, 1, Qpc.Now), notice) != MaintenanceState.Checking)
                throw new InvalidOperationException("The maintenance banner was not detected.");
            MaintenanceState state;
            do
            {
                await Task.Delay(20);
                state = reader.Read(new(++sequence, 1, Qpc.Now), next);
            } while (state == MaintenanceState.Checking);
            if (state != expected || ocr.Submissions != before + 1)
                throw new InvalidOperationException($"Expected one maintenance read yielding {expected}, got {state}.");
        }

        async Task Pump(Func<bool> ready, Func<byte[]> frame)
        {
            long until = Qpc.Now + Qpc.Milliseconds(8000);
            while (!ready() && Qpc.Now < until) await Tick(frame());
            if (!ready()) throw new TimeoutException($"{navigation.EntryDiagnostic}, {touch.Fault}, " +
                $"{string.Join(", ", device.Presses)}. {string.Join(" / ", messages)}");
        }

        async Task Tick(byte[] frame)
        {
            if (!touch.TryStamp(++sequence, out var stamp)) throw new InvalidOperationException("Touch stopped.");
            daily.Recognize(stamp, frame);
            daily.Decide(stamp, touch);
            await Task.Delay(15);
        }

        byte[] Read(string path)
        {
            using var image = Cv2.ImRead(Path.Combine(repository, path));
            if (image.Empty()) throw new FileNotFoundException(path);
            return SimulationReplay.ToCapture(image);
        }
    }
}
