using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;
public sealed class FamilyBossLeaveTests
{
    private const string Frame = "tests/fixtures/evidence/2026-12-11/family-boss-152/leave-confirm.png";
    [LocalReplay]
    public async Task LeaveDialogTakesPriorityOverTheVisibleWaitingRoom()
    {
        string assets = Path.Combine(Root!, "assets");
        using var bgr = Cv2.ImRead(Path.Combine(Root!, Frame));
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(assets, dailyBounty: true, familyBossRoom: true);
        reader.PrepareUprightGray(rgba);
        Assert.Equal(new ScreenPoint(810, 525), FamilyBoss.FindLeaveConfirmation(reader, rgba));
        using var covered = rgba.Clone();
        Cv2.Rectangle(covered, new Rect(530, 340, 230, 55), Scalar.Black, -1);
        reader.PrepareUprightGray(covered);
        Assert.Null(FamilyBoss.FindLeaveConfirmation(reader, covered));
        using var noConfirm = rgba.Clone();
        Cv2.Rectangle(noConfirm, new Rect(724, 510, 26, 37), Scalar.Black, -1);
        reader.PrepareUprightGray(noConfirm);
        Assert.Null(FamilyBoss.FindLeaveConfirmation(reader, noConfirm));

        byte[] pixels = SimulationReplay.ToCapture(bgr);
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var task = new FamilyBoss(assets, ocr, false, _ => { });
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        Assert.True(touch.TryStamp(1, out var frame));
        task.Recognize(frame, pixels);
        task.Decide(frame, touch);
        Assert.True(device.Entered.Wait(500));
        Assert.Equal(new ScreenPoint(810, 525), device.LastPoint);
        Assert.Equal(0, ocr.Submissions);
    }
    private static string? Root
    {
        get
        {
            for (var p = new DirectoryInfo(AppContext.BaseDirectory); p is not null; p = p.Parent)
                if (File.Exists(Path.Combine(p.FullName, "Ninja3Assistant.slnx"))) return p.FullName;
            return null;
        }
    }
    private sealed class LocalReplayAttribute : FactAttribute
    {
        public LocalReplayAttribute()
        {
            if (Root is not { } p || !File.Exists(Path.Combine(p, Frame))) Skip = "需要本地 152 家族首领退队确认画面。";
        }
    }
}
