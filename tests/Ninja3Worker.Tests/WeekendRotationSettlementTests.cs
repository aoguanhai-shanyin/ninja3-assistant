using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WeekendRotationSettlementTests
{
    private const string Folder = "tests/fixtures/evidence/2026-12-19/weekend-152/";
    private const string Animation = Folder + "145423-715.png", Result = Folder + "145440-211.png",
        Hall = Folder + "145505-752.png";
    private static readonly ScreenPoint Confirm = new(649, 677);

    [LocalReplay]
    public async Task DelayedOrderResultRetriesOnlyMissedPressThenReadsHallAgain()
    {
        using var hall = Load(Hall);
        using var result = Load(Result);
        var device = new MockTouch { ExpireOnce = [Confirm] };
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        await using var ocr = new OcrQueue(simulatedDelayMs: 10);
        using var rotation = Create(ocr);
        long sequence = 0;
        var hallPixels = SimulationReplay.ToCapture(hall);
        var resultPixels = SimulationReplay.ToCapture(result);
        Tick(hallPixels);
        Assert.Equal(1, ocr.Submissions);
        long end = Qpc.Now + Qpc.Milliseconds(4000);
        while (Volatile.Read(ref device.UpCount) == 0 && Qpc.Now < end)
        {
            Tick(resultPixels);
            await Task.Delay(35);
        }
        Assert.Equal(Confirm, Assert.Single(device.Presses));
        Assert.Empty(device.ExpireOnce!);
        await Task.Delay(950); // Beyond the ordinary menu tap interval.
        Tick(resultPixels);
        Tick(new byte[FrameLoop.BufferSize]);
        Tick(resultPixels);
        long beforeHall = ocr.Submissions;
        Tick(hallPixels);
        Assert.Equal(beforeHall + 1, ocr.Submissions);
        Assert.Single(device.Presses);
        Assert.False(rotation.Completion.IsCompleted);
        Assert.Null(rotation.RecheckAt);

        void Tick(byte[] pixels) => Feed(rotation, touch, ++sequence, pixels);
    }

    [LocalReplay]
    public async Task AnimationPartialSettlementAndInvitationOverlayCannotConfirm()
    {
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        await using var ocr = new OcrQueue(simulatedDelayMs: 10);
        using var rotation = Create(ocr);
        using var animation = Load(Animation);
        using var result = Load(Result);
        long sequence = 0;
        Feed(rotation, touch, ++sequence, SimulationReplay.ToCapture(animation));
        foreach (var missing in new[] { new Rect(570, 49, 255, 74), new Rect(500, 620, 300, 100) })
        {
            using var partial = result.Clone();
            Cv2.Rectangle(partial, missing, Scalar.Black, -1);
            Feed(rotation, touch, ++sequence, SimulationReplay.ToCapture(partial));
        }
        // The invitation can start appearing before both choices are visible.
        using var accept = Load("assets/invite-accept.png");
        using var choice = new Mat(result, new Rect(708, 493, accept.Width, accept.Height));
        accept.CopyTo(choice);
        Feed(rotation, touch, ++sequence, SimulationReplay.ToCapture(result));
        Assert.False(device.Entered.Wait(150));
        Assert.Empty(device.Presses);
        Assert.False(rotation.Completion.IsCompleted);
    }

    private static WeekendRotation Create(OcrQueue ocr) =>
        new(Path.Combine(Root!, "assets"), ocr, WeekendRotation.ParseOptions("multiplayer=unlimited"),
            (_, _) => throw new InvalidOperationException("未确认活动卡片时不应启动子活动。"), _ => { });

    private static void Feed(WeekendRotation rotation, TouchLoop touch, long sequence, byte[] pixels)
    {
        Assert.True(touch.TryStamp(sequence, out var frame));
        rotation.Recognize(frame, pixels);
        rotation.Decide(frame, touch);
    }

    private static Mat Load(string file) => Cv2.ImRead(Path.Combine(Root!, file));

    private static string? Root
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "worker/Ninja3Worker.csproj"))) return dir.FullName;
            return null;
        }
    }

    private sealed class LocalReplayAttribute : FactAttribute
    {
        public LocalReplayAttribute()
        {
            string[] files = [Animation, Result, Hall, "assets/bounty-daily/order-result-title.png",
                "assets/result-confirm.png", "assets/invite-accept.png", "assets/daily-cleanup/rank.png"];
            if (Root is not { } root || files.Any(file => !File.Exists(Path.Combine(root, file))))
                Skip = "需要 152 的召令结算、集会所实拍及导航素材。";
        }
    }
}
