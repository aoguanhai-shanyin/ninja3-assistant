using OpenCvSharp;

namespace Ninja3Worker;

internal static partial class ActivitySettlementReplay
{
    private static async Task<object> VerifyBountyAltPair(string repository, string assets, OcrQueue ocr)
    {
        string evidence = Path.Combine(repository, "tests/fixtures/experiments/2026-11-29/bounty-alt-invite");
        string[] accounts = File.ReadAllLines(Path.Combine(evidence, "accounts.txt"));
        string host = accounts[0], guest = accounts[1];
        using var names = new Mat();
        using var reader = new GameScreenReader(assets, navigation: true, freeAttempts: true, bountyBoard: true, dailyBounty: true);
        foreach (var (file, target) in new[] {
            (Path.Combine(evidence, "152-roster-stable.png"), guest),
            (Path.Combine(repository, "tests/fixtures/experiments/2026-11-30/bounty-alt-live/185-08-07-03.png"), host) })
        {
            using var rosterImage = Cv2.ImRead(file);
            using var rgba = rosterImage.CvtColor(ColorConversionCodes.BGR2RGBA);
            using var bgra = rosterImage.CvtColor(ColorConversionCodes.BGR2BGRA);
            BountyRosterPage.EnlargeNames(bgra, names);
            var stamp = new FrameStamp(1, 1, Qpc.Now);
            ocr.Submit(stamp, "verify-bounty-alt", names);
            OcrQueue.Result? result;
            do
            {
                await Task.Delay(15);
                result = ocr.TakeConfirmed(new(2, 1, Qpc.Now), item => item.Frame == stamp);
                if (ocr.RequestExpired(stamp, Qpc.Now, 5000)) throw new TimeoutException("Roster OCR replay timed out.");
            } while (result is null);
            if (result.Error is { } error) throw error;
            var roster = BountyRosterPage.Read(stamp, rgba) ?? throw new InvalidDataException("Expected the live friends roster.");
            reader.ReadDailyBounty(stamp, rgba);
            var words = BountyRosterPage.PlaceNames(result.Words);
            if (roster.OnlinePlayers(words, bgra, bgra, reader, null, target).Single().Button is not { X: >= 1180 and <= 1240, Y: >= 110 and <= 160 } ||
                roster.OnlinePlayers(words, bgra, bgra, reader, null, target[..^1]).Any() ||
                target.Contains('黑') && roster.OnlinePlayers(words, bgra, bgra, reader, null, target.Replace('黑', '黒')).Any())
                throw new InvalidDataException($"The live roster did not resolve the exact outbound invite target in {Path.GetFileName(file)}.");
        }
        return new { verified = true, exactRosterMatch = true };
    }

    private static async Task<object> VerifyHomeInvite152(string repository, string assets, OcrQueue ocr)
    {
        string fixture = Path.Combine(repository, "tests/fixtures/experiments/2026-11-30/bounty-alt-final-pair");
        byte[] home = Load("152-08-18-17.png"), invitation = Load("152-08-18-19.png"), room = Load("152-08-18-21.png");
        string target = File.ReadLines(Path.Combine(repository,
            "tests/fixtures/experiments/2026-11-29/bounty-alt-invite/accounts.txt")).First();
        foreach (var (selected, enabled, expectAccept) in new[] { ('A', true, true), ('B', true, false), ('A', false, false) })
        {
            var messages = new List<string>();
            BountyInvitation? offer = null;
            using var nav = new TaskMenuNavigation(assets, ocr, found =>
            {
                offer = found;
                return Program.AcceptsBountyInvitation(found.Grade, enabled, selected, ["bounty"]);
            });
            using var daily = new DailySequence(messages.Add, navigation: nav, resumeInvitation: enabled ? grade =>
            {
                var guest = new DailyBounty(assets, ocr, grade, null, false, false, invitedMatch: true, status: messages.Add);
                return new(guest, guest, guest.Completion, () => { });
            } : null);
            DailyBounty? original = null;
            daily.Add($"{selected}级悬赏", () =>
            {
                var bounty = new DailyBounty(assets, ocr, selected, null, true, enabled, altName: target);
                original = bounty;
                return new(bounty, bounty, bounty.Completion, () => { });
            });
            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            using var guard = new PresetConfirmation(ocr, daily, systemAssets: assets);
            await touch.Initialized;
            long sequence = 0;
            await PresentUntil(home, () => original?.CanReceiveBountyInvite == true);
            if (original?.CanReceiveBountyInvite != true)
                throw new InvalidDataException("The real home frame did not reach the normal bounty task's safe checkpoint.");
            ScreenPoint[] Answers() => device.Presses.Where(point => point.Y is >= 500 and <= 550).ToArray();
            await PresentUntil(invitation, () => Answers().Length != 0);
            ScreenPoint[] answer = Answers();
            var expected = expectAccept ? new ScreenPoint(809, 525) : new ScreenPoint(471, 525);
            if (offer != new BountyInvitation('A', BountySocialGoal.Friend) || answer.Length != 1 ||
                Math.Abs(answer[0].X - expected.X) > 8 || Math.Abs(answer[0].Y - expected.Y) > 8)
                throw new InvalidDataException($"Home invitation for selected {selected}, enabled={enabled}: offer={offer}, taps={string.Join(", ", answer)}.");
            if (expectAccept)
            {
                bool Joined() => messages.Contains("已进入受邀的A级悬赏队伍，等待队长开战。");
                await PresentUntil(room, Joined);
                if (!Joined())
                    throw new InvalidDataException("The accepted invitation did not hand off to the real guest room.");
            }

            async Task PresentUntil(byte[] pixels, Func<bool> observed)
            {
                var deadline = DateTime.UtcNow.AddSeconds(7);
                do
                {
                    if (!touch.TryStamp(++sequence, out var stamp)) throw new InvalidOperationException("Replay could not stamp frame.");
                    guard.Recognize(stamp, pixels);
                    guard.Decide(stamp, touch);
                    await Task.Delay(20);
                } while (!observed() && DateTime.UtcNow < deadline);
            }
        }
        return new { verified = true, inviter = 185, instance = 152, acceptedA = true, joinedRoom = true,
            outboundTargetConfigured = true, rejectedUnselectedA = true, rejectedDisabled = true };

        byte[] Load(string file)
        {
            using var image = Cv2.ImRead(Path.Combine(fixture, file));
            return SimulationReplay.ToCapture(image);
        }
    }

    private static async Task<object> VerifyBoardInvite152(string repository, string assets, OcrQueue ocr)
    {
        const string live = "tests/fixtures/evidence/2026-12-01/bounty-invitation";
        const string pair = "tests/fixtures/experiments/2026-11-30/bounty-alt-final-pair";
        byte[] home = Load(pair, "152-08-18-17"), room = Load(pair, "152-08-18-21");
        byte[] board = Load(live, "board-before"), rank = Load(live, "rank-before"), rankInvite = Load(live, "rank-invite");
        byte[][] animation = Enumerable.Range(744, 6).Select(i => Load(live, $"board-invite-{i}")).ToArray();
        // Keep the confirmed room's undimmed outer anchors, replacing only the invitation strip.
        byte[] ownedRoom, roomInvite;
        using (var hostRoom = Cv2.ImRead(Path.Combine(repository, pair, "185-08-18-10.png")))
        using (var popup = Cv2.ImRead(Path.Combine(repository, live, "board-invite-746.png")))
        using (var body = new Mat(popup, new Rect(0, 145, 1280, 430)))
        using (var destination = new Mat(hostRoom, new Rect(0, 145, 1280, 430)))
        {
            ownedRoom = SimulationReplay.ToCapture(hostRoom);
            body.CopyTo(destination);
            roomInvite = SimulationReplay.ToCapture(hostRoom);
        }

        await Verify(null, board, animation, shouldAccept: true);
        await Verify(GameScene.DailyBounty, board, animation, shouldAccept: true);
        await Verify(GameScene.RankTasks, rank, [rankInvite], shouldAccept: true, rankTask: true);
        await Verify(GameScene.RankTasks, rank, [rankInvite], shouldAccept: true);
        await Verify(GameScene.RankTasks, rank, [rankInvite], shouldAccept: false, enabled: false);
        await Verify(GameScene.TeamRoom, ownedRoom, [roomInvite], shouldAccept: true);
        await Verify(GameScene.TeamRoom, ownedRoom, [roomInvite], shouldAccept: false, selected: 'B');
        return new { verified = true, receivedAtBoardWhileIdle = true, receivedAtBoardWhileActive = true,
            receivedDuringRankTask = true, receivedOverRankDuringBounty = true, acceptedOverOwnRoom = true,
            joinedRoom = true, refusedUnselectedInRoom = true, refusedDisabledOverRank = true };

        async Task Verify(GameScene? activePage, byte[] initial, byte[][] invitation, bool shouldAccept,
            char selected = 'A', bool enabled = true, bool rankTask = false)
        {
            var messages = new List<string>();
            BountyInvitation? offer = null;
            using var navigation = new TaskMenuNavigation(assets, ocr, invite =>
            {
                offer = invite;
                return Program.AcceptsBountyInvitation(invite.Grade, enabled, selected, ["bounty"]);
            });
            using var daily = new DailySequence(messages.Add, navigation: navigation, resumeInvitation: enabled ? grade =>
            {
                var guest = new DailyBounty(assets, ocr, grade, null, false, false, invitedMatch: true, status: messages.Add);
                return new(guest, guest, guest.Completion, () => { });
            } : null, stayOnline: true);
            IFramePolicy? original = null;
            if (rankTask)
                daily.Add("忍阶奖励", () =>
                {
                    var rewards = new RankRewards(assets, ocr);
                    original = rewards;
                    return new(rewards, rewards, rewards.Completion, () => { });
                });
            else if (activePage is not null)
                daily.Add($"{selected}级悬赏", () =>
                {
                    var bounty = new DailyBounty(assets, ocr, selected, null, true, enabled);
                    original = bounty;
                    return new(bounty, bounty, bounty.Completion, () => { });
                });

            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            using var guard = new PresetConfirmation(ocr, daily, systemAssets: assets);
            await touch.Initialized;
            long sequence = 0;
            if (activePage is not null)
            {
                await Until(home, () => original?.CanReceiveBountyInvite == true);
                await Present(initial);
                await Until(initial, AtPage);
                if (!AtPage())
                    throw new InvalidDataException($"The recorded page did not reach {activePage} before the invitation.");
            }
            else
            {
                await Present(home);
                await Present(initial);
            }

            foreach (byte[] frame in invitation)
                await Present(frame);
            await Until(invitation[^1], () => Answers().Length != 0);
            ScreenPoint[] answer = Answers();
            var expected = shouldAccept ? new ScreenPoint(809, 525) : new ScreenPoint(471, 525);
            if (offer != new BountyInvitation('A', BountySocialGoal.Friend) ||
                answer.Length != 1 || Math.Abs(answer[0].X - expected.X) > 8 || Math.Abs(answer[0].Y - expected.Y) > 8)
                throw new InvalidDataException($"Recorded invitation active={activePage}, rankTask={rankTask}, selected={selected}, enabled={enabled}, shouldAccept={shouldAccept}: offer={offer}, taps={string.Join(", ", answer)}.");
            if (shouldAccept)
            {
                await Until(room, () => messages.Contains("已进入受邀的A级悬赏队伍，等待队长开战。"));
                if (!messages.Contains("已进入受邀的A级悬赏队伍，等待队长开战。"))
                    throw new InvalidDataException($"Accepting the invitation on {activePage} did not hand off to the real guest room.");
            }

            bool AtPage() => rankTask ? original is RankRewards { CanReceiveBountyInvite: false } :
                original is DailyBounty bounty && bounty.Scene == activePage;
            ScreenPoint[] Answers() => device.Presses.Where(p => p.Y is >= 500 and <= 550).ToArray();
            async Task Until(byte[] pixels, Func<bool> observed)
            {
                var deadline = DateTime.UtcNow.AddSeconds(7);
                while (!observed() && DateTime.UtcNow < deadline)
                    await Present(pixels);
            }
            async Task Present(byte[] pixels)
            {
                if (!touch.TryStamp(++sequence, out var frame)) throw new InvalidOperationException("Replay could not stamp frame.");
                guard.Recognize(frame, pixels);
                guard.Decide(frame, touch);
                await Task.Delay(20);
            }
        }

        byte[] Load(string directory, string name)
        {
            using var image = Cv2.ImRead(Path.Combine(repository, directory, name + ".png"));
            return SimulationReplay.ToCapture(image);
        }
    }

    private static async Task<object> VerifyHallInvite(string repository, string assets, OcrQueue ocr)
    {
        string root = Path.Combine(repository, "tests/fixtures/evidence/2026-11-23/instance-login/final-dual-release");
        string[] animation = Directory.GetFiles(Path.Combine(root, "missed-invite-185"), "*.png")
            .Where(path => string.CompareOrdinal(Path.GetFileName(path), "185801.188.png") <= 0)
            .Order(StringComparer.Ordinal).ToArray();
        if (animation.Length == 0) throw new InvalidDataException("Missing recorded hall invitation.");
        var messages = new List<string>();
        BountyInvitation? received = null;
        using var nav = new TaskMenuNavigation(assets, ocr, invite =>
        {
            received = invite;
            return invite == new BountyInvitation('A', BountySocialGoal.Friend);
        });
        using var daily = new DailySequence(messages.Add, navigation: nav, resumeInvitation: grade =>
        {
            var guest = new DailyBounty(assets, ocr, grade, null, false, false, invitedMatch: true);
            return new(guest, guest, guest.Completion, () => { });
        });
        DailyBounty? original = null;
        daily.Add("A级悬赏", () =>
        {
            original = new DailyBounty(assets, ocr, 'A', null, true, true);
            return new(original, original, original.Completion, () => { });
        });
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        using var guard = new PresetConfirmation(ocr, daily, systemAssets: assets);
        int seq = 0;
        var homeFrame = Load(Path.Combine(repository, "tests/fixtures/evidence/2026-11-23/instance-login/instance1-isolated-175003.png"));
        for (int i = 0; i < 100 && !messages.Contains("正在检查A级悬赏。"); i++)
            await Present(homeFrame);
        if (original is null || !messages.Contains("正在检查A级悬赏。"))
            throw new InvalidOperationException("The recorded home did not start the selected A bounty.");
        foreach (string file in animation)
            await Present(Load(file));
        byte[] expanded = Load(animation[^1]);
        var until = DateTime.UtcNow.AddSeconds(4);
        bool Answered() => device.Presses.Any(p => p.Y is >= 505 and <= 545);
        while (!Answered() && DateTime.UtcNow < until)
            await Present(expanded);
        ScreenPoint[] answer = device.Presses.Where(p => p.Y is >= 505 and <= 545).ToArray();
        if (answer.Length != 1 || answer[0].X is < 735 or > 890 || received != new BountyInvitation('A', BountySocialGoal.Friend))
            throw new InvalidOperationException($"Hall invitation expected acceptance. Source={received}, taps={string.Join(", ", answer)}.");
        var closed = Load(Path.Combine(root, "missed-invite-185/185801.293.png"));
        for (int i = 0; i < 30 && !messages.Any(m => m.Contains("已同意好友")); i++)
            await Present(closed);
        if (!messages.Any(m => m.Contains("已同意好友")))
            throw new InvalidOperationException("The accepted invitation did not hand off to the invited team.");
        using var expandedImage = Cv2.ImRead(animation[^1]);
        var body = new Rect(0, 145, 1280, 430);
        using var dialog = new Mat(expandedImage, body);
        foreach (string scene in new[] {
            "tests/fixtures/evidence/2026-11-17/daily-exploration/112848-bounty-recruit-close.png",
            "tests/fixtures/evidence/2026-11-23/instance-login/mutual-invite/instance1-183150.png",
            "tests/fixtures/runtime/frame-worker/20261123-153247-recovery-bounties/153329.592.png" })
        {
            using var blocked = Cv2.ImRead(Path.Combine(repository, scene));
            using var area = new Mat(blocked, body);
            dialog.CopyTo(area);
            using var navigation = new TaskMenuNavigation(assets, ocr,
                invite => invite == new BountyInvitation('A', BountySocialGoal.Friend));
            var mock = new MockTouch();
            using var controls = new TouchLoop(mock);
            var frame = SimulationReplay.ToCapture(blocked);
            for (int i = 1; i < 100 && mock.DownCount == 0; i++)
            {
                controls.TryStamp(i, out var stamp);
                if (navigation.RecognizeActiveInvitation(stamp, frame))
                    navigation.HandleIncoming(stamp, controls);
                await Task.Delay(20);
            }
            if (!mock.Presses.Any(p => p.Y is > 500 and < 550 && p.X is > 735 and < 890))
                throw new InvalidOperationException($"The matching invitation was not accepted over its current backdrop: {scene}.");
        }
        return new { verified = true, source = "friend", grade = "A", accepted = answer[0],
            animationFrames = animation.Length, acceptsRegardlessOfBackdrop = true };

        async Task Present(byte[] pixels)
        {
            if (!touch.TryStamp(++seq, out var stamp)) throw new InvalidOperationException("Replay could not stamp frame.");
            guard.Recognize(stamp, pixels);
            guard.Decide(stamp, touch);
            await Task.Delay(20);
        }

        static byte[] Load(string file)
        {
            using var image = Cv2.ImRead(file, ImreadModes.Color);
            return SimulationReplay.ToCapture(image);
        }
    }
}
