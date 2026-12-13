using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class BountyReadyLatencyTests
{
    private const string Room = "tests/fixtures/experiments/2026-11-30/bounty-alt-final-pair/152-08-18-21.png";
    private const string Prepared = "tests/fixtures/evidence/2026-11-27/daily-exploration/200008.png";
    private const string Assets = "assets";

    [LocalReadyReplay]
    public async Task InvitedGuestReadiesOnFirstFreshRoomFrameAtOneFps()
    {
        string root = Repository!.FullName;
        using var image = Cv2.ImRead(Path.Combine(root, Room));
        byte[] capture = SimulationReplay.ToCapture(image);
        await using var ocr = new OcrQueue(simulatedDelayMs: 30);
        using var guest = new DailyBounty(Path.Combine(root, Assets), ocr, 'A', null, false, false, invitedMatch: true);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;

        Tick(1); // Recognize the room and retire the old input generation.
        Assert.Equal(GameScene.TeamRoom, guest.Scene);
        Assert.Equal(CaptureContext.Work, guest.CaptureMode);
        Assert.Equal(0, device.DownCount);

        await Task.Delay(1000);
        Tick(2); // First actionable frame at 1 FPS, not the following OCR confirmation frame.
        Assert.True(device.Entered.Wait(500), $"No ready press on frame 2; OCR submissions: {ocr.Submissions}.");
        Assert.Equal(0, ocr.Submissions);
        Assert.InRange(device.LastPoint.X, 1080, 1180);
        Assert.InRange(device.LastPoint.Y, 620, 695);

        // No ready-to-prepared recording for this room: reuse the real prepared
        // button pixels in the same room so only the relevant control changes.
        using var prepared = Cv2.ImRead(Path.Combine(root, Prepared));
        var preparedButton = new Rect(1009, 639, 200, 50);
        using var buttonPixels = new Mat(prepared, preparedButton);
        using var roomButton = new Mat(image, preparedButton);
        buttonPixels.CopyTo(roomButton);
        capture = SimulationReplay.ToCapture(image);

        await Task.Delay(1000);
        Tick(3);
        Assert.Equal(GameScene.TeamRoom, guest.Scene);
        Assert.Equal(0, ocr.Submissions);
        Assert.Equal(1, device.DownCount);

        void Tick(long sequence)
        {
            Assert.True(touch.TryStamp(sequence, out var stamp));
            guest.Recognize(stamp, capture);
            guest.Decide(stamp, touch);
        }
    }

    [LocalReadyReplay]
    public async Task GuestFastPathRejectsWrongGradeAndStaleRoomFrame()
    {
        string root = Repository!.FullName;
        using var image = Cv2.ImRead(Path.Combine(root, Room));
        byte[] capture = SimulationReplay.ToCapture(image);
        await Check('S', stale: false);
        await Check('A', stale: true);

        async Task Check(char grade, bool stale)
        {
            await using var ocr = new OcrQueue(simulatedDelayMs: 30);
            using var guest = new DailyBounty(Path.Combine(root, Assets), ocr, grade, null, false, false, invitedMatch: true);
            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            await touch.Initialized;

            Tick(1, stale: false);
            Assert.Equal(GameScene.TeamRoom, guest.Scene);
            await Task.Delay(1000);
            Tick(2, stale);
            Assert.False(device.Entered.Wait(100));

            void Tick(long sequence, bool stale)
            {
                Assert.True(touch.TryStamp(sequence, out var stamp));
                if (stale) stamp = stamp with { CapturedAt = stamp.CapturedAt - Qpc.Milliseconds(300) };
                guest.Recognize(stamp, capture);
                guest.Decide(stamp, touch);
            }
        }
    }

    private static DirectoryInfo? Repository
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "Ninja3Assistant.slnx"))) return dir;
            return null;
        }
    }

    private sealed class LocalReadyReplayAttribute : FactAttribute
    {
        public LocalReadyReplayAttribute()
        {
            if (Repository is not { } repo || !File.Exists(Path.Combine(repo.FullName, Room)) ||
                !File.Exists(Path.Combine(repo.FullName, Prepared)) ||
                !File.Exists(Path.Combine(repo.FullName, Assets, "bounty-daily", "room-grade-A.png")))
                Skip = "需要本地 152 进队待准备帧与正式识别资源。";
        }
    }
}
