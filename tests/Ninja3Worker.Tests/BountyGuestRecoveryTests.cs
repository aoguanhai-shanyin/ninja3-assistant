using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class BountyGuestRecoveryTests
{
    private const string Root = "tests/fixtures/evidence/2026-12-09/bounty-invite-152/";
    private const string Victory = "tests/fixtures/evidence/2026-12-01/regional-settlement/bounty-victory.png";
    private const string Combat = "tests/fixtures/evidence/2026-12-05/weekend-brawl-152-live/battle.png";

    [LocalReplay]
    public async Task ActiveGuestReleasesHomeWithoutClaimingAnUnseenSettlement()
    {
        string assets = Path.Combine(Repository!.FullName, "assets");
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        var statuses = new List<string>();
        using var guest = new DailyBounty(assets, ocr, 'S', null, false, false, invitedMatch: true, status: statuses.Add);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;

        using var guard = new PresetConfirmation(ocr, guest, systemAssets: assets);
        long seq = 0;
        byte[] combat = Capture(Combat);
        Tick(combat);
        Tick(combat);
        Assert.Equal(GameScene.Battle, guest.Scene);
        Assert.Contains("受邀的S级悬赏已开战。", statuses);
        Tick(Capture(Root + "lobby-1.png"));
        Assert.Equal(GameScene.Home, guest.Scene);
        Assert.Equal(CaptureContext.Work, guest.CaptureMode);
        Tick(Capture(Root + "lobby-2.png"));
        Assert.True(guest.Completion.IsCompletedSuccessfully, string.Join(" | ", statuses));
        Assert.False(guest.FinishedInvitedRound);
        Assert.Equal(0, ocr.Submissions);

        void Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++seq, out var stamp));
            guard.Recognize(stamp, pixels);
            guard.Decide(stamp, touch);
        }
    }

    [LocalReplay]
    public async Task GuestAllowsBriefMissingHudButYieldsOnPersistentUnrecognizedFrames()
    {
        string assets = Path.Combine(Repository!.FullName, "assets");
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var guest = new DailyBounty(assets, ocr, 'S', null, false, false, invitedMatch: true);
        using var touch = new TouchLoop(new MockTouch());
        await touch.Initialized;
        byte[] combat = Capture(Combat);
        var unknown = new byte[FrameLoop.BufferSize];
        long seq = 0, origin = Qpc.Now;

        Tick(combat, 0);
        Tick(combat, 100);
        Assert.Equal(GameScene.Battle, guest.Scene);
        Tick(unknown, 200);
        Tick(unknown, 2500);
        Assert.False(guest.Completion.IsCompleted);
        Tick(combat, 3000);
        Tick(combat, 3100);
        Assert.Equal(GameScene.Battle, guest.Scene);

        Tick(unknown, 4000);
        Tick(unknown, 23_999);
        Assert.False(guest.Completion.IsCompleted);
        Tick(unknown, 24_000);
        Assert.True(guest.Completion.IsFaulted);
        Assert.Contains("未确认结算", guest.Completion.Exception!.GetBaseException().Message);
        Assert.False(guest.FinishedInvitedRound);
        Assert.Equal(0, ocr.Submissions);

        void Tick(byte[] pixels, int ms)
        {
            Assert.True(touch.TryStamp(++seq, out var stamp));
            stamp = stamp with { CapturedAt = origin + Qpc.Milliseconds(ms) };
            guest.Recognize(stamp, pixels);
            guest.Decide(stamp, touch);
        }
    }

    [LocalReplay(victory: true)]
    public async Task ConfirmedVictoryKeepsTheNormalSettlementPath()
    {
        string assets = Path.Combine(Repository!.FullName, "assets");
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var guest = new DailyBounty(assets, ocr, 'A', null, false, false, invitedMatch: true);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        byte[] fight = Capture(Combat), victory = Capture(Victory), home = Capture(Root + "lobby-1.png");

        Tick(fight);
        Tick(fight);
        await Task.Delay(900);
        Tick(victory);
        Assert.Equal(GameScene.Settlement, guest.Scene);
        for (int i = 0; i < 40 && !guest.FinishedInvitedRound; ++i)
        {
            Tick(victory);
            await Task.Delay(25);
        }
        Assert.True(guest.FinishedInvitedRound);
        await Task.Delay(800);
        Tick(home);
        Tick(home);
        Assert.True(guest.Completion.IsCompletedSuccessfully);

        void Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++seq, out var stamp));
            guest.Recognize(stamp, pixels);
            guest.Decide(stamp, touch);
        }
    }

    private static byte[] Capture(string path)
    {
        using var frame = Cv2.ImRead(Path.Combine(Repository!.FullName, path));
        return SimulationReplay.ToCapture(frame);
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

    private sealed class LocalReplayAttribute : FactAttribute
    {
        public LocalReplayAttribute(bool victory = false)
        {
            if (Repository is not { } repo ||
                new[] { Root + "lobby-1.png", Root + "lobby-2.png", Combat }.Any(path => !File.Exists(Path.Combine(repo.FullName, path))) ||
                victory && !File.Exists(Path.Combine(repo.FullName, Victory)) ||
                !File.Exists(Path.Combine(repo.FullName, "assets/bounty-combat/boss-level-label.png")))
                Skip = "需要 152 的本地故障帧、战斗帧及正式识别资源。";
        }
    }
}
