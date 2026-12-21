using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class BountyGuestRecoveryTests
{
    private const string Root = "tests/fixtures/evidence/2026-12-09/bounty-invite-152/";
    private const string Victory = "tests/fixtures/evidence/2026-12-01/regional-settlement/bounty-victory.png";
    private const string Combat = "tests/fixtures/evidence/2026-12-05/weekend-brawl-152-live/battle.png";
    private const string Pair = "tests/fixtures/experiments/2026-11-30/bounty-alt-final-pair/152-08-18-";
    private const string Snow = "tests/fixtures/evidence/2026-12-15/snow-invite-1/snow-";
    private const string Abyss = "tests/fixtures/evidence/2026-12-18/family-abyss-152/";

    [LocalReplay(abyss: true)]
    public async Task FamilyAbyssResumesSearchingOnlyWhenTheInvitationLeavesTheListVisible()
    {
        string assets = Path.Combine(Repository!.FullName, "assets");
        await using var ocr = new OcrQueue(assets);
        var list = Capture(Abyss + "193809-129.png");
        foreach (bool joined in new[] { true, false })
        {
            var messages = new List<string>();
            using var nav = new TaskMenuNavigation(assets, ocr, offer => offer.Grade is 'A' or 'S');
            using var daily = new DailySequence(messages.Add, navigation: nav, resumeInvitation: grade =>
            {
                var guest = new DailyBounty(assets, ocr, grade, null, false, false, invitedMatch: true, status: messages.Add);
                return new(guest, guest, guest.Completion, () => throw new InvalidOperationException("Unexpected settlement"));
            });
            daily.AddLongRunning("家族深渊挑战", () =>
            {
                var abyss = new FamilyAbyssChallenge(assets, ocr, new(0, 0, 0, 40, "remaining", 1),
                    false, messages.Add, () => 0, _ => throw new InvalidOperationException("Unexpected challenge"),
                    () => new DateTimeOffset(2026, 12, 18, 19, 38, 0, TimeSpan.FromHours(8)));
                return new(abyss, abyss, abyss.Completion, () => throw new InvalidOperationException("Unexpected completion"));
            });
            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            long seq = 0;
            await Until(Capture(Pair + "17.png"), () => daily.DiagnosticContext.Policy is FamilyAbyssChallenge);
            var original = daily.DiagnosticContext.Policy;
            var refresh = new ScreenPoint(145, 685);
            await Until(list, () => device.Presses.Contains(refresh));
            await Until(Capture(Abyss + (joined ? "193312-980.png" : "193805-113.png")),
                () => device.Presses.Any(p => p.Y is >= 505 and <= 545 && p.X > 750));
            var loading = new byte[FrameLoop.BufferSize];
            await Until(loading, () => daily.DiagnosticContext.Policy is DailyBounty);
            int presses = device.DownCount;
            if (joined)
            {
                await Until(Capture(Abyss + "193314-972.png"), () => messages.Any(m => m.Contains("已进入受邀的A级悬赏队伍")));
                Assert.IsType<DailyBounty>(daily.DiagnosticContext.Policy);
                Assert.DoesNotContain(messages, m => m.Contains("已识别家族深渊挑战画面"));
                continue;
            }
            await Until(list, () => messages.Any(m => m.Contains("已识别家族深渊挑战画面")));
            Assert.Same(original, daily.DiagnosticContext.Policy);
            Assert.Equal(presses, device.DownCount);
            await Until(list, () => device.DownCount > presses);
            Assert.Equal(refresh, device.LastPoint);
            Assert.DoesNotContain(messages, m => m.Contains("未确认进入受邀") || m.Contains("已开战"));

            async Task Until(byte[] frame, Func<bool> reached)
            {
                var deadline = DateTime.UtcNow.AddSeconds(6);
                while (!reached() && DateTime.UtcNow < deadline)
                {
                    Assert.True(touch.TryStamp(++seq, out var stamp));
                    daily.Recognize(stamp, frame);
                    daily.Decide(stamp, touch);
                    await Task.Delay(35);
                }
                Assert.True(reached(), string.Join(" | ", messages));
            }
        }
    }

    [LocalReplay(snow: true)]
    public async Task AcceptingAnSInviteDoesNotClaimAnotherBattle()
    {
        string assets = Path.Combine(Repository!.FullName, "assets");
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        foreach (string path in new[] { Snow + "combat.png", Combat })
        {
            var messages = new List<string>();
            using var guest = new DailyBounty(assets, ocr, 'S', null, false, false, invitedMatch: true, status: messages.Add);
            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            var pixels = Capture(path);
            long start = Qpc.Now, seq = 0;
            foreach (int elapsed in new[] { 0, 100, 1200, 25_000 })
            {
                Assert.True(touch.TryStamp(++seq, out var stamp));
                stamp = stamp with { CapturedAt = start + Qpc.Milliseconds(elapsed) };
                guest.Recognize(stamp, pixels);
                guest.Decide(stamp, touch);
                if (elapsed == 100) Assert.Equal(GameScene.Battle, guest.Scene);
            }
            Assert.DoesNotContain(messages, m => m.Contains("已开战"));
            Assert.False(guest.FinishedInvitedRound);
            Assert.True(guest.Completion.IsFaulted);
            Assert.Contains("未确认进入", guest.Completion.Exception!.GetBaseException().Message);
            Assert.Equal(0, device.DownCount);
        }
    }

    [LocalReplay(victory: true)]
    public async Task WrongGradeAndStaleRoomCannotAuthorizeCombatOrSettlement()
    {
        string assets = Path.Combine(Repository!.FullName, "assets");
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        var messages = new List<string>();
        using var guest = new DailyBounty(assets, ocr, 'S', null, false, false, invitedMatch: true, status: messages.Add);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long seq = 0;
        byte[] wrong = Capture(Pair + "21.png"), battle = Capture(Combat), victory = Capture(Victory);
        Tick(wrong);
        await Task.Delay(900);
        Tick(wrong);
        await Task.Delay(50);
        Tick(wrong);
        Tick(SGuestRoom(), stale: true);
        Tick(battle);
        Tick(battle);
        Tick(victory);
        Tick(victory);
        Assert.Empty(messages);
        Assert.False(guest.FinishedInvitedRound);
        Assert.False(guest.Completion.IsCompleted);
        Assert.Equal(0, device.DownCount);

        // A real room may arrive after the invitation background and loading screen.
        Tick(SGuestRoom());
        Tick(battle);
        Tick(battle);
        Assert.Equal(["已进入受邀的S级悬赏队伍，等待队长开战。", "受邀的S级悬赏已开战。"], messages);

        void Tick(byte[] pixels, bool stale = false)
        {
            Assert.True(touch.TryStamp(++seq, out var stamp));
            if (stale) stamp = stamp with { CapturedAt = stamp.CapturedAt - Qpc.Milliseconds(300) };
            guest.Recognize(stamp, pixels);
            guest.Decide(stamp, touch);
        }
    }

    [LocalReplay(snow: true)]
    public async Task MissedInvitationResumesTheSameSnowRunOnCombatAndChestFrames()
    {
        string assets = Path.Combine(Repository!.FullName, "assets");
        await using var ocr = new OcrQueue(assets);
        byte[] home = Capture(Pair + "17.png"), invite = Capture(Pair + "19.png"), portal = Capture(Snow + "portal.png");
        foreach (var (file, state, timeout) in new[] { ("combat", "战斗", false), ("chest", "Chest", false), ("chest", "Chest", true) })
        {
            var messages = new List<string>();
            using var nav = new TaskMenuNavigation(assets, ocr, offer => offer.Grade == 'A');
            using var daily = new DailySequence(messages.Add, navigation: nav, resumeInvitation: grade =>
            {
                var guest = new DailyBounty(assets, ocr, grade, null, false, false, invitedMatch: true, status: messages.Add);
                return new(guest, guest, guest.Completion, () => throw new InvalidOperationException("Unexpected settlement"));
            });
            int starts = 0;
            daily.AddLongRunning("雪落忍界单人探索", () =>
            {
                starts++;
                var snow = new WarmSnowDaily(assets, messages.Add, exploreAfterDaily: true,
                    clock: () => new DateTimeOffset(2026, 12, 15, 9, 39, 0, TimeSpan.Zero));
                return new(snow, snow, snow.Completion, () => { });
            }, afterOtherTasks: true, background: true);
            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            long seq = 0;
            await Until(home, () => daily.DiagnosticContext.Policy is WarmSnowDaily);
            var original = daily.DiagnosticContext.Policy;
            await Until(portal, () => messages.Contains("雪落忍界：Portal"));
            await Until(invite, () => device.Presses.Any(p => p.Y is >= 505 and <= 545 && p.X > 750));
            var loading = new byte[FrameLoop.BufferSize];
            await Until(loading, () => daily.DiagnosticContext.Policy is DailyBounty);
            if (timeout)
            {
                Assert.True(touch.TryStamp(++seq, out var first));
                daily.Recognize(first, loading);
                daily.Decide(first, touch);
                var expired = first with { Sequence = ++seq, CapturedAt = first.CapturedAt + Qpc.Milliseconds(20_100) };
                daily.Recognize(expired, loading);
                daily.Decide(expired, touch);
                await Until(loading, () => messages.Any(m => m.Contains("未确认进入")));
            }
            var after = Capture(Snow + file + ".png");
            await Until(after, () => messages.Contains("雪落忍界：" + state));
            Assert.Same(original, daily.DiagnosticContext.Policy);
            Assert.Equal(1, starts);
            Assert.DoesNotContain(messages, m => m.Contains("已开战") || m.Contains("已进入受邀") || m.Contains("卡在"));
            Assert.Contains(messages, m => m.Contains("已识别雪落忍界单人探索画面"));
            if (file == "chest")
                Assert.True(SpinWait.SpinUntil(() => device.Presses.Any(p => Math.Abs(p.X - 636) < 10 && Math.Abs(p.Y - 528) < 10), 500));

            async Task Until(byte[] frame, Func<bool> reached)
            {
                var deadline = DateTime.UtcNow.AddSeconds(6);
                while (!reached() && DateTime.UtcNow < deadline)
                {
                    Assert.True(touch.TryStamp(++seq, out var stamp));
                    daily.Recognize(stamp, frame);
                    daily.Decide(stamp, touch);
                    await Task.Delay(30);
                }
                Assert.True(reached(), string.Join(" | ", messages));
            }
        }
    }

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
        Tick(SGuestRoom());
        Assert.Contains("已进入受邀的S级悬赏队伍，等待队长开战。", statuses);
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

        Tick(SGuestRoom(), 0);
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

        Tick(Capture(Pair + "21.png"));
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

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void LoadingNeedsSeparateBlueFootersAboveTheBlackMargin(int players)
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(0, 0, 0, 255));
        Assert.False(BountyTeamRoomPage.ShowsLoadingCards(frame));
        var blue = new Scalar(3, 131, 215, 255);
        int first = 650 - 105 * players;
        for (int i = 0; i < players; ++i)
            Cv2.Rectangle(frame, new Rect(first + i * 210, 540, 190, 25), blue, -1);
        Assert.True(BountyTeamRoomPage.ShowsLoadingCards(frame));
        Cv2.Rectangle(frame, new Rect(100, 540, 1080, 25), blue, -1);
        Assert.False(BountyTeamRoomPage.ShowsLoadingCards(frame));
    }

    [LocalReplay]
    public async Task VerifiedGuestLoadingOutlivesUnknownPagesButCannotRenewItsDeadline()
    {
        string assets = Path.Combine(Repository!.FullName, "assets");
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var guest = new DailyBounty(assets, ocr, 'S', null, false, false, invitedMatch: true);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        using var cards = new Mat(720, 1280, MatType.CV_8UC3, Scalar.Black);
        for (int x = 125; x <= 965; x += 210)
            Cv2.Rectangle(cards, new Rect(x, 540, 190, 25), new Scalar(215, 131, 3), -1);
        byte[] loading = SimulationReplay.ToCapture(cards), black = new byte[FrameLoop.BufferSize];
        long seq = 0, origin = Qpc.Now;
        Tick(SGuestRoom(), 0);
        Tick(loading, 1200);
        Tick(loading, 42_000);
        Tick(black, 91_199);
        Assert.False(guest.Completion.IsCompleted);
        Tick(black, 91_200);
        Assert.True(guest.Completion.IsFaulted);
        Assert.Contains("90 秒", guest.Completion.Exception!.GetBaseException().Message);
        Assert.False(guest.FinishedInvitedRound);
        Assert.Equal(0, device.DownCount);
        Assert.Equal(0, ocr.Submissions);

        void Tick(byte[] pixels, int elapsed)
        {
            Assert.True(touch.TryStamp(++seq, out var stamp));
            stamp = stamp with { CapturedAt = origin + Qpc.Milliseconds(elapsed) };
            guest.Recognize(stamp, pixels);
            guest.Decide(stamp, touch);
        }
    }

    private static byte[] SGuestRoom()
    {
        // The local guest recording is A. Replace just the grade with the recorded S glyph.
        using var room = Cv2.ImRead(Path.Combine(Repository!.FullName, Pair + "21.png"));
        using var grade = Cv2.ImRead(Path.Combine(Repository.FullName, "assets/bounty-daily/room-grade-S.png"));
        using var roi = new Mat(room, new Rect(309, 30, grade.Width, grade.Height));
        grade.CopyTo(roi);
        return SimulationReplay.ToCapture(room);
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
        public LocalReplayAttribute(bool victory = false, bool snow = false, bool abyss = false)
        {
            if (Repository is not { } repo ||
                new[] { Root + "lobby-1.png", Root + "lobby-2.png", Combat, Pair + "21.png" }.Any(path => !File.Exists(Path.Combine(repo.FullName, path))) ||
                snow && new[] { Snow + "combat.png", Snow + "chest.png", Snow + "portal.png", Pair + "17.png", Pair + "19.png",
                    "assets/ocr/ppocrv6-small/rec.onnx" }.Any(path => !File.Exists(Path.Combine(repo.FullName, path))) ||
                abyss && new[] { Abyss + "193312-980.png", Abyss + "193314-972.png", Abyss + "193805-113.png",
                    Abyss + "193809-129.png", Pair + "17.png", "assets/ocr/ppocrv6-small/rec.onnx" }
                    .Any(path => !File.Exists(Path.Combine(repo.FullName, path))) ||
                victory && !File.Exists(Path.Combine(repo.FullName, Victory)) ||
                !File.Exists(Path.Combine(repo.FullName, "assets/bounty-combat/boss-level-label.png")))
                Skip = "需要 152 的本地故障帧、战斗帧及正式识别资源。";
        }
    }
}
