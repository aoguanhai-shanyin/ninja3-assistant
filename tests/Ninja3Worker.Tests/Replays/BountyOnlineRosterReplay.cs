using OpenCvSharp;

namespace Ninja3Worker;

internal static partial class ActivitySettlementReplay
{
    private const string FullFriendRoster = "tests/fixtures/evidence/2026-11-17/daily-exploration/112726-bounty-recruit-panel.png";
    private const string MixedFriendRoster = "tests/fixtures/evidence/2026-11-17/daily-exploration/100722-invite-panel-current.png";
    private const string ActiveFamilyRoster = "tests/fixtures/runtime/frame-worker/20261123-160752-stability-clean-cycle/161025.797.png";
    private const string CleanFamilyRoster = "tests/fixtures/evidence/2026-11-17/daily-exploration/112739-bounty-recruit-clan.png";
    private static ReplayStep ScrollRoster(string path, Action<Mat>? compose = null) =>
        new(path, 1050, 610, 25, Compose: compose, SwipeEnd: new(1050, 245));
    private static ReplayStep ScrollRosterTop(string path, Action<Mat>? compose = null, bool expireFirstPress = false) =>
        new(path, 1050, 245, 25, Compose: compose, SwipeEnd: new(1050, 610), ExpireFirstPress: expireFirstPress);
    private static ReplayStep[] ConfirmRosterTop(string path, Action<Mat>? compose = null) =>
        [ScrollRosterTop(path, compose), ScrollRosterTop(path, compose)];

    private static ReplayStep[] OfflineRosterSteps()
    {
        const string family = "tests/fixtures/evidence/2026-11-24/daily-152/formal/101330.984.png";
        const string room = "tests/fixtures/evidence/2026-11-17/daily-exploration/112713-bounty-recruit-room.png";
        return [.. BountyRoomSteps("bounty-recruit-room")[..7], .. ConfirmRosterTop(MixedFriendRoster, MoveOfflineToThird),
            new(MixedFriendRoster, 1211, 133, Compose: MoveOfflineToThird),
            new(MixedFriendRoster, 1211, 232, Compose: MoveOfflineToThird), new(MixedFriendRoster, 1040, 60, Compose: MoveOfflineToThird),
            .. ConfirmRosterTop(family), new(family, 1211, 232), new(family, 750, 350), new(room)];

        static void MoveOfflineToThird(Mat image)
        {
            // Put a real offline row ahead of another inviteable row to prove the boundary.
            using var third = new Mat(image, new Rect(800, 284, 480, 99));
            using var fifth = new Mat(image, new Rect(800, 482, 480, 99));
            using var online = third.Clone();
            fifth.CopyTo(third);
            online.CopyTo(fifth);
        }
    }

    private static ReplayStep[] OnlineRosterSteps(string repository)
    {
        var opening = BountySocialSteps(false)[..7];
        var firstPage = Enumerable.Range(0, 6).Select(row => new ReplayStep(FullFriendRoster, 1211, 133 + 99 * row));
        const string retained = "tests/fixtures/evidence/2026-11-25/bounty-online-zero/175051-259303-roster.png";
        return [.. opening, new(ActiveFamilyRoster, 885, 60),
            ScrollRosterTop(retained, expireFirstPress: true),
            ScrollRosterTop(retained, page => ShiftOfflineRows(page, 99)),
            ScrollRosterTop(retained, page => ShiftOfflineRows(page, 198)),
            ScrollRosterTop(MixedFriendRoster), .. ConfirmRosterTop(FullFriendRoster),
            .. firstPage, ScrollRoster(FullFriendRoster),
            new(MixedFriendRoster, 1211, 331, Compose: Overlap), new(MixedFriendRoster, 1211, 430, Compose: Overlap),
            new(MixedFriendRoster, 1211, 529, Compose: Overlap),
            new(MixedFriendRoster, 750, 350, Compose: Overlap),
            new("tests/fixtures/evidence/2026-11-17/daily-exploration/112713-bounty-recruit-room.png")];

        static void ShiftOfflineRows(Mat page, int distance)
        {
            // The retained viewport moves through more offline rows before any online friend is visible.
            using var roster = new Mat(page, new Rect(810, 90, 470, 585));
            using var copy = roster.Clone();
            using var upper = new Mat(copy, new Rect(0, 0, copy.Width, copy.Height - distance));
            using var lower = new Mat(roster, new Rect(0, distance, roster.Width, roster.Height - distance));
            upper.CopyTo(lower);
            using var tail = new Mat(copy, new Rect(0, copy.Height - distance, copy.Width, distance));
            using var head = new Mat(roster, new Rect(0, 0, roster.Width, distance));
            tail.CopyTo(head);
        }

        void Overlap(Mat page)
        {
            // Retain the complete original tabs and footer. The new viewport begins with the previous two
            // visible rows, followed by three new online friends and the original offline sixth row.
            using var prior = Cv2.ImRead(Path.Combine(repository, FullFriendRoster));
            using var source = new Mat(page, new Rect(800, 86, 480, 297));
            using var newRows = source.Clone();
            using var target = new Mat(page, new Rect(800, 284, 480, 297));
            newRows.CopyTo(target);
            using var repeated = new Mat(prior, new Rect(800, 482, 480, 198));
            using var top = new Mat(page, new Rect(800, 86, 480, 198));
            repeated.CopyTo(top);
        }
    }
}
