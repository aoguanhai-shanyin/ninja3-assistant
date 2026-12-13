using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using OpenCvSharp;

namespace Ninja3Worker;

// A policy may spend one observation on one physical button. The touch loop remains the only device writer.
internal sealed class HayabusaLearningControl(Action<string, object> publish, bool recordPlayfield = false,
    Func<Mat, (ScreenPoint? Ready, ScreenPoint? FollowUp)>? readNinjutsu = null)
{
    private readonly object gate = new();
    internal bool RetryUnspentWeapons { get; init; }
    internal bool RecordWeaponHud { get; init; }
    private GameScreen? offer;
    private TouchLoop? device;
    private ScreenPoint? offeredNinjutsu;
    private ScreenPoint? previousNinjutsu;
    private long previousNinjutsuGeneration;
    private long emitted, lastImage, lastClock;

    public void Clear()
    {
        lock (gate)
        {
            offer = null;
            device = null;
            previousNinjutsu = null;
        }
    }

    public void Observe(GameScreen screen, Mat rgba, TouchLoop touch, long imageAt)
    {
        if (screen.DodgeControls is null) { Clear(); return; }
        var frame = screen.Frame;
        ScreenPoint? ninjutsu, ninjutsuFollowUp;
        lock (gate)
        {
            if (offer is { } previous && (previous.Frame.Generation != frame.Generation ||
                previous.DodgeControls != screen.DodgeControls)) offer = null;
            if (imageAt == lastImage || frame.CapturedAt - emitted < Qpc.Milliseconds(100) ||
                offer is { } pending && Qpc.Now - pending.Frame.CapturedAt < Qpc.Milliseconds(180)) return;
            var seen = readNinjutsu?.Invoke(rgba) ?? default;
            ninjutsuFollowUp = seen.FollowUp;
            ninjutsu = previousNinjutsu == seen.Ready && previousNinjutsuGeneration == frame.Generation &&
                frame.CapturedAt - emitted <= Qpc.Milliseconds(500) ? seen.Ready : null;
            previousNinjutsu = seen.Ready;
            previousNinjutsuGeneration = frame.Generation;
            offeredNinjutsu = ninjutsu;
            offer = screen;
            device = touch;
            lastImage = imageAt;
            emitted = frame.CapturedAt;
        }
        string? clock = null;
        if (frame.CapturedAt - lastClock >= Qpc.Milliseconds(1000))
        {
            using var area = new Mat(rgba, new Rect(560, 10, 186, 48));
            using var gray = area.CvtColor(ColorConversionCodes.RGBA2GRAY);
            var bytes = new byte[gray.Total()];
            Marshal.Copy(gray.Data, bytes, 0, bytes.Length);
            clock = Convert.ToBase64String(bytes);
            lastClock = frame.CapturedAt;
        }
        string? playfield = null, ninjutsuHud = null, weaponHud = null;
        if (recordPlayfield)
        {
            using var region = new Mat(rgba, new Rect(0, 60, 1280, 520));
            using var small = region.Resize(new Size(320, 130), interpolation: InterpolationFlags.Area);
            using var bgr = small.CvtColor(ColorConversionCodes.RGBA2BGR);
            Cv2.ImEncode(".jpg", bgr, out byte[] jpeg, new ImageEncodingParam(ImwriteFlags.JpegQuality, 80));
            playfield = Convert.ToBase64String(jpeg);
            if (readNinjutsu is not null)
            {
                using var hud = new Mat(rgba, new Rect(0, 0, 180, 440));
                using var hudBgr = hud.CvtColor(ColorConversionCodes.RGBA2BGR);
                Cv2.ImEncode(".jpg", hudBgr, out var hudJpeg, new ImageEncodingParam(ImwriteFlags.JpegQuality, 90));
                ninjutsuHud = Convert.ToBase64String(hudJpeg);
            }
            if (RecordWeaponHud)
            {
                using var slots = new Mat(rgba, new Rect(320, 566, 642, 124));
                using var slotsBgr = slots.CvtColor(ColorConversionCodes.RGBA2BGR);
                Cv2.ImEncode(".jpg", slotsBgr, out var bytes, new ImageEncodingParam(ImwriteFlags.JpegQuality, 90));
                weaponHud = Convert.ToBase64String(bytes);
            }
        }
        publish("hayabusa_observation", new { screen, frequency = Stopwatch.Frequency, clock, playfield, ninjutsu, ninjutsuFollowUp, ninjutsuHud, weaponHud,
            publishedAt = Qpc.Now });
    }

    public void Receive(JsonElement message)
    {
        long receivedAt = Qpc.Now;
        if (!Number("sequence", out var sequence) || !Number("generation", out var generation) ||
            !Number("action", out var action) || action is < 0 or > 2)
        {
            publish("command_error", "hayabusa_action 需要 sequence、generation 和 0~2 的 action。");
            return;
        }
        Task<bool>? press = null;
        TouchDownTiming timing = new();
        bool cast = message.TryGetProperty("ninjutsu", out var request) && request.ValueKind == JsonValueKind.True;
        ScreenPoint? skillPoint = null;
        Task<bool>? skillPress = null;
        TouchDownTiming skillTiming = new();
        bool accepted = false;
        lock (gate)
        {
            if (offer is { } screen && screen.Frame.Sequence == sequence && screen.Frame.Generation == generation)
            {
                offer = null;
                if (device is { } touch && touch.IsCurrent(screen.Frame) &&
                    Qpc.Now - screen.Frame.CapturedAt < Qpc.Milliseconds(175))
                {
                    if (action == 0) accepted = true;
                    else
                        press = Tap(new ScreenPoint(action == 1 ? 190 : 1090, 630), 5, 25, timing);
                    if (cast && offeredNinjutsu is { } pointForSkill)
                    {
                        skillPoint = pointForSkill;
                        skillPress = Tap(pointForSkill, 3, 15, skillTiming);
                    }

                    Task<bool>? Tap(ScreenPoint point, int finger, int holdMs, TouchDownTiming down)
                    {
                        var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        return screen.TapAt(point, touch, finger, holdMs, receipt, down) ? receipt.Task : null;
                    }
                }
            }
        }
        _ = Confirm("hayabusa_action", press, timing, accepted, null);
        if (cast) _ = Confirm("hayabusa_ninjutsu", skillPress, skillTiming, false, skillPoint);

        async Task Confirm(string kind, Task<bool>? pending, TouchDownTiming down, bool delivered, ScreenPoint? point)
        {
            if (pending is not null)
            {
                try { delivered = await pending.ConfigureAwait(false); }
                catch (OperationCanceledException) { delivered = false; }
            }
            publish(kind, new { sequence, generation, action, delivered, receivedAt, point, frequency = Stopwatch.Frequency,
                startedQpc = delivered && pending is not null ? Volatile.Read(ref down.Started) : (long?)null });
        }
        bool Number(string name, out long number)
        {
            number = 0;
            return message.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number &&
                property.TryGetInt64(out number);
        }
    }
}
