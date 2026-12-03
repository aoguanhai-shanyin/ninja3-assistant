using OpenCvSharp;

namespace Ninja3Worker;

internal static partial class ActivitySettlementReplay
{
    private static async Task CheckDeferred(Task completion, string reason = "均已关闭")
    {
        try { await completion; }
        catch (ActivityDeferredTodayException e) when (e.Message.Contains(reason)) { return; }
        throw new InvalidOperationException($"Expected a deferred bounty: {reason}.");
    }

    private static ReplayStep[] BountyQuotaExit(char grade)
    {
        const string a = "tests/fixtures/runtime/daily-cleanup/runs/20261119-134910-075600-bounty-A/";
        const string hub = "tests/fixtures/runtime/frame-worker/20261123-153247-recovery-bounties/153329.592.png";
        const string nav = "tests/fixtures/runtime/intelligence-simulation/runs/20261123-103048-947400/";
        ReplayStep[] leave = [new(hub, 65, 50), new(nav + "000002-hall-hall.png", 65, 50), new(nav + "000000-home-home.png")];
        if (grade == 'S')
            return [new(hub, 155, 675), new(a + "0008-bounty_tasks-tap.png", 1025, 155), new(hub, 930, 400),
                new("tests/fixtures/runtime/daily-cleanup/runs/20261119-144753-036000-bounty-S/0043-bounty_order-tap.png",65,50), .. leave];
        ReplayStep[] daily = BountyRoomSteps("bounty-quota-handoff");
        return [.. daily[..^1], daily[^1] with { X = 65, Y = 50 }, .. leave];
    }

    private static async Task<object> VerifyRecruitRows(string repository, string assets, OcrQueue ocr)
    {
        using var names = new Mat();
        using var reader = new GameScreenReader(assets, dailyBounty: true);
        List<object> checkedPages = [];
        await Check("tests/fixtures/evidence/2026-11-23/mumu-sdk-session/current.png", [1,4,5], busy: 3);
        await Check(FullFriendRoster, [1,2,3,4,5,6]);
        await Check(MixedFriendRoster, [1,2,3], busy: 1, offline: 2, firstOfflineRow: 5);
        await Check("tests/fixtures/evidence/2026-11-24/daily-152/formal/101330.984.png", [2],
            busy: 3, offline: 2, tab: BountyRecruitTab.Family, firstOfflineRow: 5);
        await Check(CleanFamilyRoster, [2,3,4,5,6], busy: 1, tab: BountyRecruitTab.Family);
        await Check(ActiveFamilyRoster, [1,3,4,6], busy: 1, obscured: 1, tab: BountyRecruitTab.Family);
        const string mutual = "tests/fixtures/evidence/2026-11-23/instance-login/mutual-invite/";
        await Check(mutual + "183102.481.png", [1]);
        return new { verified = true, checkedPages };

        async Task Check(string file, int[] expectedRows, int busy = 0, int offline = 0, int obscured = 0,
            BountyRecruitTab tab = BountyRecruitTab.Friends, int? firstOfflineRow = null)
        {
            using var image = Cv2.ImRead(Path.Combine(repository, file));
            using var rgba = image.CvtColor(ColorConversionCodes.BGR2RGBA);
            using var bgra = image.CvtColor(ColorConversionCodes.BGR2BGRA);
            var frame = new FrameStamp(1 + 2 * checkedPages.Count, 1, Qpc.Now);
            reader.ReadUpright(frame, rgba);
            BountyRosterPage.EnlargeNames(bgra, names);
            ocr.Submit(frame, "recruit-names", names);
            OcrQueue.Result? result;
            var end = DateTime.UtcNow.AddSeconds(5);
            do
            {
                await Task.Delay(20);
                result = ocr.TakeConfirmed(frame with { Sequence = frame.Sequence + 1 }, r => r.Frame == frame);
            } while (result is null && DateTime.UtcNow < end);
            if (result is null || result.Error is not null) throw new InvalidOperationException("Recruitment names OCR failed.", result?.Error);
            if (BountyRosterPage.Read(frame, rgba) is not { } page || page.Tab != tab)
                throw new InvalidOperationException($"{file}: expected the {tab} invitation list.");
            int? firstOffline = page.FirstOfflineRow(bgra, bgra, reader);
            if (firstOfflineRow is { } index && (firstOffline is null || Math.Abs(firstOffline.Value - (133 + (index - 1) * 99)) > 7))
                throw new InvalidDataException($"{file}: expected the first offline member at row {index}, got Y={firstOffline}.");
            if (file == MixedFriendRoster)
            {
                // A stale offline label at this location must not end a newly scrolled list.
                using var different = Cv2.ImRead(Path.Combine(repository, FullFriendRoster));
                using var previous = different.CvtColor(ColorConversionCodes.BGR2BGRA);
                if (page.FirstOfflineRow(previous, bgra, reader).HasValue)
                    throw new InvalidDataException("The offline label was accepted across different pages.");
            }
            var rows = page.OnlinePlayers(BountyRosterPage.PlaceNames(result.Words), bgra, bgra, reader, firstOffline).ToArray();
            if (rows.Length != expectedRows.Length ||
                !rows.Zip(expectedRows).All(pair => Math.Abs(pair.First.Button.Y - (133 + (pair.Second - 1) * 99)) <= 3))
                throw new InvalidOperationException($"{file}: unexpected invite buttons at {string.Join(", ", rows.Select(r => r.Button))}");
            if (file == FullFriendRoster)
            {
                var unreadable = page.OnlinePlayers([], bgra, bgra, reader, firstOffline).ToArray();
                if (unreadable.Length != 6 || !unreadable.Zip(rows).All(pair =>
                    pair.First.SamePlayer(pair.Second) && rows.Count(row => pair.First.SamePlayer(row)) == 1))
                    throw new InvalidOperationException("Visible names and portraits did not identify six distinct friends without OCR.");
                await VerifyRoomInviteReceipts(page, rows[0], unreadable[0]);
            }
            if (file == ActiveFamilyRoster)
            {
                using var room = Cv2.ImRead(Path.Combine(repository, "tests/fixtures/runtime/frame-worker/20261123-160752-stability-clean-cycle/161028.776.png"));
                using var roomBgra = room.CvtColor(ColorConversionCodes.BGR2BGRA);
                var noNames = page.OnlinePlayers([], bgra, bgra, reader, firstOffline).ToArray();
                if (noNames.Length != rows.Length || !noNames.Select((candidate, index) =>
                    candidate.Name.Length == 0 &&
                    BountyRosterPage.HasInvitedGuest([], roomBgra, roomBgra, [(tab, candidate)]) == (index == 0)).All(valid => valid))
                    throw new InvalidOperationException("Only the invited first family member entered the recorded room.");
            }
            if (file == mutual + "183102.481.png")
            {
                foreach (var (fileName, expected) in new[] { ("guest-friend.png", true), ("guest-family.png", false) })
                {
                    using var room = Cv2.ImRead(Path.Combine(repository, mutual, fileName));
                    using var roomBgra = room.CvtColor(ColorConversionCodes.BGR2BGRA);
                    var roomFrame = frame with { Sequence = frame.Sequence + 2, CapturedAt = Qpc.Now };
                    ocr.Submit(roomFrame, "guest-card", roomBgra);
                    OcrQueue.Result? guestText;
                    var deadline = DateTime.UtcNow.AddSeconds(5);
                    do
                    {
                        await Task.Delay(20);
                        guestText = ocr.TakeConfirmed(roomFrame with { Sequence = roomFrame.Sequence + 1 }, r => r.Frame == roomFrame);
                    } while (guestText is null && DateTime.UtcNow < deadline);
                    if (guestText is null || guestText.Error is not null ||
                        BountyRosterPage.HasInvitedGuest(guestText.Words, roomBgra, roomBgra, [(tab, rows.Single())]) != expected)
                        throw new InvalidOperationException($"Incorrect friend identification for {fileName}.");
                }
            }
            checkedPages.Add(new { file, tab, available = rows.Length, busy, offline, obscured,
                guestWithoutOcr = file == ActiveFamilyRoster ? new { matched = 1, rejected = 3 } : null });
        }
    }

    private static async Task VerifyRoomInviteReceipts(BountyRosterPage roster, BountyRosterPage.Candidate named,
        BountyRosterPage.Candidate unreadable)
    {
        var room = new BountyRoomInvitations();
        var device = new MockTouch { ExpireOnce = [named.Button] };
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        var until = DateTime.UtcNow.AddSeconds(3);
        while (!room.AlreadyInvited(named) && DateTime.UtcNow < until)
        {
            var page = FreshPage();
            room.Invite(page, named, touch);
            while (room.WaitingForPress && DateTime.UtcNow < until)
            {
                await Task.Delay(1);
                room.ConfirmPress();
            }
            if (device.DownCount == 0 && room.CountFrom(roster.Tab) != 0)
                throw new InvalidOperationException("An expired touch was counted as an invitation.");
        }
        if (device.ExpireOnce.Count != 0 || device.DownCount != 1 || room.CountFrom(roster.Tab) != 1 ||
            room.Invite(FreshPage() with { Tab = BountyRecruitTab.Family }, unreadable, touch) ||
            new BountyRoomInvitations().AlreadyInvited(unreadable))
            throw new InvalidOperationException("Invitation deduplication did not follow the player and room.");

        BountyRosterPage FreshPage() => roster with
        {
            Screen = roster.Screen with { Frame = new(++sequence, 1, Qpc.Now) }
        };
    }

    private static ReplayStep[] BountyRoomSteps(string activity)
    {
        const string a = "tests/fixtures/runtime/daily-cleanup/runs/20261119-134910-075600-bounty-A/";
        const string quota = "tests/fixtures/runtime/daily-cleanup/runs/20261123-101544-815900-bounty-A/";
        const string room = "tests/fixtures/evidence/2026-11-17/daily-exploration/";
        const string panel = "tests/fixtures/evidence/2026-11-23/mumu-sdk-session/current.png";
        const string leave = "tests/fixtures/evidence/2026-11-16/daily-exploration/134425-bounty-leave-room.png";
        if (activity == "bounty-capped-room")
            return [new(panel, 750, 350), new(room + "112713-bounty-recruit-room.png", 65, 50),
                new(leave, 810, 525), new(a + "0017-bounty_daily-tap.png", 330, 670), new(a + "0008-bounty_tasks-tap.png")];
        if (activity == "bounty-guest-room")
        {
            const string guest = "tests/fixtures/runtime/daily-cleanup/runs/20261119-143120-219100-bounty-S/";
            return [new(guest + "0056-bounty_room-tap.png", 1115, 660, 30),
                new(guest + "0057-bounty_room-wait.png", 65, 50, WaitSeconds: 67, MinimumSeconds: 55),
                new(leave, 810, 525), new(a + "0006-bounty_hub-tap.png")];
        }
        ReplayStep[] checkDaily = [new(a + "0006-bounty_hub-tap.png", 155, 675),
            new(a + "0008-bounty_tasks-tap.png", 1025, 155), new(a + "0009-bounty_hub-tap.png", 360, 400),
            new(quota + "0017-bounty_daily-tap.png", 380, 172), new(quota + "0020-bounty_free-tap.png", 810, 170)];
        const string empty = "tests/fixtures/runtime/daily-cleanup/runs/20261123-103335-412800-bounty-A/0108-bounty_daily-tap.png";
        if (activity == "bounty-quota-handoff") return [.. checkDaily, new(empty)];
        const string family = room + "112739-bounty-recruit-clan.png";
        return [.. checkDaily, new(empty, 875, 670), new(room + "112713-bounty-recruit-room.png", 640, 338),
            .. ConfirmRosterTop(panel),
            new(panel, 1211, 133), new(panel, 1211, 430), new(panel, 1211, 530), ScrollRoster(panel), ScrollRoster(panel), new(panel, 1040, 60),
            .. ConfirmRosterTop(family), new(family, 1211, 232), new(family, 1211, 331), new(family, 1211, 430), new(family, 1211, 530),
            new(family, 1211, 629), ScrollRoster(family), ScrollRoster(family), new(family, 750, 350),
            new(room + "112713-bounty-recruit-room.png", 65, 50, WaitSeconds: 49, MinimumSeconds: 44, MinimumFromStep: 6),
             new(leave, 810, 525), new(empty, 65, 50), new(a + "0006-bounty_hub-tap.png")];
    }

    private static ReplayStep[] BountySocialSteps(bool familyOnly)
    {
        const string run = "tests/fixtures/runtime/frame-worker/20261123-160752-stability-clean-cycle/";
        const string historical = "tests/fixtures/evidence/2026-11-17/daily-exploration/";
        const string friends = "tests/fixtures/evidence/2026-11-23/mumu-sdk-session/current.png";
        const string board = run + "160849.802.png", hub = "tests/fixtures/runtime/frame-worker/20261123-153247-recovery-bounties/153329.592.png";
        ReplayStep tasks = new(run + "161128.819.png", 1025, 155, Compose: familyOnly ? SwapStatuses : null);
        ReplayStep[] start = [new(hub,155,675), tasks, new(hub,360,400), new(board,380,172),
            new("tests/fixtures/runtime/daily-cleanup/runs/20261123-101544-815900-bounty-A/0020-bounty_free-tap.png",810,170),
            new(board,875,670), new(historical+"112713-bounty-recruit-room.png",640,338)];
        ReplayStep[] leave = [new(board,65,50), new(hub,65,50), new(run+"160840.837.png",65,50), new(run+"160852.819.png")];
        if (familyOnly)
            return [.. start, new(friends,1040,60), .. ConfirmRosterTop(CleanFamilyRoster),
                new(CleanFamilyRoster,1211,232), new(CleanFamilyRoster,1211,331),
                new(CleanFamilyRoster,1211,430), new(CleanFamilyRoster,1211,530), new(CleanFamilyRoster,1211,629),
                ScrollRoster(CleanFamilyRoster), ScrollRoster(CleanFamilyRoster), new(CleanFamilyRoster,750,350), new(run+"161028.776.png",1115,660,40),
                new(run+"161125.797.png",640,668,25), new(board,330,670), tasks, ..leave];
        return [.. start, .. ConfirmRosterTop(friends), new(friends,1211,133), new(friends,1211,430), new(friends,1211,530), ScrollRoster(friends), ScrollRoster(friends), new(friends,750,350),
            new(run+"161028.776.png",65,50,WaitSeconds:50,MinimumSeconds:44,MinimumFromStep:6),
            new("tests/fixtures/evidence/2026-11-16/daily-exploration/134425-bounty-leave-room.png",810,525), ..leave];

        static void SwapStatuses(Mat image)
        {
            // The other single-goal permutation uses the same recorded status pixels with the two labels intact.
            using var first = new Mat(image, new Rect(790,239,178,66));
            using var second = new Mat(image, new Rect(790,354,178,66));
            using var copy = first.Clone();
            second.CopyTo(first);
            copy.CopyTo(second);
        }
    }
}
