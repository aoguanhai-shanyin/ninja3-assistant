using OpenCvSharp;

namespace Ninja3Worker;

internal static partial class ActivitySettlementReplay
{
    private enum RecordedTeam { Previous, Other, PreviousFull, OtherFull }

    private static ReplayStep[] ScrollingTeamList(string repository, string scenario)
    {
        const string family = "tests/fixtures/evidence/2026-11-27/daily-exploration/";
        const string previous = family + "195857-abyss152-teamlisting.png";
        const string other = family + "203308-abyss152-explore-list.png";
        const string empty = family + "194047-abyss152-teams.png";
        const string room = family + "200008.png";
        const RecordedTeam previousFull = RecordedTeam.PreviousFull, otherFull = RecordedTeam.OtherFull;
        bool startsInMiddle = scenario is "family-abyss-scroll-middle" or "family-abyss-scroll-middle-return";
        bool onlyPreviousOnRight = scenario == "family-abyss-scroll-middle-return";
        RecordedTeam[] roster = scenario switch
        {
            "family-abyss-scroll-join" => [RecordedTeam.Previous, otherFull, previousFull, RecordedTeam.Other],
            // These pages share portraits, but the first card's available slot changes across the swipe.
            "family-abyss-scroll-return" => [RecordedTeam.Previous, otherFull, previousFull, otherFull, previousFull],
            _ when startsInMiddle => [onlyPreviousOnRight ? otherFull : RecordedTeam.Other, otherFull, previousFull, otherFull, RecordedTeam.Previous],
            _ => [previousFull, previousFull, otherFull, otherFull, previousFull, otherFull, otherFull]
        };
        List<ReplayStep> steps = [];
        if (scenario != "family-abyss-scroll-refresh")
        {
            // An unsolicited return to the list while opening cards displaces the player from this team.
            steps.Add(new(previous, 548, 665));
            steps.Add(new(room, 895, 666));
        }
        Swipe(startsInMiddle ? 580 : 0);
        if (scenario == "family-abyss-scroll-join")
        {
            Tap(800, 948);
        }
        else if (startsInMiddle)
        {
            // The first visible card was clipped. Defer the old team at the right edge until the left side is seen.
            Swipe(1200, back: true);
            Swipe(580, back: true);
            if (onlyPreviousOnRight)
            {
                Swipe(0, back: true); // Confirm the left end, then revisit the earlier visible join button.
                Swipe(0);
                Swipe(580);
                Tap(1200, 948);
            }
            else Tap(0, 548);
        }
        else if (scenario == "family-abyss-scroll-return")
        {
            Swipe(800);
            Swipe(1600, back: true);
            Swipe(800, back: true);
            Tap(0, 548);
        }
        else
        {
            // At this offset the last tile meets the right edge. A further swipe leaves the strip unchanged.
            Swipe(800);
            Swipe(1600);
            Swipe(1718);
            steps.Add(new(empty, 145, 685, Compose: Page(1718)));
            // Refresh exposes a new slot on the first page, while the game retains its old scroll offset.
            roster = [RecordedTeam.Other, previousFull, otherFull, otherFull, previousFull, otherFull, otherFull];
            Swipe(1718);
            Swipe(1718, back: true);
            Swipe(800, back: true);
            Tap(0, 548);
        }
        steps.Add(new(scenario == "family-abyss-scroll-refresh" ? previous : room));
        return steps.ToArray();

        void Swipe(int offset, bool back = false) =>
            steps.Add(new(empty, back ? 325 : 1050, 659, Compose: Page(offset), SwipeEnd: new(back ? 1050 : 325, 659)));
        void Tap(int offset, int x) => steps.Add(new(empty, x, 665, Compose: Page(offset)));

        Action<Mat> Page(int offset)
        {
            var pageTeams = roster;
            return image =>
            {
                // Clip the captured cards at the viewport boundaries. The refresh control stays fixed.
                for (int i = 0; i < pageTeams.Length; i++)
                {
                    int x = 205 + 400 * i - offset;
                    int left = Math.Max(x, 205), right = Math.Min(x + 393, image.Cols);
                    if (left >= right) continue;
                    var team = pageTeams[i];
                    var file = team is RecordedTeam.Other or RecordedTeam.OtherFull ? other : previous;
                    using var source = Cv2.ImRead(Path.Combine(repository, file));
                    if (team is RecordedTeam.PreviousFull or RecordedTeam.OtherFull)
                    {
                        // Draw 10/10 with the original game's digits. Alternate a disabled plus and a still-white plus.
                        using var original = source.SubMat(new Rect(399, 665, 47, 34));
                        using var suffix = original.Clone();
                        using var denominator = suffix.SubMat(new Rect(14, 0, 32, 34));
                        var fill = new Scalar(215, 145, 179);
                        Cv2.Rectangle(source, new Rect(376, 665, 90, 34), fill, -1);
                        using var leftDigits = source.SubMat(new Rect(380, 665, 32, 34));
                        using var rightDigits = source.SubMat(new Rect(414, 665, 47, 34));
                        denominator.CopyTo(leftDigits);
                        suffix.CopyTo(rightDigits);
                        if (team == RecordedTeam.PreviousFull)
                            Cv2.Rectangle(source, new Rect(525, 638, 51, 54), fill, -1);
                    }
                    using var crop = source.SubMat(new Rect(205 + left - x, 607, right - left, 113));
                    using var destination = image.SubMat(new Rect(left, 607, right - left, 113));
                    crop.CopyTo(destination);
                }
            };
        }
    }
}
